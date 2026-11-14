using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Models;

namespace BackupSoftwareManagment.Core.Restores
{
    /// <summary>执行恢复、持久化恢复前状态，并在失败或中断后按已记录的状态还原。</summary>
    public sealed class RestoreService
    {
        private readonly RestorePlanner _planner;
        private readonly SnapshotService _snapshots;
        private readonly BackupLibraryValidator _validator;
        private readonly RestoreGate _gate;
        private readonly SnapshotPaths _paths;

        /// <summary>组合恢复规划、现有库锁与事务阻断服务，不访问现场目录。</summary>
        /// <param name="planner">生成并复核恢复计划的服务。</param>
        /// <param name="snapshots">共享库锁与关联程序检查的快照服务。</param>
        /// <param name="validator">库与软件路径边界校验器。</param>
        /// <param name="gate">使用相同工具数据目录的事务阻断服务。</param>
        public RestoreService(RestorePlanner planner, SnapshotService snapshots, BackupLibraryValidator validator, RestoreGate gate)
        {
            _planner = planner;
            _snapshots = snapshots;
            _validator = validator;
            _gate = gate;
            _paths = new SnapshotPaths(validator.PathValidator);
        }

        /// <summary>复核用户确认的预览，完整保存并校验原状态后执行；失败或取消时尝试不可取消地还原。</summary>
        /// <param name="libraryDirectory">已选的本地备份库。</param>
        /// <param name="profile">用户确认的当前档案。</param>
        /// <param name="profiles">完整档案集合，用于路径隔离和档案一致性检查。</param>
        /// <param name="plan">用户确认的恢复预览；执行前重新规划并逐项比较。</param>
        /// <param name="cancellationToken">执行阶段取消请求；还原阶段不接受取消。</param>
        /// <param name="progress">可选的任务进度。</param>
        /// <returns>成功、已还原或需要人工处理的明确结果；无任何假成功。</returns>
        public RestoreResult Execute(string libraryDirectory, SoftwareProfile profile, IReadOnlyList<SoftwareProfile> profiles, RestorePlan plan, CancellationToken cancellationToken, IProgress<BackupProgress>? progress = null)
        {
            ValidationResult validation = _validator.Validate(libraryDirectory, profiles, out string library);
            if (!validation.IsValid)
            {
                return Failed(validation.Message);
            }
            if (!_snapshots.TryAcquireLibraryLock(library, out FileStream? libraryLock, out string reason))
            {
                return Failed(reason);
            }
            using (libraryLock)
            {
                RestoreGateResult gate = _gate.Check(library);
                if (gate.IsBlocked)
                {
                    return Failed(gate.Message);
                }
                validation = _snapshots.InspectAssociatedProgram(profile, cancellationToken, out _, out _);
                if (!validation.IsValid)
                {
                    return Failed(validation.Message);
                }
                if (plan.Selection != null && (plan.Selection.Files == null || plan.Selection.Directories == null))
                {
                    return Failed("恢复选区无效，请重新选择并预览。");
                }
                RestoreSelection? selection = plan.Selection?.Clone();
                RestorePlan current = PrepareSelection(library, profile, profiles, plan.SnapshotId, selection, cancellationToken, progress);
                if (!plan.IsEquivalentTo(current) || profile.Id != current.ProfileId)
                {
                    return Failed(current.Success ? "恢复预览已经变化，请重新预览并确认。" : current.Message);
                }
                RestoreJournal journal = CreateJournal(library, profile, current);
                string directory = string.Empty;
                bool pointerWritten = false;
                bool journalPublished = false;
                try
                {
                    validation = _paths.CreateDirectory(library, Path.Combine("restore-staging", journal.OperationId.ToString("N")), out directory);
                    Require(validation);
                    RestoreJournalStorage.Write(directory, journal);
                    progress?.Report(new BackupProgress { Message = "已暂存恢复事务" });
                    Require(_paths.CreateDirectory(library, "restore-operations", out string operations));
                    string published = Path.Combine(operations, journal.OperationId.ToString("N"));
                    Directory.Move(directory, published);
                    directory = published;
                    journalPublished = true;
                    Require(_paths.Resolve(operations, journal.OperationId.ToString("N"), true, out directory));
                    progress?.Report(new BackupProgress { Message = "已创建恢复事务" });
                    Directory.CreateDirectory(_gate.DataDirectory);
                    RestoreJournalStorage.WritePointer(PointerPath, new PendingRestorePointer { LibraryDirectory = library, OperationId = journal.OperationId });
                    pointerWritten = true;
                    SaveBeforeImages(journal, directory, cancellationToken, progress);
                    RestorePlan after = PrepareSelection(library, profile, profiles, journal.SnapshotId, journal.Selection, cancellationToken, progress);
                    if (!current.IsEquivalentTo(after))
                    {
                        throw new InvalidOperationException("准备恢复前快照时目标或历史内容发生变化，未开始恢复。");
                    }
                    validation = _snapshots.InspectAssociatedProgram(profile, cancellationToken, out _, out _);
                    Require(validation);
                    journal.Status = RestoreJournalStatus.Applying;
                    RestoreJournalStorage.Write(directory, journal);
                    Apply(journal, directory, current.SnapshotDirectory, cancellationToken, progress);
                    VerifyAfter(journal);
                    RestorePlan finalPlan = PrepareSelection(library, profile, profiles, journal.SnapshotId, journal.Selection, cancellationToken, progress);
                    RequireRestoredScope(finalPlan);
                    RequireFingerprints(journal, finalPlan);
                    journal.Status = RestoreJournalStatus.Completed;
                    RestoreJournalStorage.Write(directory, journal);
                    File.Delete(PointerPath);
                    return new RestoreResult { Success = true, Message = "恢复完成；请在启动生产软件前进行现场验证。", OperationDirectory = directory };
                }
                catch (Exception exception) when (IsOperationFailure(exception))
                {
                    if (!pointerWritten)
                    {
                        return new RestoreResult { Pending = journalPublished, Message = "恢复准备失败，目标未修改；请保全并检查事务目录：" + exception.Message, OperationDirectory = directory };
                    }
                    return RecoverAfterFailure(journal, directory, profiles, exception.Message, progress);
                }
            }
        }

        /// <summary>读取工具数据目录中的待处理指针，不修改事务或受管目录。</summary>
        /// <param name="libraryDirectory">可选的当前库，用于发现写入指针前中断的事务。</param>
        /// <param name="profiles">可选的完整档案集合；提供时校验事务归属并返回可确认的目标。</param>
        /// <returns>无记录时无待处理；损坏或不可读取时仍明确阻断。</returns>
        public PendingRestoreResult GetPending(string? libraryDirectory = null, IReadOnlyList<SoftwareProfile>? profiles = null)
        {
            try
            {
                if (!SnapshotPaths.Exists(PointerPath))
                {
                    if (!string.IsNullOrWhiteSpace(libraryDirectory))
                    {
                        return DescribePending(FindLibraryPending(libraryDirectory), profiles);
                    }
                    return new PendingRestoreResult();
                }
                PendingRestorePointer? pointer = RestoreJournalStorage.ReadPointer(PointerPath);
                if (pointer == null)
                {
                    return new PendingRestoreResult { HasPending = true, Message = "恢复待处理指针损坏，请保全工具数据目录后人工检查。" };
                }
                PendingRestoreResult pending = new PendingRestoreResult { HasPending = true, Message = "存在未完成或需要确认的恢复操作。", LibraryDirectory = pointer.LibraryDirectory, OperationId = pointer.OperationId };
                return DescribePending(pending, profiles);
            }
            catch (Exception exception) when (IsOperationFailure(exception))
            {
                return new PendingRestoreResult { HasPending = true, Message = "无法读取待处理恢复记录：" + exception.Message };
            }
        }

        /// <summary>取得原备份库独占锁并尝试处理待处理事务，发现外部改动时保留现场并阻断。</summary>
        /// <param name="profiles">当前完整档案集合，必须包含与事务一致的档案。</param>
        /// <param name="progress">可选的还原进度；该操作不可取消。</param>
        /// <param name="libraryDirectory">可选的当前库，用于发现没有指针的中断事务。</param>
        /// <returns>还原或清理成功，或者仍需处理的具体原因。</returns>
        public RestoreResult RollbackPending(IReadOnlyList<SoftwareProfile> profiles, IProgress<BackupProgress>? progress = null, string? libraryDirectory = null)
        {
            PendingRestoreResult pending = GetPending(libraryDirectory, profiles);
            if (!pending.HasPending || pending.OperationId == Guid.Empty)
            {
                return new RestoreResult { Pending = pending.HasPending, Message = pending.HasPending ? pending.Message : "没有待处理恢复事务。" };
            }
            if (!pending.CanRollback)
            {
                return new RestoreResult { Pending = true, Message = pending.Message };
            }
            try
            {
                ValidationResult validation = _validator.Validate(pending.LibraryDirectory, profiles, out string library);
                Require(validation);
                if (!_snapshots.TryAcquireLibraryLock(library, out FileStream? libraryLock, out string reason))
                {
                    return new RestoreResult { Pending = true, Message = reason };
                }
                using (libraryLock)
                {
                    string relative = Path.Combine("restore-operations", pending.OperationId.ToString("N"));
                    Require(_paths.Resolve(library, relative, true, out string directory));
                    RestoreJournal journal = LoadValidatedJournal(library, directory, pending.OperationId, profiles);
                    if (journal.Status == RestoreJournalStatus.Completed || journal.Status == RestoreJournalStatus.RolledBack || journal.Status == RestoreJournalStatus.Undone)
                    {
                        File.Delete(PointerPath);
                        return new RestoreResult { Success = true, Message = "事务已有完整终态，已清除遗留指针。", OperationDirectory = directory };
                    }
                    if (journal.Status == RestoreJournalStatus.Preparing)
                    {
                        journal.Status = RestoreJournalStatus.RolledBack;
                        RestoreJournalStorage.Write(directory, journal);
                        File.Delete(PointerPath);
                        return new RestoreResult { Success = true, RolledBack = true, Message = "事务在修改目标前中断，已结束待处理状态。", OperationDirectory = directory };
                    }
                    if (!SnapshotPaths.Exists(PointerPath))
                    {
                        RestoreJournalStorage.WritePointer(PointerPath, new PendingRestorePointer { LibraryDirectory = library, OperationId = journal.OperationId });
                    }
                    Require(_snapshots.InspectAssociatedProgram(journal.Profile, CancellationToken.None, out _, out _));
                    return Rollback(journal, directory, profiles, journal.Status == RestoreJournalStatus.Undoing, progress);
                }
            }
            catch (Exception exception) when (IsOperationFailure(exception))
            {
                return new RestoreResult { Pending = true, Message = "未完成恢复仍需处理，所有记录已保留：" + exception.Message };
            }
        }

        /// <summary>撤销当前档案最近一次成功恢复；任何受影响文件在恢复后发生变化时拒绝覆盖。</summary>
        /// <param name="libraryDirectory">当前备份库。</param>
        /// <param name="profile">当前软件档案。</param>
        /// <param name="profiles">完整档案集合。</param>
        /// <param name="cancellationToken">开始撤销前的取消请求；写入后还原阶段不可取消。</param>
        /// <param name="progress">可选的还原进度。</param>
        /// <returns>撤销结果；失败时保留事务并按实际状态阻断。</returns>
        public RestoreResult UndoLast(string libraryDirectory, SoftwareProfile profile, IReadOnlyList<SoftwareProfile> profiles, CancellationToken cancellationToken, IProgress<BackupProgress>? progress = null)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidationResult validation = _validator.Validate(libraryDirectory, profiles, out string library);
                Require(validation);
                if (!_snapshots.TryAcquireLibraryLock(library, out FileStream? libraryLock, out string reason))
                {
                    return Failed(reason);
                }
                using (libraryLock)
                {
                    RestoreGateResult gate = _gate.Check(library);
                    if (gate.IsBlocked)
                    {
                        return Failed(gate.Message);
                    }
                    RestoreJournal? latest = null;
                    string latestDirectory = string.Empty;
                    string operations = Path.Combine(library, "restore-operations");
                    if (SnapshotPaths.Exists(operations))
                    {
                        foreach (string directory in Directory.EnumerateDirectories(operations))
                        {
                            RestoreJournal? candidate = RestoreJournalStorage.Read(directory);
                            if (candidate != null && candidate.Status == RestoreJournalStatus.Completed && candidate.Profile.Id == profile.Id && (latest == null || candidate.CreatedUtc > latest.CreatedUtc))
                            {
                                latest = candidate;
                                latestDirectory = directory;
                            }
                        }
                    }
                    if (latest == null)
                    {
                        return Failed("当前档案没有可以撤销的恢复记录。");
                    }
                    latest = LoadValidatedJournal(library, latestDirectory, latest.OperationId, profiles);
                    Require(_snapshots.InspectAssociatedProgram(latest.Profile, cancellationToken, out _, out _));
                    VerifyBeforeImages(latest, latestDirectory);
                    VerifyAfter(latest);
                    RestorePlan current = PrepareSelection(library, profile, profiles, latest.SnapshotId, latest.Selection, cancellationToken, progress);
                    RequireRestoredScope(current);
                    RequireFingerprints(latest, current);
                    cancellationToken.ThrowIfCancellationRequested();
                    RestoreJournalStorage.WritePointer(PointerPath, new PendingRestorePointer { LibraryDirectory = library, OperationId = latest.OperationId });
                    latest.Status = RestoreJournalStatus.Undoing;
                    RestoreJournalStorage.Write(latestDirectory, latest);
                    return Rollback(latest, latestDirectory, profiles, true, progress);
                }
            }
            catch (Exception exception) when (IsOperationFailure(exception))
            {
                PendingRestoreResult pending = GetPending();
                return new RestoreResult { Pending = pending.HasPending, Message = "撤销未完成：" + exception.Message };
            }
        }

        /// <summary>获取待处理指针的固定文件路径。</summary>
        private string PointerPath => Path.Combine(_gate.DataDirectory, "restore-pending.json");

        /// <summary>按事务冻结的选区重新规划；旧事务没有选区时维持原有整套范围。</summary>
        /// <param name="library">已选择的备份库。</param>
        /// <param name="profile">当前档案或事务中的冻结档案。</param>
        /// <param name="profiles">用于验证隔离和档案一致性的完整集合。</param>
        /// <param name="snapshotId">需要规划的历史快照。</param>
        /// <param name="selection">新版事务的选区；null 表示旧版整套范围。</param>
        /// <param name="token">取消当前只读规划的请求。</param>
        /// <param name="progress">可选的扫描进度。</param>
        /// <returns>当前文件状态下的独立计划或明确失败。</returns>
        private RestorePlan PrepareSelection(string library, SoftwareProfile profile, IReadOnlyList<SoftwareProfile> profiles, Guid snapshotId, RestoreSelection? selection, CancellationToken token, IProgress<BackupProgress>? progress = null)
        {
            if (selection == null)
            {
                return _planner.Prepare(library, profile, profiles, snapshotId, token, progress);
            }
            return _planner.Prepare(library, profile, profiles, snapshotId, selection, token, progress);
        }

        /// <summary>按范围和额外文件策略区分事务格式，冻结本次计划与完整原状态。</summary>
        /// <param name="library">已规范化的库。</param>
        /// <param name="profile">当前档案。</param>
        /// <param name="plan">复核通过的预览。</param>
        /// <returns>尚未持久化的新事务。</returns>
        private static RestoreJournal CreateJournal(string library, SoftwareProfile profile, RestorePlan plan)
        {
            SoftwareProfile frozen = JsonSerializer.Deserialize<SoftwareProfile>(JsonSerializer.SerializeToUtf8Bytes(profile))!;
            int formatVersion = plan.Selection == null ? 1 : plan.Selection.IgnoreExtraItems ? 3 : 2;
            RestoreJournal journal = new RestoreJournal { FormatVersion = formatVersion, OperationId = Guid.NewGuid(), SnapshotId = plan.SnapshotId, SnapshotFingerprint = plan.SnapshotFingerprint, ProfileFingerprint = plan.ProfileFingerprint, LibraryDirectory = library, RootDirectory = plan.RootDirectory, Profile = frozen, CreatedUtc = DateTime.UtcNow, Status = RestoreJournalStatus.Preparing, Selection = plan.Selection?.Clone() };
            foreach (RestorePlanEntry entry in plan.Entries)
            {
                if (entry.RelativePath == ".")
                {
                    continue;
                }
                string temporary = entry.Kind == RestoreEntryKind.File ? ".TeamAAS-restore-" + Guid.NewGuid().ToString("N") + ".tmp" : string.Empty;
                journal.Entries.Add(new RestoreJournalEntry { RelativePath = entry.RelativePath, Kind = entry.Kind, Action = entry.Action, BeforeLength = entry.BeforeLength, BeforeSha256 = entry.BeforeSha256, BeforeLastWriteTimeUtc = entry.BeforeLastWriteTimeUtc, AfterLength = entry.AfterLength, AfterSha256 = entry.AfterSha256, AfterLastWriteTimeUtc = entry.AfterLastWriteTimeUtc, TemporaryName = temporary });
            }
            return journal;
        }

        /// <summary>保存受影响的现有文件，并通过大小、哈希和修改时间确认恢复前镜像完整。</summary>
        /// <param name="journal">已持久化的准备阶段事务。</param>
        /// <param name="directory">事务目录。</param>
        /// <param name="token">准备阶段取消请求。</param>
        /// <param name="progress">可选进度。</param>
        private void SaveBeforeImages(RestoreJournal journal, string directory, CancellationToken token, IProgress<BackupProgress>? progress)
        {
            Require(_paths.CreateDirectory(directory, "before", out string before));
            for (int index = 0; index < journal.Entries.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                RestoreJournalEntry entry = journal.Entries[index];
                if (entry.Kind != RestoreEntryKind.File || entry.Action == RestoreAction.Add)
                {
                    continue;
                }
                string source = ExistingTarget(journal.RootDirectory, entry.RelativePath, false);
                CopyChecked(source, Path.Combine(before, index.ToString("D8")), entry.BeforeLength, entry.BeforeSha256, entry.BeforeLastWriteTimeUtc, token);
                progress?.Report(new BackupProgress { Message = "已保存恢复前文件：" + entry.RelativePath });
            }
            VerifyBeforeImages(journal, directory);
        }

        /// <summary>逐项先刷盘意图，再修改和验证目标，并刷盘完成状态。</summary>
        /// <param name="journal">应用阶段事务。</param>
        /// <param name="directory">事务目录。</param>
        /// <param name="snapshot">已验证的历史快照目录。</param>
        /// <param name="token">执行取消请求。</param>
        /// <param name="progress">可选进度。</param>
        private void Apply(RestoreJournal journal, string directory, string snapshot, CancellationToken token, IProgress<BackupProgress>? progress)
        {
            for (int index = 0; index < journal.Entries.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                RestoreJournalEntry entry = journal.Entries[index];
                if (entry.Action == RestoreAction.Keep)
                {
                    continue;
                }
                CheckState(journal.RootDirectory, entry, false);
                if (entry.Kind == RestoreEntryKind.File)
                {
                    EnsureTemporaryAbsent(journal.RootDirectory, entry);
                }
                entry.Intent = true;
                RestoreJournalStorage.Write(directory, journal);
                progress?.Report(new BackupProgress { Message = "准备恢复：" + entry.RelativePath });
                token.ThrowIfCancellationRequested();
                CheckState(journal.RootDirectory, entry, false);
                if (entry.Kind == RestoreEntryKind.Directory && entry.Action == RestoreAction.RemoveDirectory)
                {
                    Directory.Delete(ExistingTarget(journal.RootDirectory, entry.RelativePath, true), false);
                }
                else if (entry.Kind == RestoreEntryKind.Directory)
                {
                    string target = NewTarget(journal.RootDirectory, entry.RelativePath);
                    Directory.CreateDirectory(target);
                    ExistingTarget(journal.RootDirectory, entry.RelativePath, true);
                }
                else if (entry.Action == RestoreAction.Remove)
                {
                    File.Delete(ExistingTarget(journal.RootDirectory, entry.RelativePath, false));
                }
                else
                {
                    string source = ExistingTarget(snapshot, Path.Combine("payload", entry.RelativePath), false);
                    ReplaceFile(journal, directory, entry, source, entry.AfterLength, entry.AfterSha256, entry.AfterLastWriteTimeUtc, false, token, progress);
                }
                progress?.Report(new BackupProgress { Message = "已写入目标：" + entry.RelativePath });
                CheckState(journal.RootDirectory, entry, true);
                entry.Applied = true;
                RestoreJournalStorage.Write(directory, journal);
                progress?.Report(new BackupProgress { Message = "已恢复：" + entry.RelativePath });
            }
        }

        /// <summary>恢复失败后按持久化记录尝试还原；还原失败保留指针和全部依据。</summary>
        /// <param name="journal">失败的事务。</param>
        /// <param name="directory">事务目录。</param>
        /// <param name="profiles">用于重新扫描和核对的完整档案集合。</param>
        /// <param name="reason">原始失败原因。</param>
        /// <param name="progress">可选进度。</param>
        /// <returns>失败但已还原，或需要处理的结果。</returns>
        private RestoreResult RecoverAfterFailure(RestoreJournal journal, string directory, IReadOnlyList<SoftwareProfile> profiles, string reason, IProgress<BackupProgress>? progress)
        {
            try
            {
                if (journal.Status == RestoreJournalStatus.Preparing)
                {
                    journal.Status = RestoreJournalStatus.RolledBack;
                    RestoreJournalStorage.Write(directory, journal);
                    File.Delete(PointerPath);
                    return new RestoreResult { RolledBack = true, Message = "恢复前准备失败，目标未修改：" + reason, OperationDirectory = directory };
                }
                if (journal.Status == RestoreJournalStatus.Completed)
                {
                    return new RestoreResult { Pending = true, Message = "恢复已完成，但待处理标记未能清理，请重新检查：" + reason, OperationDirectory = directory };
                }
                Require(_snapshots.InspectAssociatedProgram(journal.Profile, CancellationToken.None, out _, out _));
                RestoreResult rollback = Rollback(journal, directory, profiles, false, progress);
                rollback.Message = "恢复失败：" + reason + "；" + rollback.Message;
                rollback.Success = false;
                return rollback;
            }
            catch (Exception exception) when (IsOperationFailure(exception))
            {
                return new RestoreResult { Pending = true, Message = "恢复失败且未能完成还原：" + reason + "；" + exception.Message, OperationDirectory = directory };
            }
        }

        /// <summary>按实际原值和目标值从后向前还原；新版保留策略下保留包含新增内容的必要父目录并在结果中说明。</summary>
        /// <param name="journal">有恢复前镜像的事务。</param>
        /// <param name="directory">事务目录。</param>
        /// <param name="profiles">用于重新扫描和核对的完整档案集合。</param>
        /// <param name="undo">是否为用户主动撤销。</param>
        /// <param name="progress">可选进度。</param>
        /// <returns>成功还原或仍待处理的结果。</returns>
        private RestoreResult Rollback(RestoreJournal journal, string directory, IReadOnlyList<SoftwareProfile> profiles, bool undo, IProgress<BackupProgress>? progress)
        {
            try
            {
                VerifyBeforeImages(journal, directory);
                journal.Status = undo ? RestoreJournalStatus.Undoing : RestoreJournalStatus.RollingBack;
                RestoreJournalStorage.Write(directory, journal);
                for (int index = journal.Entries.Count - 1; index >= 0; index--)
                {
                    RestoreJournalEntry entry = journal.Entries[index];
                    if (!entry.Intent)
                    {
                        continue;
                    }
                    ClearTemporary(journal.RootDirectory, entry);
                    if (MatchesState(journal.RootDirectory, entry, false))
                    {
                        entry.Applied = false;
                        if (entry.RetainedForExtraItems)
                        {
                            entry.RetainedForExtraItems = false;
                            RestoreJournalStorage.Write(directory, journal);
                        }
                        continue;
                    }
                    if (!MatchesState(journal.RootDirectory, entry, true))
                    {
                        throw new InvalidOperationException("目标存在本次操作以外的变化，不能自动覆盖：" + entry.RelativePath);
                    }
                    if (entry.Kind == RestoreEntryKind.Directory && entry.Action == RestoreAction.RemoveDirectory)
                    {
                        string target = NewTarget(journal.RootDirectory, entry.RelativePath);
                        Directory.CreateDirectory(target);
                        ExistingTarget(journal.RootDirectory, entry.RelativePath, true);
                    }
                    else if (entry.Kind == RestoreEntryKind.Directory)
                    {
                        CheckState(journal.RootDirectory, entry, true);
                        string target = ExistingTarget(journal.RootDirectory, entry.RelativePath, true);
                        try
                        {
                            Directory.Delete(target, false);
                            entry.RetainedForExtraItems = false;
                        }
                        catch (IOException exception) when (journal.FormatVersion == 3 && (exception.HResult & 0xFFFF) == 145)
                        {
                            entry.RetainedForExtraItems = true;
                            entry.Applied = false;
                            RestoreJournalStorage.Write(directory, journal);
                            progress?.Report(new BackupProgress { Message = "保留包含新增内容的目录：" + entry.RelativePath });
                            continue;
                        }
                    }
                    else if (entry.Action == RestoreAction.Add)
                    {
                        CheckState(journal.RootDirectory, entry, true);
                        File.Delete(ExistingTarget(journal.RootDirectory, entry.RelativePath, false));
                    }
                    else
                    {
                        string before = ExistingTarget(directory, Path.Combine("before", index.ToString("D8")), false);
                        ReplaceFile(journal, directory, entry, before, entry.BeforeLength, entry.BeforeSha256, entry.BeforeLastWriteTimeUtc, true, CancellationToken.None, progress);
                    }
                    CheckState(journal.RootDirectory, entry, false);
                    entry.Applied = false;
                    RestoreJournalStorage.Write(directory, journal);
                    progress?.Report(new BackupProgress { Message = "已还原：" + entry.RelativePath });
                }
                VerifyOriginalScope(journal, profiles);
                journal.Status = undo ? RestoreJournalStatus.Undone : RestoreJournalStatus.RolledBack;
                RestoreJournalStorage.Write(directory, journal);
                File.Delete(PointerPath);
                bool retainedDirectory = false;
                foreach (RestoreJournalEntry entry in journal.Entries)
                {
                    if (entry.RetainedForExtraItems)
                    {
                        retainedDirectory = true;
                        break;
                    }
                }
                string message = undo ? "已撤销本次恢复，回到恢复前状态。" : "已还原到恢复前状态。";
                if (retainedDirectory)
                {
                    message = undo ? "已撤销本次恢复并还原所选文件；为保留新增内容，其所在必要目录已保留。" : "已还原所选文件；为保留新增内容，其所在必要目录已保留。";
                }
                return new RestoreResult { Success = undo, RolledBack = true, Message = message, OperationDirectory = directory };
            }
            catch (Exception exception) when (IsOperationFailure(exception))
            {
                return new RestoreResult { Pending = true, Message = "还原未完成，已阻止新的文件修改；请处理后重试：" + exception.Message, OperationDirectory = directory };
            }
        }

        /// <summary>核对所有恢复前文件的存在、路径、长度和哈希，不依赖原软件是否仍能启动。</summary>
        /// <param name="journal">事务清单。</param>
        /// <param name="directory">已校验的事务目录。</param>
        private void VerifyBeforeImages(RestoreJournal journal, string directory)
        {
            for (int index = 0; index < journal.Entries.Count; index++)
            {
                RestoreJournalEntry entry = journal.Entries[index];
                if (entry.Kind == RestoreEntryKind.File && entry.Action != RestoreAction.Add)
                {
                    string path = ExistingTarget(directory, Path.Combine("before", index.ToString("D8")), false);
                    CheckFile(path, entry.BeforeLength, entry.BeforeSha256);
                }
            }
        }

        /// <summary>只读发现库内未完成事务，供指针尚未创建时恢复操作。</summary>
        /// <param name="libraryDirectory">当前库目录。</param>
        /// <returns>第一条需要处理的事务，或明确的损坏阻断。</returns>
        private PendingRestoreResult FindLibraryPending(string libraryDirectory)
        {
            ValidationResult result = _validator.Validate(libraryDirectory, Array.Empty<SoftwareProfile>(), out string library);
            Require(result);
            string operations = Path.Combine(library, "restore-operations");
            if (!SnapshotPaths.Exists(operations))
            {
                return new PendingRestoreResult();
            }
            Require(_paths.Resolve(library, "restore-operations", true, out operations));
            foreach (string path in Directory.EnumerateFileSystemEntries(operations))
            {
                if (!Guid.TryParseExact(Path.GetFileName(path), "N", out Guid id) || id == Guid.Empty)
                {
                    return new PendingRestoreResult { HasPending = true, Message = "恢复事务目录包含无法识别的记录，请人工检查。" };
                }
                Require(_paths.Resolve(operations, id.ToString("N"), true, out string directory));
                RestoreJournal? journal = RestoreJournalStorage.Read(directory);
                if (journal == null || journal.OperationId != id)
                {
                    return new PendingRestoreResult { HasPending = true, Message = "恢复事务记录损坏，请保全后人工检查：" + directory };
                }
                if (journal.Status != RestoreJournalStatus.Completed && journal.Status != RestoreJournalStatus.RolledBack && journal.Status != RestoreJournalStatus.Undone)
                {
                    return new PendingRestoreResult { HasPending = true, Message = "备份库存在未完成恢复事务。", LibraryDirectory = library, OperationId = id };
                }
            }
            return new PendingRestoreResult();
        }

        /// <summary>只读核对待处理事务的档案及目标，向用户展示可安全确认的信息。</summary>
        /// <param name="pending">指针或库中发现的事务。</param>
        /// <param name="profiles">当前完整档案集合；缺失时不宣称可还原。</param>
        /// <returns>核对通过时包含软件名称和目标目录，否则保留阻断及原因。</returns>
        private PendingRestoreResult DescribePending(PendingRestoreResult pending, IReadOnlyList<SoftwareProfile>? profiles)
        {
            if (!pending.HasPending || pending.OperationId == Guid.Empty || profiles == null)
            {
                return pending;
            }
            try
            {
                Require(_validator.Validate(pending.LibraryDirectory, profiles, out string library));
                Require(_paths.Resolve(library, Path.Combine("restore-operations", pending.OperationId.ToString("N")), true, out string directory));
                RestoreJournal journal = LoadValidatedJournal(library, directory, pending.OperationId, profiles);
                pending.LibraryDirectory = library;
                pending.ProfileName = journal.Profile.Name;
                pending.TargetDirectory = journal.RootDirectory;
                pending.CanRollback = true;
                pending.Message = "请确认软件及目标目录，处理未完成恢复。";
            }
            catch (Exception exception) when (IsOperationFailure(exception))
            {
                pending.Message = "无法确认待处理事务身份，已阻止自动还原：" + exception.Message;
            }
            return pending;
        }

        /// <summary>核对事务身份、当前档案、历史冻结范围和每项动作后才允许处理恢复记录。</summary>
        /// <param name="library">已规范化并持锁的备份库。</param>
        /// <param name="directory">已校验的事务目录。</param>
        /// <param name="operationId">指针或目录中的事务标识。</param>
        /// <param name="profiles">当前完整档案集合。</param>
        /// <returns>通过验证的事务；不可信内容抛出业务冲突并保留证据。</returns>
        private RestoreJournal LoadValidatedJournal(string library, string directory, Guid operationId, IReadOnlyList<SoftwareProfile> profiles)
        {
            RestoreJournal? journal = RestoreJournalStorage.Read(directory);
            if (journal == null || journal.OperationId != operationId || !string.Equals(journal.LibraryDirectory, library, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("恢复事务格式、身份或备份库位置不一致。");
            }
            SoftwareProfile? current = null;
            foreach (SoftwareProfile profile in profiles)
            {
                if (profile.Id == journal.Profile.Id)
                {
                    current = profile;
                    break;
                }
            }
            if (current == null || JsonSerializer.Serialize(current) != JsonSerializer.Serialize(journal.Profile))
            {
                throw new InvalidOperationException("当前档案与事务开始时不一致，不能自动还原。");
            }
            Require(_validator.PathValidator.ResolveLocalDirectory(current.RootDirectory, out string root));
            if (!string.Equals(root, journal.RootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("事务目标根目录与当前档案不一致。");
            }
            SnapshotHistoryResult history = _snapshots.LoadHistory(library, current.Id);
            SnapshotManifest? manifest = null;
            foreach (SnapshotHistoryEntry entry in history.Entries)
            {
                if (entry.SnapshotId == journal.SnapshotId)
                {
                    manifest = entry.Manifest;
                    break;
                }
            }
            if (!history.Success || manifest == null)
            {
                throw new InvalidOperationException("无法核对本次恢复对应的历史清单，请保全事务及历史。");
            }
            Require(_validator.PathValidator.ResolveLocalDirectory(manifest.SourceRoot, out string originalRoot));
            if (!string.Equals(root, originalRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("历史清单的来源与恢复目标不一致。");
            }
            SoftwareProfile normalized = ScopeScanner.CloneProfile(current);
            Require(_validator.PathValidator.ValidateForScan(normalized, profiles));
            ScopeScanner scanner = new ScopeScanner(_validator.PathValidator);
            scanner.NormalizeScope(normalized, CancellationToken.None);
            SoftwareProfile historical = ScopeScanner.CloneProfile(normalized);
            historical.Scope = JsonSerializer.Deserialize<BackupScope>(JsonSerializer.SerializeToUtf8Bytes(manifest.Scope))!;
            scanner.NormalizeScope(historical, CancellationToken.None);
            string profileFingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized)));
            string snapshotFingerprint = RestorePlan.ComputeSnapshotFingerprint(manifest);
            if (!string.Equals(profileFingerprint, journal.ProfileFingerprint, StringComparison.OrdinalIgnoreCase) || !string.Equals(snapshotFingerprint, journal.SnapshotFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("事务档案或历史清单与恢复前记录不一致。");
            }
            if (journal.Selection != null)
            {
                Require(RestorePlanner.ValidateSelection(journal.Selection, manifest, out RestoreSelection selection));
                if (!journal.Selection.IsEquivalentTo(selection))
                {
                    throw new InvalidOperationException("恢复事务的选区与规范化结果不一致。");
                }
            }
            ScopeMatcher historicalExclusions = new ScopeMatcher(historical.Scope);
            ScopeMatcher currentExclusions = new ScopeMatcher(normalized.Scope);
            HashSet<string> historicalDirectories = SnapshotManifestReader.GetRequiredDirectories(manifest);
            foreach (RestoreJournalEntry entry in journal.Entries)
            {
                if (historicalExclusions.TryMatch(entry.RelativePath, out _, out _) || currentExclusions.TryMatch(entry.RelativePath, out _, out _))
                {
                    throw new InvalidOperationException("事务路径命中排除范围：" + entry.RelativePath);
                }
                if (!WithinHistoricalScope(entry, manifest, historicalDirectories, journal.Selection))
                {
                    throw new InvalidOperationException("事务路径或动作与历史范围不一致：" + entry.RelativePath);
                }
                if (journal.Selection != null && !WithinSelectedScope(entry, journal.Selection))
                {
                    throw new InvalidOperationException("事务路径或动作超出已选恢复范围：" + entry.RelativePath);
                }
            }
            if (journal.Selection != null)
            {
                RequireSelectedSnapshotCoverage(journal, manifest, historicalDirectories);
            }
            return journal;
        }

        /// <summary>检查事务未遗漏选中历史文件及其所需目录，不读取操作中的目标状态。</summary>
        /// <param name="journal">已验证身份及选区的事务。</param>
        /// <param name="manifest">事务引用的有效历史清单。</param>
        /// <param name="historicalDirectories">历史清单中要求保留的完整目录集合。</param>
        private static void RequireSelectedSnapshotCoverage(RestoreJournal journal, SnapshotManifest manifest, HashSet<string> historicalDirectories)
        {
            RestoreSelection selection = journal.Selection!;
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (RestoreJournalEntry entry in journal.Entries)
            {
                paths.Add(entry.RelativePath);
            }
            foreach (SnapshotFile file in manifest.Files)
            {
                string relativePath = file.RelativePath.Replace('/', '\\');
                if (selection.IncludesFile(relativePath) && !paths.Contains(relativePath))
                {
                    throw new InvalidOperationException("恢复事务遗漏选中的历史文件：" + relativePath);
                }
            }
            foreach (string directory in historicalDirectories)
            {
                if (directory != "." && selection.IncludesDirectory(directory) && !paths.Contains(directory))
                {
                    throw new InvalidOperationException("恢复事务遗漏选中的历史目录：" + directory);
                }
            }
        }

        /// <summary>核对历史清单中的文件身份和动作，避免损坏事务将其他文件当作恢复目标。</summary>
        /// <param name="entry">待验证的事务项。</param>
        /// <param name="manifest">严格读取的历史清单。</param>
        /// <param name="historicalDirectories">历史快照应保留或补回的目录集合。</param>
        /// <param name="selection">新版选区；null 表示旧版整套范围。</param>
        /// <returns>动作属于历史范围且文件目标版本一致时为 true。</returns>
        private static bool WithinHistoricalScope(RestoreJournalEntry entry, SnapshotManifest manifest, HashSet<string> historicalDirectories, RestoreSelection? selection)
        {
            if (selection != null && selection.IgnoreExtraItems && entry.Kind == RestoreEntryKind.Directory && !historicalDirectories.Contains(entry.RelativePath))
            {
                return false;
            }
            if (entry.Kind == RestoreEntryKind.Directory && (entry.Action == RestoreAction.CreateDirectory && !historicalDirectories.Contains(entry.RelativePath) || entry.Action == RestoreAction.RemoveDirectory && historicalDirectories.Contains(entry.RelativePath)))
            {
                return false;
            }
            foreach (SnapshotFile file in manifest.Files)
            {
                string relativePath = file.RelativePath.Replace('/', '\\');
                if (string.Equals(relativePath, entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Kind == RestoreEntryKind.File && (entry.Action == RestoreAction.Add || entry.Action == RestoreAction.Replace || entry.Action == RestoreAction.Keep) && file.Length == entry.AfterLength && string.Equals(file.Sha256, entry.AfterSha256, StringComparison.OrdinalIgnoreCase) && file.LastWriteTimeUtc == entry.AfterLastWriteTimeUtc;
                }
                if (entry.Kind == RestoreEntryKind.Directory && relativePath.StartsWith(entry.RelativePath + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            foreach (string includedDirectory in manifest.Scope.IncludedDirectories)
            {
                string directory = includedDirectory.Replace('/', '\\');
                if (entry.Kind == RestoreEntryKind.File && entry.Action == RestoreAction.Remove && (directory == "." || entry.RelativePath.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
                if (entry.Kind == RestoreEntryKind.File && entry.Action == RestoreAction.Keep && selection != null && !selection.RemoveExtras && !selection.IgnoreExtraItems && selection.CoversDirectory(entry.RelativePath) && (directory == "." || entry.RelativePath.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase)) && entry.BeforeLength == entry.AfterLength && string.Equals(entry.BeforeSha256, entry.AfterSha256, StringComparison.OrdinalIgnoreCase) && entry.BeforeLastWriteTimeUtc == entry.AfterLastWriteTimeUtc)
                {
                    return true;
                }
                if (entry.Kind == RestoreEntryKind.Directory && (string.Equals(directory, entry.RelativePath, StringComparison.OrdinalIgnoreCase) || directory.StartsWith(entry.RelativePath + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
                if (entry.Kind == RestoreEntryKind.Directory && (entry.Action == RestoreAction.Keep || entry.Action == RestoreAction.RemoveDirectory) && (directory == "." || entry.RelativePath.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            foreach (string includedDirectory in manifest.Directories)
            {
                string directory = includedDirectory.Replace('/', '\\');
                if (entry.Kind == RestoreEntryKind.Directory && string.Equals(directory, entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>约束事务动作属于冻结选区；额外文件和目录只允许在明确选择的目录内清理。</summary>
        /// <param name="entry">历史范围校验通过的事务项。</param>
        /// <param name="selection">用户确认并持久化的恢复选区。</param>
        /// <returns>路径及动作属于本次选择时为 true。</returns>
        private static bool WithinSelectedScope(RestoreJournalEntry entry, RestoreSelection selection)
        {
            if (entry.Action == RestoreAction.Remove || entry.Action == RestoreAction.RemoveDirectory)
            {
                return selection.RemoveExtras && selection.CoversDirectory(entry.RelativePath);
            }
            return entry.Kind == RestoreEntryKind.File ? selection.IncludesFile(entry.RelativePath) : selection.IncludesDirectory(entry.RelativePath);
        }

        /// <summary>检查所有需修改路径仍处于恢复后状态，任何差异都会阻止撤销或完成声明。</summary>
        /// <param name="journal">需要验证的事务。</param>
        private void VerifyAfter(RestoreJournal journal)
        {
            foreach (RestoreJournalEntry entry in journal.Entries)
            {
                CheckState(journal.RootDirectory, entry, true);
            }
        }

        /// <summary>重新扫描原范围并核对事务前状态；新版保留策略允许保留含新增内容的必要父目录。</summary>
        /// <param name="journal">持有原始状态的事务。</param>
        /// <param name="profiles">当前完整档案集合。</param>
        private void VerifyOriginalScope(RestoreJournal journal, IReadOnlyList<SoftwareProfile> profiles)
        {
            RestorePlan original = PrepareSelection(journal.LibraryDirectory, journal.Profile, profiles, journal.SnapshotId, journal.Selection, CancellationToken.None);
            if (!original.Success)
            {
                throw new InvalidOperationException("还原后无法重新检查原范围：" + original.Message);
            }
            RequireFingerprints(journal, original);
            Dictionary<string, RestorePlanEntry> entries = new Dictionary<string, RestorePlanEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (RestorePlanEntry entry in original.Entries)
            {
                if (entry.RelativePath != ".")
                {
                    entries.Add(entry.RelativePath, entry);
                }
            }
            if (entries.Count != journal.Entries.Count)
            {
                throw new InvalidOperationException("还原范围出现新增或缺失路径，请检查现场。");
            }
            foreach (RestoreJournalEntry entry in journal.Entries)
            {
                if (!entries.TryGetValue(entry.RelativePath, out RestorePlanEntry? actual))
                {
                    throw new InvalidOperationException("还原后范围与恢复前不一致：" + entry.RelativePath);
                }
                bool retainedDirectory = journal.FormatVersion == 3 && entry.RetainedForExtraItems && entry.Kind == RestoreEntryKind.Directory && entry.Action == RestoreAction.CreateDirectory && actual.Action == RestoreAction.Keep;
                if (actual.Kind != entry.Kind || actual.Action != entry.Action && !retainedDirectory || actual.BeforeLength != entry.BeforeLength || !string.Equals(actual.BeforeSha256, entry.BeforeSha256, StringComparison.OrdinalIgnoreCase) || actual.BeforeLastWriteTimeUtc != entry.BeforeLastWriteTimeUtc || actual.AfterLength != entry.AfterLength || !string.Equals(actual.AfterSha256, entry.AfterSha256, StringComparison.OrdinalIgnoreCase) || actual.AfterLastWriteTimeUtc != entry.AfterLastWriteTimeUtc)
                {
                    throw new InvalidOperationException("还原后范围与恢复前不一致：" + entry.RelativePath);
                }
            }
        }

        /// <summary>要求重新扫描的冻结范围完全与历史一致，发现新增或外部改动即停止。</summary>
        /// <param name="plan">重新生成的完整范围计划。</param>
        private static void RequireRestoredScope(RestorePlan plan)
        {
            if (!plan.Success)
            {
                throw new InvalidOperationException("重新核对恢复范围失败：" + plan.Message);
            }
            foreach (RestorePlanEntry entry in plan.Entries)
            {
                if (entry.Action != RestoreAction.Keep)
                {
                    throw new InvalidOperationException("恢复范围在操作期间发生变化：" + entry.RelativePath);
                }
            }
        }

        /// <summary>确认重新规划时档案和历史清单仍是用户确认的版本。</summary>
        /// <param name="journal">冻结指纹的事务。</param>
        /// <param name="plan">重新生成的预览。</param>
        private static void RequireFingerprints(RestoreJournal journal, RestorePlan plan)
        {
            if (!string.Equals(journal.ProfileFingerprint, plan.ProfileFingerprint, StringComparison.OrdinalIgnoreCase) || !string.Equals(journal.SnapshotFingerprint, plan.SnapshotFingerprint, StringComparison.OrdinalIgnoreCase) || journal.Selection == null && plan.Selection != null || journal.Selection != null && !journal.Selection.IsEquivalentTo(plan.Selection))
            {
                throw new InvalidOperationException("软件档案、历史清单或恢复选区在操作期间发生变化。");
            }
        }

        /// <summary>检查目标状态并在不匹配时说明涉及的相对路径。</summary>
        /// <param name="root">受管根目录。</param>
        /// <param name="entry">事务记录。</param>
        /// <param name="after">true 表示恢复后的预期状态。</param>
        private void CheckState(string root, RestoreJournalEntry entry, bool after)
        {
            if (!MatchesState(root, entry, after))
            {
                throw new InvalidOperationException("文件或目录状态与计划不一致：" + entry.RelativePath);
            }
        }

        /// <summary>只读比较路径存在性及内容，路径存在时检查其实际位置和重解析点。</summary>
        /// <param name="root">受管根目录。</param>
        /// <param name="entry">事务记录。</param>
        /// <param name="after">true 比较恢复后的状态，false 比较恢复前的状态。</param>
        /// <returns>目标与指定状态一致时返回 true。</returns>
        private bool MatchesState(string root, RestoreJournalEntry entry, bool after)
        {
            string target = Candidate(root, entry.RelativePath);
            bool exists = SnapshotPaths.Exists(target);
            bool expected = entry.Kind == RestoreEntryKind.Directory ? entry.Action == RestoreAction.Keep || (entry.Action == RestoreAction.CreateDirectory ? after : !after) : after ? entry.Action != RestoreAction.Remove : entry.Action != RestoreAction.Add;
            if (!exists)
            {
                return !expected;
            }
            if (!expected)
            {
                return false;
            }
            string actual = ExistingTarget(root, entry.RelativePath, entry.Kind == RestoreEntryKind.Directory);
            if (entry.Kind == RestoreEntryKind.Directory)
            {
                return true;
            }
            long length = after ? entry.AfterLength : entry.BeforeLength;
            string hash = after ? entry.AfterSha256 : entry.BeforeSha256;
            return FileMatches(actual, length, hash);
        }

        /// <summary>将来源文件刷盘到目标同目录的唯一临时文件，校验后原子替换目标。</summary>
        /// <param name="journal">包含目标根目录及临时文件所有权的事务。</param>
        /// <param name="directory">持久化事务目录。</param>
        /// <param name="entry">目标相对路径。</param>
        /// <param name="source">已校验的来源文件。</param>
        /// <param name="length">期待的字节数。</param>
        /// <param name="hash">期待的 SHA-256。</param>
        /// <param name="timestamp">原始或快照的 UTC 修改时间。</param>
        /// <param name="expectAfter">写入前预期处于恢复后的状态；否则预期恢复前状态。</param>
        /// <param name="token">复制阶段取消请求。</param>
        /// <param name="progress">可选的任务进度。</param>
        private void ReplaceFile(RestoreJournal journal, string directory, RestoreJournalEntry entry, string source, long length, string hash, DateTime timestamp, bool expectAfter, CancellationToken token, IProgress<BackupProgress>? progress)
        {
            string root = journal.RootDirectory;
            string target = NewTarget(root, entry.RelativePath);
            string parent = Path.GetDirectoryName(target)!;
            string temporary = Path.Combine(parent, entry.TemporaryName);
            bool owned = false;
            try
            {
                using (FileStream stream = RestoreTemporaryFile.Create(temporary))
                {
                    owned = true;
                    RestoreTemporaryFile.GetIdentity(stream.SafeFileHandle, out uint volume, out ulong index);
                    entry.TemporaryCreated = true;
                    entry.TemporaryVolumeSerial = volume;
                    entry.TemporaryFileIndex = index;
                    RestoreJournalStorage.Write(directory, journal);
                    progress?.Report(new BackupProgress { Message = "已创建临时文件：" + entry.RelativePath });
                    CopyIntoTemporary(source, stream, length, hash, token);
                    File.SetLastWriteTimeUtc(stream.SafeFileHandle, timestamp);
                    target = NewTarget(root, entry.RelativePath);
                    token.ThrowIfCancellationRequested();
                    CheckState(root, entry, expectAfter);
                    RestoreTemporaryFile.Rename(stream.SafeFileHandle, target);
                    entry.TemporaryCreated = false;
                }
            }
            finally
            {
                if (owned && SnapshotPaths.Exists(temporary))
                {
                    ClearTemporary(root, entry);
                }
            }
        }

        /// <summary>清理持久化意图中登记的临时文件；重解析点和非文件实体会阻止处理。</summary>
        /// <param name="root">事务目标根目录。</param>
        /// <param name="entry">包含随机临时名称的事务项。</param>
        private void ClearTemporary(string root, RestoreJournalEntry entry)
        {
            if (entry.Kind != RestoreEntryKind.File)
            {
                return;
            }
            string? parent = Path.GetDirectoryName(entry.RelativePath);
            parent = string.IsNullOrEmpty(parent) ? "." : parent;
            string relative = parent == "." ? entry.TemporaryName : Path.Combine(parent, entry.TemporaryName);
            string target = Candidate(root, relative);
            if (SnapshotPaths.Exists(target))
            {
                if (!entry.TemporaryCreated)
                {
                    throw new InvalidOperationException("无法确认临时文件属于本次事务，未删除：" + target);
                }
                string actual = ExistingTarget(root, relative, false);
                RestoreTemporaryFile.DeleteOwned(actual, entry.TemporaryVolumeSerial, entry.TemporaryFileIndex);
            }
            entry.TemporaryCreated = false;
        }

        /// <summary>确认即将登记的随机临时名称尚未被其他文件占用。</summary>
        /// <param name="root">事务的目标根目录。</param>
        /// <param name="entry">事务文件项。</param>
        private static void EnsureTemporaryAbsent(string root, RestoreJournalEntry entry)
        {
            string parent = Path.GetDirectoryName(entry.RelativePath) ?? string.Empty;
            string relative = Path.Combine(parent, entry.TemporaryName);
            if (SnapshotPaths.Exists(Candidate(root, relative)))
            {
                throw new InvalidOperationException("恢复临时文件名称已被占用：" + relative);
            }
        }

        /// <summary>在独占持有目标句柄期间流式复制、刷盘并核对来源和临时文件内容。</summary>
        /// <param name="source">已校验的来源文件。</param>
        /// <param name="output">由事务独占持有的临时文件句柄。</param>
        /// <param name="length">预期长度。</param>
        /// <param name="hash">预期哈希。</param>
        /// <param name="token">复制取消请求。</param>
        private static void CopyIntoTemporary(string source, FileStream output, long length, string hash, CancellationToken token)
        {
            using FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != length)
            {
                throw new InvalidOperationException("来源文件长度已经变化：" + source);
            }
            byte[] buffer = new byte[1024 * 128];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
            output.Flush(true);
            input.Position = 0;
            output.Position = 0;
            string sourceHash = Convert.ToHexString(SHA256.HashData(input));
            string outputHash = Convert.ToHexString(SHA256.HashData(output));
            if (!string.Equals(sourceHash, hash, StringComparison.OrdinalIgnoreCase) || !string.Equals(outputHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("复制内容与事务记录不一致：" + source);
            }
        }

        /// <summary>在拒绝源文件写入的共享模式下复制、刷盘并核对两侧内容版本。</summary>
        /// <param name="source">源文件路径。</param>
        /// <param name="destination">必须不存在的目标文件路径。</param>
        /// <param name="length">预期长度。</param>
        /// <param name="hash">预期 SHA-256。</param>
        /// <param name="timestamp">非空时也检查源修改时间。</param>
        /// <param name="token">复制期间的取消请求。</param>
        /// <param name="existingDestination">是否使用刚由本事务创建的空临时文件。</param>
        private static void CopyChecked(string source, string destination, long length, string hash, DateTime? timestamp, CancellationToken token, bool existingDestination = false)
        {
            using (FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream output = new FileStream(destination, existingDestination ? FileMode.Open : FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (input.Length != length || timestamp.HasValue && File.GetLastWriteTimeUtc(source) != timestamp.Value)
                {
                    throw new InvalidOperationException("文件在操作前发生变化：" + source);
                }
                byte[] buffer = new byte[1024 * 128];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                }
                output.Flush(true);
            }
            CheckFile(source, length, hash);
            CheckFile(destination, length, hash);
        }

        /// <summary>以共享读取方式检查一个文件的长度和内容哈希。</summary>
        /// <param name="path">现有文件。</param>
        /// <param name="length">期望长度。</param>
        /// <param name="hash">期望哈希。</param>
        private static void CheckFile(string path, long length, string hash)
        {
            if (!FileMatches(path, length, hash))
            {
                throw new InvalidOperationException("文件内容与记录不一致：" + path);
            }
        }

        /// <summary>只读计算文件 SHA-256，并在读取期间禁止其他程序写入。</summary>
        /// <param name="path">现有文件。</param>
        /// <param name="length">期望长度。</param>
        /// <param name="hash">期望哈希。</param>
        /// <returns>长度与内容均一致时返回 true。</returns>
        private static bool FileMatches(string path, long length, string hash)
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return stream.Length == length && string.Equals(Convert.ToHexString(SHA256.HashData(stream)), hash, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>解析目标的相对路径，拒绝非法名称和越界。</summary>
        /// <param name="root">已经校验的根目录。</param>
        /// <param name="relative">事务中的相对路径。</param>
        /// <returns>根目录内的文本路径，尚需检查现有实体。</returns>
        private static string Candidate(string root, string relative)
        {
            if (!SnapshotPaths.TryNormalizeRelative(relative, false, out string normalized))
            {
                throw new InvalidOperationException("事务路径无效：" + relative);
            }
            return Path.Combine(root, normalized);
        }

        /// <summary>解析已存在的目标或事务文件，拒绝重解析点与根目录越界。</summary>
        /// <param name="root">边界根目录。</param>
        /// <param name="relative">实体相对路径。</param>
        /// <param name="directory">是否为目录。</param>
        /// <returns>经过实际路径校验的实体路径。</returns>
        private string ExistingTarget(string root, string relative, bool directory)
        {
            Require(_paths.Resolve(root, relative, directory, out string resolved));
            return resolved;
        }

        /// <summary>检查目标父目录的实际路径，并在目标存在时检查目标实体本身。</summary>
        /// <param name="root">受管根目录。</param>
        /// <param name="relative">相对路径。</param>
        /// <returns>可用于单项文件写入的目标路径。</returns>
        private string NewTarget(string root, string relative)
        {
            string candidate = Candidate(root, relative);
            string? parentRelative = Path.GetDirectoryName(relative);
            parentRelative = string.IsNullOrEmpty(parentRelative) ? "." : parentRelative;
            string parent = ExistingTarget(root, parentRelative, true);
            string target = Path.Combine(parent, Path.GetFileName(candidate));
            if (SnapshotPaths.Exists(target))
            {
                FileAttributes attributes = File.GetAttributes(target);
                ExistingTarget(root, relative, (attributes & FileAttributes.Directory) != 0);
            }
            return target;
        }

        /// <summary>将路径和实体校验结果转为操作边界可处理的失败。</summary>
        /// <param name="result">现有路径校验结果。</param>
        private static void Require(ValidationResult result)
        {
            if (!result.IsValid)
            {
                throw new InvalidOperationException(result.Message);
            }
        }

        /// <summary>识别应由事务边界记录并触发保全的取消、业务冲突及文件异常。</summary>
        /// <param name="exception">本次操作异常。</param>
        /// <returns>属于本操作可处理的失败时为 true。</returns>
        private static bool IsOperationFailure(Exception exception)
        {
            return exception is IOException || exception is UnauthorizedAccessException || exception is InvalidOperationException || exception is OperationCanceledException || exception is JsonException || exception is ArgumentException || exception is Win32Exception;
        }

        /// <summary>构造尚未修改目标的失败结果。</summary>
        /// <param name="message">失败原因。</param>
        /// <returns>明确未成功的结果。</returns>
        private static RestoreResult Failed(string message)
        {
            return new RestoreResult { Message = message };
        }
    }
}
