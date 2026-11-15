using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Restores;
using BackupSoftwareManagment.Core.Services;

namespace BackupSoftwareManagment.Tests
{
    /// <summary>在独立临时目录中验证历史恢复与故障还原的真实文件效果。</summary>
    internal sealed class RestoreRegressionTests
    {
        private readonly string _directory;
        private int _passed;

        /// <summary>绑定本次运行的独立恢复测试目录。</summary>
        /// <param name="directory">本次 GUID 验证目录下的子目录。</param>
        internal RestoreRegressionTests(string directory)
        {
            _directory = directory;
        }

        /// <summary>依次执行恢复计划、数据保护和失败还原的真实文件回归。</summary>
        /// <returns>实际通过的具名检查数量。</returns>
        internal int Run()
        {
            VerifyRestoreAndProtectedRecords();
            VerifySelectedFilesOnly();
            VerifyAllFilesAreNotDirectorySelection();
            VerifySelectedDirectory();
            VerifySelectedNestedDirectory();
            VerifySelectedEmptyDirectory();
            VerifySelectedEmptyDirectoryWithNewFile();
            VerifySelectedFileWithMissingParent();
            VerifySelectedDirectoryKeepsExtraFiles();
            VerifySelectedDirectoryIgnoresNewFiles();
            VerifySelectedEmptyDirectoryIgnoresNewFiles();
            VerifyPreserveUndoWithNewFileInCreatedDirectory();
            VerifyPreserveUndoWithNewEmptyDirectory();
            VerifyPreserveCreatedDirectoryInterruption();
            VerifyPreserveCreatedDirectoryCancellation();
            VerifyInterruptedRetainedDirectoryRollback();
            VerifyInterruptedRetainedDirectoryRemovedExternally();
            VerifyPreserveUndoRejectsDirectoryTypeChange();
            VerifyPreserveSelectionFailureRollback();
            VerifyPreserveSelectionInterruption();
            VerifyPreserveSelectionInvalidJournal();
            VerifyPreserveSelectionRejectsLinkedTarget();
            VerifyLegacyKeepSelectionCompatibility();
            VerifySelectedSyntheticDirectory();
            VerifySlashSeparatedManifest();
            VerifyInvalidSelections();
            VerifyFrozenPartialSelection();
            VerifySelectedFilesRollback();
            VerifySelectedFilesInterruption();
            VerifyDamagedPartialSelection();
            VerifyExpandedPartialSelection();
            VerifyLegacyJournalCompatibility();
            VerifySingleFileScope();
            VerifyMissingSelections();
            VerifyExtraDirectories();
            VerifyCorruptSnapshot();
            VerifyCurrentExclusionConflict();
            VerifyExecutableAndIdentityBlocking();
            VerifyRunningAssociatedProgram();
            VerifyCatalogProfileChanges();
            VerifyStalePlan();
            VerifyTemporaryNameCollision();
            VerifyNativeFailureAfterMutation();
            VerifyBeforeImageFailure();
            VerifyPayloadChangeBeforeCopy();
            VerifyUnchangedFilesInBeforeSnapshot();
            VerifyCancellationRollback();
            VerifyAddedAndRemovedRollback();
            VerifyBlockedRollbackRetry();
            VerifyProcessInterruption("intent");
            VerifyProcessInterruption("completed");
            VerifyProcessInterruption("written");
            VerifyProcessInterruption("temporary");
            VerifyReplacedTemporaryIdentity();
            VerifyUnpublishedStagingInterruption();
            VerifyPreparingWithoutPointer();
            VerifyRemovedDirectoryInterruption();
            VerifyInterruptedExternalChange();
            VerifyDamagedPendingRecord();
            VerifyTamperedPendingPath();
            VerifyTamperedTransactionPath();
            VerifyMissingPendingPointer();
            VerifyPendingProfileIdentity();
            VerifyLateSnapshotOrProfileChange(false);
            VerifyLateSnapshotOrProfileChange(true);
            VerifyUndo();
            VerifyUndoConflict();
            return _passed;
        }

        /// <summary>验证覆盖、补回和额外文件移出，并逐字节检查排除生产记录和未选择文件。</summary>
        private void VerifyRestoreAndProtectedRecords()
        {
            Fixture fixture = CreateFixture("restore-protected");
            Write(fixture.Root, @"Config\settings.cfg", "修改后的设备配置");
            File.Delete(Path.Combine(fixture.Root, @"Config\recipe.cfg"));
            Write(fixture.Root, @"Config\extra.cfg", "备份之后新增的配置");
            Write(fixture.Root, @"Config\Records\production.csv", "需要保留的新生产记录");
            Write(fixture.Root, "outside.cfg", "未选择目录之外的文件");
            byte[] records = File.ReadAllBytes(Path.Combine(fixture.Root, @"Config\Records\production.csv"));
            byte[] outside = File.ReadAllBytes(Path.Combine(fixture.Root, "outside.cfg"));

            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "完整历史和目标生成恢复计划：" + plan.Message);
            Check(HasAction(plan, @"Config\settings.cfg", RestoreAction.Replace), "修改的配置列为覆盖");
            Check(HasAction(plan, @"Config\recipe.cfg", RestoreAction.Add), "缺少的配方列为补回");
            Check(HasAction(plan, @"Config\extra.cfg", RestoreAction.Remove), "冻结目录内新增配置列为移出");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success, "按预览完成历史恢复：" + result.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "原始设备配置", "配置字节恢复为历史版本");
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "原始产品配方", "缺失配方按历史补回");
            Check(!File.Exists(Path.Combine(fixture.Root, @"Config\extra.cfg")), "新增配置已从原目录移出");
            Check(records.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Root, @"Config\Records\production.csv"))), "已排除的生产记录保持原样");
            Check(outside.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Root, "outside.cfg"))), "未选中的文件保持原样");
        }

        /// <summary>只恢复勾选的历史文件，并验证未选文件、生产记录和后续新增文件均保持原样。</summary>
        private void VerifySelectedFilesOnly()
        {
            Fixture fixture = CreateFixture("partial-files");
            Write(fixture.Root, @"Config\settings.cfg", "需要恢复的配置");
            Write(fixture.Root, @"Config\recipe.cfg", "未选中的配方");
            Write(fixture.Root, @"Config\later.cfg", "备份后新增文件");
            Write(fixture.Root, @"Config\other.exe", "不得恢复或覆盖的程序文件");
            Write(fixture.Root, @"Config\Records\production.csv", "当前生产记录");
            fixture.Profile.Scope.ExcludedPaths.Add(@"Config\recipe.cfg");
            RestoreSelection selection = new RestoreSelection { Files = new List<string> { @"Config\settings.cfg" } };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && HasAction(plan, @"Config\settings.cfg", RestoreAction.Replace), "单文件选择生成可执行计划：" + plan.Message);
            SnapshotHistoryResult history = fixture.Snapshots.LoadHistory(fixture.Library, fixture.Profile.Id);
            SnapshotManifest displayed = history.Entries[0].Manifest!;
            Check(plan.MatchesSnapshot(displayed), "恢复计划可确认匹配历史页展示的清单");
            displayed.Files[0].Length++;
            Check(!plan.MatchesSnapshot(displayed), "历史页展示的清单改变后不可与原计划匹配");
            Check(!plan.Entries.Any(entry => entry.Action == RestoreAction.Remove || entry.Action == RestoreAction.RemoveDirectory), "单文件选择不计划移出其他文件或目录");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && Read(fixture.Root, @"Config\settings.cfg") == "原始设备配置", "只恢复选择的配置：" + result.Message);
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "未选中的配方" && Read(fixture.Root, @"Config\later.cfg") == "备份后新增文件" && Read(fixture.Root, @"Config\other.exe") == "不得恢复或覆盖的程序文件" && Read(fixture.Root, @"Config\Records\production.csv") == "当前生产记录", "未选程序、其他文件及排除记录在部分恢复后保持原样");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复后外部更新的未选配方");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && Read(fixture.Root, @"Config\settings.cfg") == "需要恢复的配置", "可撤销单文件恢复：" + undone.Message);
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "恢复后外部更新的未选配方" && Read(fixture.Root, @"Config\later.cfg") == "备份后新增文件", "撤销单文件恢复不触碰已变化的未选文件");
        }

        /// <summary>逐个选择目录内所有历史文件，不等同于显式选择整个目录。</summary>
        private void VerifyAllFilesAreNotDirectorySelection()
        {
            Fixture fixture = CreateFixture("partial-all-files");
            Write(fixture.Root, @"Config\settings.cfg", "修改后的配置");
            Write(fixture.Root, @"Config\recipe.cfg", "修改后的配方");
            Write(fixture.Root, @"Config\later.cfg", "勾选所有文件时仍须保留");
            RestoreSelection selection = new RestoreSelection { Files = new List<string> { @"Config\settings.cfg", @"Config\recipe.cfg" }, RemoveExtras = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && !HasAction(plan, @"Config\later.cfg", RestoreAction.Remove), "逐个选择全部历史文件不计划移出新增文件：" + plan.Message);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && Read(fixture.Root, @"Config\settings.cfg") == "原始设备配置" && Read(fixture.Root, @"Config\recipe.cfg") == "原始产品配方" && Read(fixture.Root, @"Config\later.cfg") == "勾选所有文件时仍须保留", "逐个文件恢复不扩大为整目录：" + result.Message);
        }

        /// <summary>明确选择整个历史目录时，只在历史有效范围中保全并移出后续新增文件。</summary>
        private void VerifySelectedDirectory()
        {
            Fixture fixture = CreateFixture("partial-directory");
            Write(fixture.Root, @"Config\settings.cfg", "目录恢复前配置");
            Write(fixture.Root, @"Config\later.cfg", "需要保全的新增配置");
            Write(fixture.Root, @"Config\Records\production.csv", "目录外的受保护记录");
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { "Config" }, RemoveExtras = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && HasAction(plan, @"Config\later.cfg", RestoreAction.Remove), "整目录选择明确计划移出范围内新增文件：" + plan.Message);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && !File.Exists(Path.Combine(fixture.Root, @"Config\later.cfg")), "整目录恢复后新增配置已从原目录移出：" + result.Message);
            Check(Read(fixture.Root, @"Config\Records\production.csv") == "目录外的受保护记录", "整目录恢复保留排除的生产记录");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && Read(fixture.Root, @"Config\later.cfg") == "需要保全的新增配置", "撤销整目录恢复可找回被移出的文件：" + undone.Message);
        }

        /// <summary>选择历史子目录时，只处理子目录的有效内容和新增文件。</summary>
        private void VerifySelectedNestedDirectory()
        {
            Fixture fixture = CreateFixture("partial-nested-directory", nestedContent: true);
            Write(fixture.Root, @"Config\Nested\first.cfg", "子目录恢复前配置");
            Write(fixture.Root, @"Config\Nested\later.cfg", "子目录新增文件");
            Write(fixture.Root, @"Config\settings.cfg", "未选父目录的配置");
            Write(fixture.Root, @"Config\parent-extra.cfg", "未选父目录新增文件");
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { @"Config\Nested" } };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && HasAction(plan, @"Config\Nested\later.cfg", RestoreAction.Remove) && !HasAction(plan, @"Config\parent-extra.cfg", RestoreAction.Remove), "选择历史子目录只计划处理其范围内新增文件：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success && Read(fixture.Root, @"Config\Nested\first.cfg") == "原始子目录配置" && !File.Exists(Path.Combine(fixture.Root, @"Config\Nested\later.cfg")), "选择子目录恢复其历史文件并移出新增文件：" + restored.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "未选父目录的配置" && Read(fixture.Root, @"Config\parent-extra.cfg") == "未选父目录新增文件", "选择子目录不处理其父目录其他文件");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && Read(fixture.Root, @"Config\Nested\later.cfg") == "子目录新增文件" && Read(fixture.Root, @"Config\settings.cfg") == "未选父目录的配置", "撤销子目录恢复不影响父目录未选内容：" + undone.Message);
        }

        /// <summary>历史空目录可单独选择、补回并撤销，不依赖目录中存在文件。</summary>
        private void VerifySelectedEmptyDirectory()
        {
            Fixture fixture = CreateFixture("partial-empty-directory", nestedContent: true);
            string empty = Path.Combine(fixture.Root, @"Config\Empty");
            Directory.Delete(empty);
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { @"Config\Empty" } };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && HasAction(plan, @"Config\Empty", RestoreAction.CreateDirectory), "缺失的历史空目录可单独选择并生成补回计划：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success && Directory.Exists(empty), "可单独补回历史空目录：" + restored.Message);
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && !Directory.Exists(empty), "撤销空目录恢复后回到原先缺失状态：" + undone.Message);
        }

        /// <summary>选择原为空的历史目录时，其后新增文件同样先保全并移出。</summary>
        private void VerifySelectedEmptyDirectoryWithNewFile()
        {
            Fixture fixture = CreateFixture("partial-empty-directory-extra", nestedContent: true);
            Write(fixture.Root, @"Config\Empty\later.cfg", "空目录内后来新增的文件");
            Write(fixture.Root, @"Config\settings.cfg", "未选中的配置");
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { @"Config\Empty" } };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && HasAction(plan, @"Config\Empty\later.cfg", RestoreAction.Remove), "历史空目录内新增文件进入移出计划：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success && !File.Exists(Path.Combine(fixture.Root, @"Config\Empty\later.cfg")) && Read(fixture.Root, @"Config\settings.cfg") == "未选中的配置", "空目录恢复不处理未选文件：" + restored.Message);
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && Read(fixture.Root, @"Config\Empty\later.cfg") == "空目录内后来新增的文件", "撤销空目录恢复可找回新增文件：" + undone.Message);
        }

        /// <summary>所选文件及其父目录均缺失时，只创建所需目录并可在撤销时移除。</summary>
        private void VerifySelectedFileWithMissingParent()
        {
            Fixture fixture = CreateFixture("partial-missing-parent", nestedContent: true);
            string directory = Path.Combine(fixture.Root, @"Config\Nested");
            File.Delete(Path.Combine(directory, "first.cfg"));
            Directory.Delete(directory);
            Write(fixture.Root, @"Config\settings.cfg", "不得覆盖的父目录配置");
            RestoreSelection selection = new RestoreSelection { Files = new List<string> { @"Config\Nested\first.cfg" } };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && HasAction(plan, @"Config\Nested", RestoreAction.CreateDirectory) && HasAction(plan, @"Config\Nested\first.cfg", RestoreAction.Add), "缺失父目录的单文件可列出安全补回计划：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success && Read(fixture.Root, @"Config\Nested\first.cfg") == "原始子目录配置" && Read(fixture.Root, @"Config\settings.cfg") == "不得覆盖的父目录配置", "仅补回所选文件与所需父目录：" + restored.Message);
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && !Directory.Exists(directory) && Read(fixture.Root, @"Config\settings.cfg") == "不得覆盖的父目录配置", "撤销单文件恢复只移除本次创建的空父目录：" + undone.Message);
        }

        /// <summary>选择保留新增文件时，恢复和撤销均不处理该文件。</summary>
        private void VerifySelectedDirectoryKeepsExtraFiles()
        {
            Fixture fixture = CreateFixture("partial-directory-keep-extra");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            Write(fixture.Root, @"Config\later.cfg", "应该保留的新增文件");
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { "Config" }, RemoveExtras = false };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && !HasAction(plan, @"Config\later.cfg", RestoreAction.Remove), "保留策略不会计划移出新增文件：" + plan.Message);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && Read(fixture.Root, @"Config\later.cfg") == "应该保留的新增文件", "保留策略恢复时不移动新增文件：" + result.Message);
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && Read(fixture.Root, @"Config\later.cfg") == "应该保留的新增文件", "保留策略撤销后新增文件不变：" + undone.Message);
        }

        /// <summary>新版保留策略不读取、新增到事务或修改历史之外的文件、程序和目录。</summary>
        private void VerifySelectedDirectoryIgnoresNewFiles()
        {
            Fixture fixture = CreateFixture("preserve-extra-directory", nestedContent: true);
            Write(fixture.Root, @"Config\settings.cfg", "目录恢复前配置");
            File.Delete(Path.Combine(fixture.Root, @"Config\recipe.cfg"));
            Write(fixture.Root, @"Config\later.cfg", "被其他进程独占的新增文件");
            Write(fixture.Root, @"Config\production.dat", "备份后新增的生产数据");
            Write(fixture.Root, @"Config\other.exe", "备份后新增的程序");
            string extraDirectory = Path.Combine(fixture.Root, @"Config\AfterEmpty");
            Directory.CreateDirectory(extraDirectory);
            string linkTarget = Path.Combine(_directory, "preserve-extra-directory", "external-target");
            Directory.CreateDirectory(linkTarget);
            Write(linkTarget, "sentinel.dat", "链接目标的现有文件");
            string junction = Path.Combine(fixture.Root, @"Config\AfterLink");
            BackupRegressionTests.CreateTestJunction(junction, linkTarget);
            string lockedPath = Path.Combine(fixture.Root, @"Config\later.cfg");
            DateTime lockedTimestamp = File.GetLastWriteTimeUtc(lockedPath);
            byte[] lockedBytes = File.ReadAllBytes(lockedPath);
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { "Config" }, RemoveExtras = false, IgnoreExtraItems = true };
            using (FileStream held = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
                Check(plan.Success && HasAction(plan, @"Config\settings.cfg", RestoreAction.Replace) && HasAction(plan, @"Config\recipe.cfg", RestoreAction.Add), "保留策略正常生成覆盖和补回计划：" + plan.Message);
                Check(!plan.Entries.Any(entry => entry.RelativePath == @"Config\later.cfg" || entry.RelativePath == @"Config\production.dat" || entry.RelativePath == @"Config\other.exe" || entry.RelativePath == @"Config\AfterEmpty" || entry.RelativePath == @"Config\AfterLink"), "锁定文件、生产数据、程序及新增目录均不进入恢复计划");
                Write(fixture.Root, @"Config\production.dat", "预览后更新的生产数据");
                RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
                Check(restored.Success && Read(fixture.Root, @"Config\settings.cfg") == "原始设备配置" && Read(fixture.Root, @"Config\recipe.cfg") == "原始产品配方", "新增文件变化和独占不阻碍历史内容恢复：" + restored.Message);
                string operation = restored.OperationDirectory;
                JsonObject journal = JsonNode.Parse(File.ReadAllText(Path.Combine(operation, "transaction.json"), Encoding.UTF8))!.AsObject();
                Check((int?)journal["FormatVersion"] == 3 && (bool?)journal["Selection"]!["IgnoreExtraItems"] == true, "保留策略以新版事务冻结不处理新增项的语义");
                Check(!journal["Entries"]!.AsArray().Any(item => string.Equals((string?)item!["RelativePath"], @"Config\later.cfg", StringComparison.OrdinalIgnoreCase) || string.Equals((string?)item!["RelativePath"], @"Config\production.dat", StringComparison.OrdinalIgnoreCase)), "新增文件不进入恢复前镜像事务清单");
                Write(fixture.Root, @"Config\production.dat", "恢复后继续更新的生产数据");
                RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
                Check(undone.Success && Read(fixture.Root, @"Config\settings.cfg") == "目录恢复前配置" && !File.Exists(Path.Combine(fixture.Root, @"Config\recipe.cfg")), "新增文件变化和独占不阻碍撤销：" + undone.Message);
                Check(Read(fixture.Root, @"Config\production.dat") == "恢复后继续更新的生产数据", "撤销不覆盖恢复后的生产数据更新");
            }
            Check(lockedBytes.SequenceEqual(File.ReadAllBytes(lockedPath)) && File.GetLastWriteTimeUtc(lockedPath) == lockedTimestamp, "独占新增文件的内容和修改时间保持不变");
            Check(Read(fixture.Root, @"Config\other.exe") == "备份后新增的程序" && Directory.Exists(extraDirectory) && (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0 && Read(linkTarget, "sentinel.dat") == "链接目标的现有文件", "新增程序、空目录及链接和链接目标均保持原样");
        }

        /// <summary>原为空的历史目录有新增文件时，保留策略不因额外内容而处理或阻断。</summary>
        private void VerifySelectedEmptyDirectoryIgnoresNewFiles()
        {
            Fixture fixture = CreateFixture("preserve-extra-empty-directory", nestedContent: true);
            Write(fixture.Root, @"Config\Empty\production.dat", "历史空目录中新增的生产数据");
            Write(fixture.Root, @"Config\Empty\new.exe", "历史空目录中新增的程序");
            string addedDirectory = Path.Combine(fixture.Root, @"Config\Empty\new-folder");
            Directory.CreateDirectory(addedDirectory);
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { @"Config\Empty" }, RemoveExtras = false, IgnoreExtraItems = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && !plan.Entries.Any(entry => entry.RelativePath.StartsWith(@"Config\Empty\", StringComparison.OrdinalIgnoreCase)), "历史空目录中的新增内容不进入保留策略计划：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success && Read(fixture.Root, @"Config\Empty\production.dat") == "历史空目录中新增的生产数据" && Read(fixture.Root, @"Config\Empty\new.exe") == "历史空目录中新增的程序" && Directory.Exists(addedDirectory), "恢复历史空目录时保留新增数据、程序和目录：" + restored.Message);
        }

        /// <summary>恢复创建的目录内后来新增文件时，撤销应保留新增文件与其必要父目录。</summary>
        private void VerifyPreserveUndoWithNewFileInCreatedDirectory()
        {
            Fixture fixture = CreateFixture("preserve-created-directory-undo", nestedContent: true);
            string parent = Path.Combine(fixture.Root, @"Config\Deep");
            string directory = Path.Combine(parent, "Level");
            File.Delete(Path.Combine(directory, "child.cfg"));
            Directory.Delete(directory);
            Directory.Delete(parent);
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { @"Config\Deep\Level" }, RemoveExtras = false, IgnoreExtraItems = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && HasAction(plan, @"Config\Deep", RestoreAction.CreateDirectory) && HasAction(plan, @"Config\Deep\Level", RestoreAction.CreateDirectory) && HasAction(plan, @"Config\Deep\Level\child.cfg", RestoreAction.Add), "恢复前缺失多级目录时生成补回计划：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success && Read(fixture.Root, @"Config\Deep\Level\child.cfg") == "原始多级配置", "先补回缺失历史文件与多级目录：" + restored.Message);
            Write(fixture.Root, @"Config\Deep\Level\production.dat", "恢复后新增的生产数据");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && !undone.Pending && !File.Exists(Path.Combine(directory, "child.cfg")), "存在新增文件时仍可撤销补回的历史文件：" + undone.Message);
            Check(Directory.Exists(parent) && Directory.Exists(directory) && Read(fixture.Root, @"Config\Deep\Level\production.dat") == "恢复后新增的生产数据", "撤销保留新增数据及所有必要父目录");
            Check(undone.Message.Contains("所选文件") && undone.Message.Contains("新增内容") && undone.Message.Contains("必要目录已保留"), "撤销结果明确提示保留新增内容和必要目录：" + undone.Message);
        }

        /// <summary>恢复创建的多级目录内后来新增空目录时，撤销保留该空目录与必要父目录。</summary>
        private void VerifyPreserveUndoWithNewEmptyDirectory()
        {
            Fixture fixture = CreateFixture("preserve-created-directory-empty", nestedContent: true);
            string parent = Path.Combine(fixture.Root, @"Config\Deep");
            string directory = Path.Combine(parent, "Level");
            File.Delete(Path.Combine(directory, "child.cfg"));
            Directory.Delete(directory);
            Directory.Delete(parent);
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { @"Config\Deep\Level" }, RemoveExtras = false, IgnoreExtraItems = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success, "为新增空目录测试先完成恢复：" + restored.Message);
            string newEmpty = Path.Combine(directory, "new-empty");
            Directory.CreateDirectory(newEmpty);
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && !undone.Pending && !File.Exists(Path.Combine(directory, "child.cfg")), "存在新增空目录时仍可撤销补回文件：" + undone.Message);
            Check(Directory.Exists(parent) && Directory.Exists(directory) && Directory.Exists(newEmpty), "撤销保留新增空目录及多级必要父目录");
        }

        /// <summary>恢复创建多级目录后中断，外部新增文件仍须保留且可完成还原。</summary>
        private void VerifyPreserveCreatedDirectoryInterruption()
        {
            Fixture fixture = CreateFixture("preserve-created-directory-interruption", nestedContent: true);
            string parent = Path.Combine(fixture.Root, @"Config\Deep");
            string directory = Path.Combine(parent, "Level");
            File.Delete(Path.Combine(directory, "child.cfg"));
            Directory.Delete(directory);
            Directory.Delete(parent);
            StopRestoreWorkerAtCheckpoint(fixture, "written-deep-file", selectionMode: "preserve-deep");
            Check(Read(fixture.Root, @"Config\Deep\Level\child.cfg") == "原始多级配置", "测试子进程在补回历史文件后中断");
            Write(fixture.Root, @"Config\Deep\Level\production.dat", "中断后新增的生产数据");
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending && !File.Exists(Path.Combine(directory, "child.cfg")), "中断后可移除原先不存在的历史文件：" + rollback.Message);
            Check(Directory.Exists(parent) && Directory.Exists(directory) && Read(fixture.Root, @"Config\Deep\Level\production.dat") == "中断后新增的生产数据", "中断还原保留新增数据与多级必要父目录");
            Check(rollback.Message.Contains("所选文件") && rollback.Message.Contains("新增内容") && rollback.Message.Contains("必要目录已保留"), "中断还原结果明确提示保留新增内容和必要目录：" + rollback.Message);
        }

        /// <summary>部分恢复创建多级目录后取消，外部新增数据仍须保留且可完成还原。</summary>
        private void VerifyPreserveCreatedDirectoryCancellation()
        {
            Fixture fixture = CreateFixture("preserve-created-directory-cancel", nestedContent: true);
            string parent = Path.Combine(fixture.Root, @"Config\Deep");
            string directory = Path.Combine(parent, "Level");
            File.Delete(Path.Combine(directory, "child.cfg"));
            Directory.Delete(directory);
            Directory.Delete(parent);
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { @"Config\Deep\Level" }, RemoveExtras = false, IgnoreExtraItems = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success, "多级目录取消场景生成恢复计划：" + plan.Message);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            PreserveCancellationProgress progress = new PreserveCancellationProgress(fixture.Root, cancellation, @"Config\Deep\Level\child.cfg", @"Config\Deep\Level\production.dat");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && result.RolledBack && !result.Pending && !File.Exists(Path.Combine(directory, "child.cfg")), "新增生产数据后取消可还原补回文件：" + result.Message);
            Check(Directory.Exists(parent) && Directory.Exists(directory) && Read(fixture.Root, @"Config\Deep\Level\production.dat") == "取消时生产数据更新", "取消还原保留新增生产数据及多级父目录");
            Check(result.Message.Contains("所选文件") && result.Message.Contains("新增内容") && result.Message.Contains("必要目录已保留"), "取消还原结果明确提示保留新增内容和必要目录：" + result.Message);
        }

        /// <summary>保留必要父目录的还原阶段再被中断，重启后仍可继续且不触碰新增数据。</summary>
        private void VerifyInterruptedRetainedDirectoryRollback()
        {
            Fixture fixture = CreateFixture("preserve-interrupted-retain", nestedContent: true);
            string parent = Path.Combine(fixture.Root, @"Config\Deep");
            string directory = Path.Combine(parent, "Level");
            File.Delete(Path.Combine(directory, "child.cfg"));
            Directory.Delete(directory);
            Directory.Delete(parent);
            StopRestoreWorkerAtCheckpoint(fixture, "written-deep-file", selectionMode: "preserve-deep");
            Write(fixture.Root, @"Config\Deep\Level\production.dat", "还原中断前新增数据");
            StopRestoreWorkerAtCheckpoint(fixture, "retained-deep", selectionMode: "rollback-deep");
            Check(!File.Exists(Path.Combine(directory, "child.cfg")) && Read(fixture.Root, @"Config\Deep\Level\production.dat") == "还原中断前新增数据", "第二次中断发生在历史文件已移除、父目录已保留之后");
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending, "保留父目录的还原再次中断后可重试：" + rollback.Message);
            Check(Directory.Exists(parent) && Directory.Exists(directory) && Read(fixture.Root, @"Config\Deep\Level\production.dat") == "还原中断前新增数据", "重复中断还原仍保留新增数据及多级父目录");
        }

        /// <summary>记录保留目录后中断，目录被外部移除时重试不应继续报告保留。</summary>
        private void VerifyInterruptedRetainedDirectoryRemovedExternally()
        {
            Fixture fixture = CreateFixture("preserve-interrupted-retain-removed", nestedContent: true);
            string parent = Path.Combine(fixture.Root, @"Config\Deep");
            string directory = Path.Combine(parent, "Level");
            File.Delete(Path.Combine(directory, "child.cfg"));
            Directory.Delete(directory);
            Directory.Delete(parent);
            StopRestoreWorkerAtCheckpoint(fixture, "written-deep-file", selectionMode: "preserve-deep");
            Write(fixture.Root, @"Config\Deep\Level\production.dat", "还原中断前新增数据");
            StopRestoreWorkerAtCheckpoint(fixture, "retained-deep", selectionMode: "rollback-deep");
            Check(!File.Exists(Path.Combine(directory, "child.cfg")) && Read(fixture.Root, @"Config\Deep\Level\production.dat") == "还原中断前新增数据", "目录已记录保留后再次中断");
            File.Delete(Path.Combine(directory, "production.dat"));
            Directory.Delete(directory);
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending && !Directory.Exists(parent), "保留目录被外部移除后重试恢复前状态：" + rollback.Message);
            Check(!rollback.Message.Contains("新增内容") && !rollback.Message.Contains("必要目录已保留"), "已被外部移除的目录不再误报保留：" + rollback.Message);
        }

        /// <summary>历史目录在恢复后被替换为文件时，撤销须阻断且不得覆盖外部文件。</summary>
        private void VerifyPreserveUndoRejectsDirectoryTypeChange()
        {
            Fixture fixture = CreateFixture("preserve-directory-type-change", nestedContent: true);
            string directory = Path.Combine(fixture.Root, @"Config\Deep\Level");
            File.Delete(Path.Combine(directory, "child.cfg"));
            Directory.Delete(directory);
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { @"Config\Deep\Level" }, RemoveExtras = false, IgnoreExtraItems = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success, "目录类型冲突夹具先完成恢复：" + restored.Message);
            File.Delete(Path.Combine(directory, "child.cfg"));
            Directory.Delete(directory);
            Write(fixture.Root, @"Config\Deep\Level", "外部程序创建的普通文件");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(!undone.Success && Read(fixture.Root, @"Config\Deep\Level") == "外部程序创建的普通文件", "撤销遇到目录被替换为文件时不覆盖外部文件");
        }

        /// <summary>新版保留策略的恢复中途取消后只还原历史文件，新增数据的同期变化不受影响。</summary>
        private void VerifyPreserveSelectionFailureRollback()
        {
            Fixture fixture = CreateFixture("preserve-extra-cancel");
            Write(fixture.Root, @"Config\settings.cfg", "取消前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "取消前配方");
            Write(fixture.Root, @"Config\production.dat", "取消前生产数据");
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { "Config" }, RemoveExtras = false, IgnoreExtraItems = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success, "保留新增文件的取消场景生成计划：" + plan.Message);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            PreserveCancellationProgress progress = new PreserveCancellationProgress(fixture.Root, cancellation);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && result.RolledBack && !result.Pending, "保留策略取消后成功还原已写入的历史文件：" + result.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "取消前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "取消前配方" && Read(fixture.Root, @"Config\production.dat") == "取消时生产数据更新", "失败还原不覆盖期间更新的新增生产数据");
        }

        /// <summary>新版保留策略真实进程中断后，新增文件变化不阻断重启还原。</summary>
        private void VerifyPreserveSelectionInterruption()
        {
            Fixture fixture = CreateFixture("preserve-extra-interruption");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "中断前配方");
            Write(fixture.Root, @"Config\production.dat", "中断前生产数据");
            StopRestoreWorkerAtCheckpoint(fixture, "written", selectionMode: "preserve-directory");
            Write(fixture.Root, @"Config\production.dat", "中断后更新的生产数据");
            Write(fixture.Root, @"Config\new-after-interrupt.exe", "中断后新增程序");
            RestoreService restarted = CreateRestartedService(fixture);
            PendingRestoreResult pending = restarted.GetPending(fixture.Library, fixture.Profiles);
            Check(pending.HasPending && pending.CanRollback, "新版目录保留事务中断后可识别并确认目标");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending, "新增内容变化后仍可还原新版事务：" + rollback.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "中断前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "中断前配方" && Read(fixture.Root, @"Config\production.dat") == "中断后更新的生产数据" && Read(fixture.Root, @"Config\new-after-interrupt.exe") == "中断后新增程序", "中断还原只恢复历史文件并保留后来新增内容");
        }

        /// <summary>新版事务缺少保留标志或同时要求移除新增文件时保持阻断。</summary>
        private void VerifyPreserveSelectionInvalidJournal()
        {
            Fixture fixture = CreateFixture("preserve-extra-invalid-journal");
            Write(fixture.Root, @"Config\settings.cfg", "待保全配置");
            Write(fixture.Root, @"Config\production.dat", "不得触碰的新增数据");
            StopRestoreWorkerAtCheckpoint(fixture, "intent", selectionMode: "preserve-directory");
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            string journalPath = Path.Combine(operation, "transaction.json");
            JsonObject journal = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            Check((int?)journal["FormatVersion"] == 3 && (bool?)journal["Selection"]!["IgnoreExtraItems"] == true, "中断事务记录新版明确保留标志");
            JsonObject originalSelection = (JsonObject)journal["Selection"]!.DeepClone();
            journal["Selection"]!.AsObject().Remove("IgnoreExtraItems");
            File.WriteAllText(journalPath, journal.ToJsonString(), new UTF8Encoding(false));
            RestoreService restarted = CreateRestartedService(fixture);
            PendingRestoreResult missingFlag = restarted.GetPending(fixture.Library, fixture.Profiles);
            Check(missingFlag.HasPending && !missingFlag.CanRollback, "新版事务缺失保留标志时阻止自动处理");
            journal["Selection"] = originalSelection;
            journal["Selection"]!["RemoveExtras"] = true;
            File.WriteAllText(journalPath, journal.ToJsonString(), new UTF8Encoding(false));
            byte[] contradictory = File.ReadAllBytes(journalPath);
            RestoreResult result = restarted.RollbackPending(fixture.Profiles);
            Check(result.Pending && !result.RolledBack && contradictory.SequenceEqual(File.ReadAllBytes(journalPath)), "互相矛盾的新增文件策略阻断还原并保留记录");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "待保全配置" && Read(fixture.Root, @"Config\production.dat") == "不得触碰的新增数据", "损坏的新事务不修改目标文件");
        }

        /// <summary>保留新增内容不允许已选历史文件通过重解析点写到其他目录。</summary>
        private void VerifyPreserveSelectionRejectsLinkedTarget()
        {
            Fixture fixture = CreateFixture("preserve-selected-link", nestedContent: true);
            string original = Path.Combine(fixture.Root, @"Config\Nested");
            string moved = Path.Combine(fixture.Root, @"Config\OriginalNested");
            Directory.Move(original, moved);
            string outside = Path.Combine(_directory, "preserve-selected-link", "external-target");
            Directory.CreateDirectory(outside);
            Write(outside, "first.cfg", "链接外的文件不可覆盖");
            BackupRegressionTests.CreateTestJunction(original, outside);
            RestoreSelection selection = new RestoreSelection { Files = new List<string> { @"Config\Nested\first.cfg" }, RemoveExtras = false, IgnoreExtraItems = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(!plan.Success && Read(outside, "first.cfg") == "链接外的文件不可覆盖", "已选目标路径穿过 junction 时阻止恢复并保留链接外数据");
            Check(Read(moved, "first.cfg") == "原始子目录配置", "阻断时原先移动的夹具文件保持原样");
        }

        /// <summary>旧版不移出策略事务继续保留原有扫描、冲突和重启还原语义。</summary>
        private void VerifyLegacyKeepSelectionCompatibility()
        {
            Fixture fixture = CreateFixture("legacy-v2-keep-selection");
            Write(fixture.Root, @"Config\settings.cfg", "旧版事务恢复前配置");
            Write(fixture.Root, @"Config\later.cfg", "旧版事务已记录的新增文件");
            string extra = Path.Combine(fixture.Root, @"Config\later.cfg");
            DateTime originalTime = File.GetLastWriteTimeUtc(extra);
            StopRestoreWorkerAtCheckpoint(fixture, "written", selectionMode: "legacy-keep-directory");
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            string journalPath = Path.Combine(operation, "transaction.json");
            JsonObject journal = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            Check((int?)journal["FormatVersion"] == 2 && (bool?)journal["Selection"]!["RemoveExtras"] == false && !journal["Selection"]!.AsObject().ContainsKey("IgnoreExtraItems"), "旧版 v2 保留策略维持原有 JSON 形状");
            Check(journal["Entries"]!.AsArray().Any(item => string.Equals((string?)item!["RelativePath"], @"Config\later.cfg", StringComparison.OrdinalIgnoreCase)), "旧版保留策略仍记录当时的新增文件");
            Write(fixture.Root, @"Config\later.cfg", "旧版事务中断后发生变化");
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult conflict = restarted.RollbackPending(fixture.Profiles);
            Check(conflict.Pending && !conflict.RolledBack && Read(fixture.Root, @"Config\later.cfg") == "旧版事务中断后发生变化", "旧版 v2 中断后新增文件变化仍按原约束阻断");
            Write(fixture.Root, @"Config\later.cfg", "旧版事务已记录的新增文件");
            File.SetLastWriteTimeUtc(extra, originalTime);
            RestoreResult retried = restarted.RollbackPending(fixture.Profiles);
            Check(retried.RolledBack && !retried.Pending && Read(fixture.Root, @"Config\settings.cfg") == "旧版事务恢复前配置", "旧版 v2 恢复原状态后可以继续还原：" + retried.Message);
            JsonObject updated = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            Check((int?)updated["FormatVersion"] == 2 && !updated["Selection"]!.AsObject().ContainsKey("IgnoreExtraItems"), "旧版 v2 回写不引入新字段");
        }

        /// <summary>展示用的历史单文件父目录不能扩大冻结范围或处理其兄弟文件。</summary>
        private void VerifySelectedSyntheticDirectory()
        {
            Fixture fixture = CreateFixture("partial-synthetic-parent", nestedSingleFile: true);
            Write(fixture.Root, @"Config\settings.cfg", "单文件恢复前配置");
            Write(fixture.Root, @"Config\sibling.cfg", "历史范围外的同级文件");
            RestoreSelection selection = new RestoreSelection { Directories = new List<string> { "Config" }, RemoveExtras = true };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && !HasAction(plan, @"Config\sibling.cfg", RestoreAction.Remove), "选择历史单文件的父目录不会扩张范围：" + plan.Message);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && Read(fixture.Root, @"Config\settings.cfg") == "原始设备配置" && Read(fixture.Root, @"Config\sibling.cfg") == "历史范围外的同级文件", "父目录选择只恢复冻结的文件并保留同级文件：" + result.Message);
        }

        /// <summary>历史清单使用合法正斜杠分隔时，选择、恢复及撤销仍使用同一规范路径。</summary>
        private void VerifySlashSeparatedManifest()
        {
            Fixture fixture = CreateFixture("partial-slash-manifest");
            string manifestPath = Path.Combine(fixture.SnapshotDirectory, "manifest.json");
            JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8))!.AsObject();
            foreach (JsonNode? item in manifest["Files"]!.AsArray())
            {
                JsonObject file = item!.AsObject();
                file["RelativePath"] = ((string)file["RelativePath"]!).Replace('\\', '/');
            }
            File.WriteAllText(manifestPath, manifest.ToJsonString(), new UTF8Encoding(false));
            Write(fixture.Root, @"Config\settings.cfg", "正斜杠场景恢复前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "正斜杠场景未选配方");
            RestoreSelection selection = new RestoreSelection { Files = new List<string> { "Config/settings.cfg" } };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && HasAction(plan, @"Config\settings.cfg", RestoreAction.Replace), "正斜杠历史可生成规范化部分恢复计划：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success && Read(fixture.Root, @"Config\settings.cfg") == "原始设备配置" && Read(fixture.Root, @"Config\recipe.cfg") == "正斜杠场景未选配方", "正斜杠历史部分恢复不影响未选文件：" + restored.Message);
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && Read(fixture.Root, @"Config\settings.cfg") == "正斜杠场景恢复前配置", "正斜杠历史的部分恢复可以撤销：" + undone.Message);
            fixture.Profile.Scope.ExcludedPaths.Add(@"Config\settings.cfg");
            RestorePlan excluded = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(!excluded.Success && Read(fixture.Root, @"Config\settings.cfg") == "正斜杠场景恢复前配置", "正斜杠清单不能绕过当前新增的排除项");
        }

        /// <summary>空选择、越界路径和不属于历史清单的文件均不得退化为整套恢复。</summary>
        private void VerifyInvalidSelections()
        {
            Fixture fixture = CreateFixture("partial-invalid");
            RestorePlan empty = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, new RestoreSelection(), CancellationToken.None);
            Check(!empty.Success, "没有勾选时禁止生成恢复计划");
            RestoreSelection unknown = new RestoreSelection { Files = new List<string> { @"Config\not-in-history.cfg" } };
            Check(!fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, unknown, CancellationToken.None).Success, "不属于历史的文件不能被选择");
            RestoreSelection escape = new RestoreSelection { Files = new List<string> { @"..\outside.cfg" } };
            Check(!fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, escape, CancellationToken.None).Success, "越界选择不能生成恢复计划");
            RestoreSelection executable = new RestoreSelection { Files = new List<string> { @"Config\program.exe" } };
            Check(!fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, executable, CancellationToken.None).Success, "不能选择 exe 作为恢复文件");
        }

        /// <summary>预览冻结独立选区，输入修改或对计划的篡改不能扩大本次恢复范围。</summary>
        private void VerifyFrozenPartialSelection()
        {
            Fixture fixture = CreateFixture("partial-frozen-selection");
            Write(fixture.Root, @"Config\settings.cfg", "冻结前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "冻结前未选配方");
            RestoreSelection selection = new RestoreSelection { Files = new List<string> { @"Config\settings.cfg" } };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success && plan.Selection != null && plan.Selection.Files.Count == 1, "预览生成独立的单文件选区：" + plan.Message);
            selection.Files.Add(@"Config\recipe.cfg");
            Check(plan.Selection!.Files.Count == 1, "修改原始勾选不会改变已冻结计划");
            plan.Selection.Files.Add(@"Config\recipe.cfg");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(!result.Success && Read(fixture.Root, @"Config\settings.cfg") == "冻结前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "冻结前未选配方", "篡改计划选区导致复核失败且不修改目标");
        }

        /// <summary>部分恢复写入后取消，自动还原所选项且不影响未选内容。</summary>
        private void VerifySelectedFilesRollback()
        {
            Fixture fixture = CreateFixture("partial-cancel");
            Write(fixture.Root, @"Config\settings.cfg", "部分恢复前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "不参与恢复的配方");
            RestoreSelection selection = new RestoreSelection { Files = new List<string> { @"Config\settings.cfg" } };
            RestorePlan plan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, selection, CancellationToken.None);
            Check(plan.Success, "部分恢复取消场景生成计划：" + plan.Message);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using RestoreProgress progress = new RestoreProgress(fixture.Root, cancellation, false);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && result.RolledBack && !result.Pending, "部分恢复取消后自动还原：" + result.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "部分恢复前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "不参与恢复的配方", "部分恢复取消后所选及未选内容均正确");
        }

        /// <summary>真实中断部分恢复后，未选文件的外部修改不应阻碍或被还原覆盖。</summary>
        private void VerifySelectedFilesInterruption()
        {
            Fixture fixture = CreateFixture("partial-interruption");
            Write(fixture.Root, @"Config\settings.cfg", "部分中断前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "部分中断前未选配方");
            StopRestoreWorkerAtCheckpoint(fixture, "written", true);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "原始设备配置", "部分恢复已实际写入后终止测试进程");
            Write(fixture.Root, @"Config\recipe.cfg", "中断后外部更新的未选配方");
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending().HasPending, "重启发现部分恢复的未完成事务");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending, "部分恢复中断后可按冻结选择还原：" + rollback.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "部分中断前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "中断后外部更新的未选配方", "中断还原不覆盖未选文件的外部修改");
        }

        /// <summary>部分恢复事务的选择缺失时必须阻断，不能退化成整套历史。</summary>
        private void VerifyDamagedPartialSelection()
        {
            Fixture fixture = CreateFixture("partial-damaged-selection");
            Write(fixture.Root, @"Config\settings.cfg", "部分事务原配置");
            Write(fixture.Root, @"Config\recipe.cfg", "不得被碰触的配方");
            StopRestoreWorkerAtCheckpoint(fixture, "intent", true);
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            string journalPath = Path.Combine(operation, "transaction.json");
            JsonObject journal = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            Check((int?)journal["FormatVersion"] == 2, "部分恢复使用与旧全量事务区分的格式");
            journal["Selection"]!.AsObject().Remove("RemoveExtras");
            File.WriteAllText(journalPath, journal.ToJsonString(), new UTF8Encoding(false));
            RestoreService restarted = CreateRestartedService(fixture);
            PendingRestoreResult missingPolicy = restarted.GetPending(fixture.Library, fixture.Profiles);
            Check(missingPolicy.HasPending && !missingPolicy.CanRollback, "部分事务缺失新增文件策略时禁止默认扩大处理范围");
            journal["Selection"] = null;
            File.WriteAllText(journalPath, journal.ToJsonString(), new UTF8Encoding(false));
            byte[] damaged = File.ReadAllBytes(journalPath);
            PendingRestoreResult pending = restarted.GetPending(fixture.Library, fixture.Profiles);
            Check(pending.HasPending && !pending.CanRollback, "部分事务缺失选择时保持阻断");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.Pending && !rollback.RolledBack, "损坏的部分事务不会被当作整套恢复还原");
            Check(damaged.SequenceEqual(File.ReadAllBytes(journalPath)) && Read(fixture.Root, @"Config\settings.cfg") == "部分事务原配置" && Read(fixture.Root, @"Config\recipe.cfg") == "不得被碰触的配方", "损坏选择保留证据且不修改任何目标文件");
        }

        /// <summary>中断后事务被篡改为扩大选区时，不得依赖扩大后的范围进行还原。</summary>
        private void VerifyExpandedPartialSelection()
        {
            Fixture fixture = CreateFixture("partial-expanded-selection");
            Write(fixture.Root, @"Config\settings.cfg", "扩大选区前的配置");
            Write(fixture.Root, @"Config\recipe.cfg", "不得扩大到的配方");
            StopRestoreWorkerAtCheckpoint(fixture, "intent", true);
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            string journalPath = Path.Combine(operation, "transaction.json");
            JsonObject journal = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            journal["Selection"]!["Directories"]!.AsArray().Add("Config");
            File.WriteAllText(journalPath, journal.ToJsonString(), new UTF8Encoding(false));
            RestoreService restarted = CreateRestartedService(fixture);
            PendingRestoreResult pending = restarted.GetPending(fixture.Library, fixture.Profiles);
            Check(pending.HasPending && !pending.CanRollback, "被扩大选区且缺少对应事务项时禁止还原");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.Pending && !rollback.RolledBack && Read(fixture.Root, @"Config\recipe.cfg") == "不得扩大到的配方", "选区被篡改不会修改原本未选的配方");
        }

        /// <summary>旧版整套恢复事务仍能还原，写回时不添加旧程序不能识别的选择字段。</summary>
        private void VerifyLegacyJournalCompatibility()
        {
            Fixture fixture = CreateFixture("legacy-v1-journal");
            Write(fixture.Root, @"Config\settings.cfg", "旧事务中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "written");
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            string journalPath = Path.Combine(operation, "transaction.json");
            JsonObject journal = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            Check((int?)journal["FormatVersion"] == 1 && !journal.ContainsKey("Selection"), "旧整套事务保持 v1 且不包含选择字段");
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending && Read(fixture.Root, @"Config\settings.cfg") == "旧事务中断前配置", "旧整套事务仍可中断还原：" + rollback.Message);
            JsonObject updated = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            Check((int?)updated["FormatVersion"] == 1 && !updated.ContainsKey("Selection"), "旧事务写回后仍维持原 JSON 格式");
        }

        /// <summary>验证仅选单文件时不处理其兄弟文件，包括备份后新增的同级文件。</summary>
        private void VerifySingleFileScope()
        {
            Fixture fixture = CreateFixture("single-file", true);
            Write(fixture.Root, "standalone.cfg", "修改后的单文件");
            Write(fixture.Root, "sibling.cfg", "不应移出的兄弟文件");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "单文件范围生成恢复计划：" + plan.Message);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && Read(fixture.Root, "standalone.cfg") == "原始单文件", "单文件恢复历史字节：" + result.Message);
            Check(Read(fixture.Root, "sibling.cfg") == "不应移出的兄弟文件", "单文件恢复不处理兄弟文件");
        }

        /// <summary>所有显式包含文件或目录均缺失时仍可按历史创建实体。</summary>
        private void VerifyMissingSelections()
        {
            Fixture file = CreateFixture("missing-single", true);
            File.Delete(Path.Combine(file.Root, "standalone.cfg"));
            RestorePlan filePlan = Prepare(file);
            Check(filePlan.Success && HasAction(filePlan, "standalone.cfg", RestoreAction.Add), "显式单文件缺失时预览补回");
            RestoreResult fileResult = file.Restores.Execute(file.Library, file.Profile, file.Profiles, filePlan, CancellationToken.None);
            Check(fileResult.Success && Read(file.Root, "standalone.cfg") == "原始单文件", "显式单文件缺失后恢复内容");

            Fixture directory = CreateFixture("missing-directory");
            File.Delete(Path.Combine(directory.Root, @"Config\settings.cfg"));
            File.Delete(Path.Combine(directory.Root, @"Config\recipe.cfg"));
            File.Delete(Path.Combine(directory.Root, @"Config\Records\production.csv"));
            Directory.Delete(Path.Combine(directory.Root, @"Config\Records"));
            Directory.Delete(Path.Combine(directory.Root, "Config"));
            RestorePlan directoryPlan = Prepare(directory);
            Check(directoryPlan.Success && HasAction(directoryPlan, "Config", RestoreAction.CreateDirectory), "显式目录缺失时预览重新创建");
            RestoreResult directoryResult = directory.Restores.Execute(directory.Library, directory.Profile, directory.Profiles, directoryPlan, CancellationToken.None);
            Check(directoryResult.Success && Read(directory.Root, @"Config\settings.cfg") == "原始设备配置" && Read(directory.Root, @"Config\recipe.cfg") == "原始产品配方", "显式目录缺失后恢复全部历史文件");
        }

        /// <summary>清理历史范围中新加的空目录，同时保留排除生产记录及其父目录；撤销重建原有目录。</summary>
        private void VerifyExtraDirectories()
        {
            Fixture fixture = CreateFixture("extra-directories");
            Directory.CreateDirectory(Path.Combine(fixture.Root, @"Config\Temporary\Nested"));
            Write(fixture.Root, @"Config\Temporary\extra.cfg", "新增配置");
            Write(fixture.Root, @"Config\NewProtected\production.csv", "新增生产记录");
            Write(fixture.Root, @"Config\NewProtected\extra.cfg", "应移出的配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success && HasAction(plan, @"Config\Temporary\Nested", RestoreAction.RemoveDirectory) && HasAction(plan, @"Config\Temporary", RestoreAction.RemoveDirectory), "额外嵌套目录列入由深到浅清理计划");
            Check(!HasAction(plan, @"Config\NewProtected", RestoreAction.RemoveDirectory), "包含排除生产记录的父目录不进入清理计划");
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success, "额外目录及配置恢复成功：" + restored.Message);
            Check(!Directory.Exists(Path.Combine(fixture.Root, @"Config\Temporary")), "历史没有的嵌套空目录已移除");
            Check(Directory.Exists(Path.Combine(fixture.Root, @"Config\NewProtected")) && Read(fixture.Root, @"Config\NewProtected\production.csv") == "新增生产记录" && !File.Exists(Path.Combine(fixture.Root, @"Config\NewProtected\extra.cfg")), "排除生产记录和父目录保留，其余新增配置移出");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && Directory.Exists(Path.Combine(fixture.Root, @"Config\Temporary\Nested")) && Read(fixture.Root, @"Config\Temporary\extra.cfg") == "新增配置", "撤销时重建移出的嵌套目录和文件：" + undone.Message);
            Check(Read(fixture.Root, @"Config\NewProtected\production.csv") == "新增生产记录", "撤销仍不修改排除的生产记录");
        }

        /// <summary>篡改快照负载后禁止恢复，目标文件字节保持不变。</summary>
        private void VerifyCorruptSnapshot()
        {
            Fixture fixture = CreateFixture("corrupt");
            Write(fixture.Root, @"Config\settings.cfg", "不能被损坏历史覆盖");
            string payload = Path.Combine(fixture.SnapshotDirectory, "payload", @"Config\settings.cfg");
            File.WriteAllText(payload, "篡改后的负载", new UTF8Encoding(false));
            byte[] before = File.ReadAllBytes(Path.Combine(fixture.Root, @"Config\settings.cfg"));
            RestorePlan plan = Prepare(fixture);
            Check(!plan.Success, "历史负载损坏时拒绝生成可执行恢复计划");
            Check(before.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Root, @"Config\settings.cfg"))), "历史损坏时目标内容不变");
        }

        /// <summary>当前档案新增排除项时阻止历史范围覆盖该文件。</summary>
        private void VerifyCurrentExclusionConflict()
        {
            Fixture fixture = CreateFixture("new-exclusion");
            Write(fixture.Root, @"Config\settings.cfg", "当前需要保护的配置");
            fixture.Profile.Scope.ExcludedPaths.Add(@"Config\settings.cfg");
            RestorePlan plan = Prepare(fixture);
            Check(!plan.Success, "当前新增排除项与历史范围冲突时禁止恢复");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "当前需要保护的配置", "冲突计划没有修改新增排除项");
        }

        /// <summary>检查范围内新增 exe、其他档案及根目录更换不会造成误恢复。</summary>
        private void VerifyExecutableAndIdentityBlocking()
        {
            Fixture executable = CreateFixture("new-executable");
            Write(executable.Root, @"Config\unexpected.exe", "不可处理的程序文件夹具");
            RestorePlan executablePlan = Prepare(executable);
            Check(!executablePlan.Success && Read(executable.Root, @"Config\unexpected.exe") == "不可处理的程序文件夹具", "范围内新增 exe 阻断恢复并保留其字节");

            Fixture identity = CreateFixture("different-identity");
            SoftwareProfile other = new SoftwareProfile { Name = "其他档案", RootDirectory = identity.Root, Scope = identity.Profile.Scope };
            RestorePlan wrongProfile = identity.Planner.Prepare(identity.Library, other, new[] { other }, identity.SnapshotId, CancellationToken.None);
            Check(!wrongProfile.Success, "其他档案不能使用该历史快照");
            string reboundRoot = Path.Combine(_directory, "different-identity", "rebound");
            Directory.CreateDirectory(reboundRoot);
            identity.Profile.RootDirectory = reboundRoot;
            RestorePlan wrongRoot = Prepare(identity);
            Check(!wrongRoot.Success && !Directory.EnumerateFileSystemEntries(reboundRoot).Any(), "根目录重新绑定时不静默写入新的目标");
        }

        /// <summary>关联的测试程序正在运行时禁止恢复，不结束该程序。</summary>
        private void VerifyRunningAssociatedProgram()
        {
            Fixture fixture = CreateFixture("associated-process");
            string programDirectory = Path.Combine(fixture.Root, "test-app");
            Directory.CreateDirectory(programDirectory);
            foreach (string source in Directory.GetFiles(AppContext.BaseDirectory))
            {
                string extension = Path.GetExtension(source);
                if (extension == ".exe" || extension == ".dll" || extension == ".json")
                {
                    File.Copy(source, Path.Combine(programDirectory, Path.GetFileName(source)), false);
                }
            }
            fixture.Profile.ExecutablePath = Path.Combine(programDirectory, "BackupSoftwareManagment.Tests.exe");
            Write(fixture.Root, @"Config\settings.cfg", "运行中的程序配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "关联程序检查场景生成恢复计划：" + plan.Message);
            ProcessStartInfo start = new ProcessStartInfo(fixture.Profile.ExecutablePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = programDirectory
            };
            start.ArgumentList.Add("--hold-process");
            using Process worker = Process.Start(start)!;
            try
            {
                Task<string?> ready = worker.StandardOutput.ReadLineAsync();
                Check(ready.Wait(10000) && ready.Result == "TEST-WORKER-READY", "专用关联测试程序已启动");
                RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
                Check(!result.Success && !worker.HasExited, "关联程序运行中阻止恢复且不关闭程序");
                Check(Read(fixture.Root, @"Config\settings.cfg") == "运行中的程序配置", "关联程序运行时目标内容不变");
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.StandardInput.WriteLine("exit");
                    worker.StandardInput.Flush();
                    if (!worker.WaitForExit(5000))
                    {
                        worker.Kill(true);
                        worker.WaitForExit(5000);
                    }
                }
            }
        }

        /// <summary>相同档案 ID 的目录、关联程序或范围在当前目录列表中改变时拒绝旧参数。</summary>
        private void VerifyCatalogProfileChanges()
        {
            Fixture fixture = CreateFixture("changed-profile");
            string otherRoot = Path.Combine(_directory, "changed-profile", "another-root");
            Directory.CreateDirectory(otherRoot);
            SoftwareProfile changedRoot = new SoftwareProfile { Id = fixture.Profile.Id, Name = fixture.Profile.Name, RootDirectory = otherRoot, Scope = fixture.Profile.Scope };
            RestorePlan rootPlan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, new[] { changedRoot }, fixture.SnapshotId, CancellationToken.None);
            Check(!rootPlan.Success, "目录列表中同 ID 的根目录变化时阻止旧档案恢复");

            Write(fixture.Root, "associated.exe", "关联程序测试夹具");
            SoftwareProfile changedExe = new SoftwareProfile { Id = fixture.Profile.Id, Name = fixture.Profile.Name, RootDirectory = fixture.Root, ExecutablePath = Path.Combine(fixture.Root, "associated.exe"), Scope = fixture.Profile.Scope };
            RestorePlan exePlan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, new[] { changedExe }, fixture.SnapshotId, CancellationToken.None);
            Check(!exePlan.Success, "目录列表中同 ID 的关联程序变化时阻止旧档案恢复");

            BackupScope changedScope = new BackupScope();
            changedScope.IncludedDirectories.Add("Config");
            changedScope.ExcludedPaths.Add(@"Config\Records");
            changedScope.ExcludedPaths.Add(@"Config\settings.cfg");
            SoftwareProfile changedRules = new SoftwareProfile { Id = fixture.Profile.Id, Name = fixture.Profile.Name, RootDirectory = fixture.Root, Scope = changedScope };
            RestorePlan scopePlan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, new[] { changedRules }, fixture.SnapshotId, CancellationToken.None);
            Check(!scopePlan.Success, "目录列表中同 ID 的范围变化时阻止旧档案恢复");
        }

        /// <summary>目标在预览之后变化时拒绝执行旧计划，不覆盖新内容。</summary>
        private void VerifyStalePlan()
        {
            Fixture fixture = CreateFixture("stale-preview");
            Write(fixture.Root, @"Config\settings.cfg", "预览时配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "目标变化前生成恢复预览：" + plan.Message);
            Write(fixture.Root, @"Config\settings.cfg", "预览后由外部修改");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(!result.Success, "目标预览后变化拒绝执行");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "预览后由外部修改", "旧预览不会覆盖外部新内容");
        }

        /// <summary>恢复临时文件发生同名碰撞时不得覆盖或删除外部文件。</summary>
        private void VerifyTemporaryNameCollision()
        {
            Fixture fixture = CreateFixture("temporary-name-collision");
            Write(fixture.Root, @"Config\settings.cfg", "原始目标配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "临时文件碰撞场景生成恢复预览：" + plan.Message);
            TemporaryCollisionProgress progress = new TemporaryCollisionProgress(fixture.Root, fixture.Library);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success, "临时文件同名冲突会阻止恢复");
            Check(progress.Path.Length > 0 && File.Exists(progress.Path) && File.ReadAllText(progress.Path, Encoding.UTF8) == "其他程序创建的文件", "失败与还原不删除其他程序的同名文件");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "原始目标配置", "临时文件冲突时保留原目标");
        }

        /// <summary>首项已恢复后在下个原生创建点制造名称碰撞，确认 Win32 失败进入还原流程。</summary>
        private void VerifyNativeFailureAfterMutation()
        {
            Fixture fixture = CreateFixture("native-failure-after-mutation");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复前配方");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "原生失败场景生成恢复预览：" + plan.Message);
            TemporaryCollisionProgress progress = new TemporaryCollisionProgress(fixture.Root, fixture.Library, 2);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success && (result.RolledBack || result.Pending), "部分目标已修改后原生名称冲突返回已还原或待处理：" + result.Message);
            Check(File.Exists(progress.Path) && File.ReadAllText(progress.Path, Encoding.UTF8) == "其他程序创建的文件", "原生失败不删除外部同名文件");
            File.Delete(progress.Path);
            if (result.Pending)
            {
                RestoreResult retried = fixture.Restores.RollbackPending(fixture.Profiles);
                Check(retried.RolledBack && !retried.Pending, "解除原生名称冲突后可完成还原：" + retried.Message);
            }
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "恢复前配方" && Read(fixture.Root, @"Config\settings.cfg") == "恢复前配置", "原生异常处理后两份目标恢复原字节");
        }

        /// <summary>恢复前镜像损坏时禁止进入目标修改阶段。</summary>
        private void VerifyBeforeImageFailure()
        {
            Fixture fixture = CreateFixture("before-image-failure");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复前配方");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "恢复前快照故障场景生成预览：" + plan.Message);
            DamageBeforeProgress progress = new DamageBeforeProgress(fixture.Library);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success, "恢复前快照校验失败时禁止恢复：" + result.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "恢复前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "恢复前配方", "恢复前快照损坏时目标字节保持不变");
        }

        /// <summary>预检之后篡改载荷而保留其长度和修改时间，验证复制时的哈希仍能阻止覆盖。</summary>
        private void VerifyPayloadChangeBeforeCopy()
        {
            Fixture fixture = CreateFixture("payload-changed-before-copy");
            const string relative = @"Config\settings.cfg";
            Write(fixture.Root, relative, "恢复前配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success && HasAction(plan, relative, RestoreAction.Replace), "载荷复制前变化场景生成覆盖计划：" + plan.Message);
            string payload = Path.Combine(fixture.SnapshotDirectory, "payload", relative);
            byte[] original = File.ReadAllBytes(payload);
            DateTime timestamp = File.GetLastWriteTimeUtc(payload);
            DamagePayloadBeforeCopyProgress progress = new DamagePayloadBeforeCopyProgress(payload, relative);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success, "历史文件等长变化仍阻止覆盖：" + result.Message);
            Check(Read(fixture.Root, relative) == "恢复前配置", "载荷复制校验失败时原配置保持不变");
            File.WriteAllBytes(payload, original);
            File.SetLastWriteTimeUtc(payload, timestamp);
            if (result.Pending)
            {
                RestoreResult retried = fixture.Restores.RollbackPending(fixture.Profiles);
                Check(retried.RolledBack && !retried.Pending, "载荷复原后可完成原事务还原：" + retried.Message);
            }
        }

        /// <summary>完整恢复前快照保全内容相同的文件以及需要覆盖的文件。</summary>
        private void VerifyUnchangedFilesInBeforeSnapshot()
        {
            Fixture fixture = CreateFixture("keep-before-image");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前修改配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success && HasAction(plan, @"Config\recipe.cfg", RestoreAction.Keep), "恢复预览包含内容相同的配方");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && result.OperationDirectory != null, "包含保留项的恢复成功：" + result.Message);
            string[] images = Directory.GetFiles(Path.Combine(result.OperationDirectory!, "before"));
            Check(images.Any(path => File.ReadAllText(path, Encoding.UTF8) == "原始产品配方"), "恢复前快照保全未改变的 Keep 配方");
            Check(images.Any(path => File.ReadAllText(path, Encoding.UTF8) == "恢复前修改配置"), "恢复前快照保全将被覆盖的配置");
        }

        /// <summary>在首个文件恢复后请求取消，验证已修改项按恢复前快照还原。</summary>
        private void VerifyCancellationRollback()
        {
            Fixture fixture = CreateFixture("cancel-rollback");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复前配方");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "取消场景生成恢复计划：" + plan.Message);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using RestoreProgress progress = new RestoreProgress(fixture.Root, cancellation, false);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && !result.Success && result.RolledBack && !result.Pending, "恢复写入后取消并完成自动还原：" + result.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "恢复前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "恢复前配方", "取消后所有配置回到恢复前内容");
        }

        /// <summary>已补回及移出的文件在后续取消时都恢复为操作前存在状态。</summary>
        private void VerifyAddedAndRemovedRollback()
        {
            Fixture fixture = CreateFixture("mixed-rollback");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前修改配置");
            File.Delete(Path.Combine(fixture.Root, @"Config\recipe.cfg"));
            Write(fixture.Root, @"Config\extra.cfg", "恢复前多出的配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success && HasAction(plan, @"Config\recipe.cfg", RestoreAction.Add) && HasAction(plan, @"Config\extra.cfg", RestoreAction.Remove), "混合回滚夹具包含补回和移出动作");
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using RestoreProgress progress = new RestoreProgress(fixture.Root, cancellation, false, 2);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && !result.Success && result.RolledBack && !result.Pending, "多个文件操作后取消可完成还原：" + result.Message);
            Check(!File.Exists(Path.Combine(fixture.Root, @"Config\recipe.cfg")), "回滚移除原本不存在、恢复时补回的配方");
            Check(Read(fixture.Root, @"Config\extra.cfg") == "恢复前多出的配置", "回滚恢复曾从原目录移出的配置");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "恢复前修改配置", "回滚保留操作前配置内容");
        }

        /// <summary>还原文件被独占时保留待处理记录，解除占用后可重试还原。</summary>
        private void VerifyBlockedRollbackRetry()
        {
            Fixture fixture = CreateFixture("rollback-locked");
            Write(fixture.Root, @"Config\settings.cfg", "锁定场景原配置");
            Write(fixture.Root, @"Config\recipe.cfg", "锁定场景原配方");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "锁定场景生成恢复计划：" + plan.Message);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using RestoreProgress progress = new RestoreProgress(fixture.Root, cancellation, true);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && !result.Success && result.Pending, "还原遇到独占文件时进入待处理：" + result.Message);
            Check(fixture.Restores.GetPending().HasPending, "待处理状态可由独立查询读取");
            progress.ReleaseLock();
            ScopeScanResult blockedScan = fixture.Scanner.Scan(fixture.Profile, fixture.Profiles, CancellationToken.None);
            BackupResult blockedBackup = fixture.Snapshots.Create(fixture.Library, blockedScan, fixture.Profiles, "", "test", CancellationToken.None);
            Check(!blockedBackup.Success, "有待处理恢复时阻止新备份");
            RestoreResult retried = fixture.Restores.RollbackPending(fixture.Profiles);
            Check(retried.RolledBack && !retried.Pending, "释放文件占用后可重试并完成还原：" + retried.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "锁定场景原配置" && Read(fixture.Root, @"Config\recipe.cfg") == "锁定场景原配方", "重试后目标回到恢复前内容");
            Check(!fixture.Restores.GetPending().HasPending, "完成还原后解除待处理状态");
        }

        /// <summary>完成恢复后撤销，确认覆盖、补回、移出三种动作均恢复至原先状态。</summary>
        private void VerifyUndo()
        {
            Fixture fixture = CreateFixture("undo");
            Write(fixture.Root, @"Config\settings.cfg", "撤销时应找回的配置");
            File.Delete(Path.Combine(fixture.Root, @"Config\recipe.cfg"));
            Write(fixture.Root, @"Config\extra.cfg", "撤销时应找回的新增文件");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "撤销场景生成恢复预览：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success, "撤销场景先完成真实恢复：" + restored.Message);
            SnapshotHistoryEntry history = fixture.Snapshots.LoadHistory(fixture.Library, fixture.Profile.Id).Entries[0];
            BackupResult blockedDelete = fixture.Snapshots.Delete(fixture.Library, fixture.Profile.Id, fixture.SnapshotId, false, history.Revision, fixture.Profiles);
            Check(!blockedDelete.Success && Directory.Exists(fixture.SnapshotDirectory), "可撤销恢复依赖的快照不能删除");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && !undone.Pending, "已完成恢复可撤销：" + undone.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "撤销时应找回的配置", "撤销找回覆盖前配置");
            Check(!File.Exists(Path.Combine(fixture.Root, @"Config\recipe.cfg")), "撤销移除恢复时补回的文件");
            Check(Read(fixture.Root, @"Config\extra.cfg") == "撤销时应找回的新增文件", "撤销找回恢复时移出的文件");
            Check(fixture.Snapshots.Delete(fixture.Library, fixture.Profile.Id, fixture.SnapshotId, false, history.Revision, fixture.Profiles).Success, "恢复撤销完成后不再引用时允许删除快照");
        }

        /// <summary>恢复后目标又被外部修改时阻止撤销，不覆盖新变化。</summary>
        private void VerifyUndoConflict()
        {
            Fixture fixture = CreateFixture("undo-conflict");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            RestorePlan plan = Prepare(fixture);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success, "撤销冲突场景先完成真实恢复：" + restored.Message);
            Write(fixture.Root, @"Config\settings.cfg", "恢复后人工修改的数据");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(!undone.Success, "外部修改导致撤销冲突时拒绝执行");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "恢复后人工修改的数据", "撤销冲突时不覆盖外部新数据");
        }

        /// <summary>终止专用子进程模拟中断，再用新的服务实例读取事务并恢复原始文件。</summary>
        /// <param name="checkpoint">可选意图落盘、临时文件创建、目标写入或完成标记等中断节点。</param>
        private void VerifyProcessInterruption(string checkpoint)
        {
            Fixture fixture = CreateFixture("process-interruption-" + checkpoint);
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "中断前配方");
            StopRestoreWorkerAtCheckpoint(fixture, checkpoint);
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending().HasPending, checkpoint + "：新服务实例识别中断事务");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending, checkpoint + "：中断后恢复前状态还原成功：" + rollback.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "中断前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "中断前配方", checkpoint + "：实际目标文件均回到中断前内容");
        }

        /// <summary>恢复临时文件被外部替换时，重启还原不得删除具有不同身份的文件。</summary>
        private void VerifyReplacedTemporaryIdentity()
        {
            Fixture fixture = CreateFixture("replaced-temporary");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "temporary");
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            JsonObject journal = JsonNode.Parse(File.ReadAllText(Path.Combine(operation, "transaction.json"), Encoding.UTF8))!.AsObject();
            JsonObject entry = journal["Entries"]!.AsArray().Select(item => item!.AsObject()).First(item => (bool?)item["TemporaryCreated"] == true);
            string relative = (string)entry["RelativePath"]!;
            string temporary = Path.Combine(fixture.Root, Path.GetDirectoryName(relative) ?? string.Empty, (string)entry["TemporaryName"]!);
            Check(File.Exists(temporary), "子进程中断后遗留已登记的临时文件");
            string external = Path.Combine(fixture.Root, "external-created.tmp");
            File.WriteAllText(external, "外部进程创建的文件", new UTF8Encoding(false));
            File.Delete(temporary);
            File.Move(external, temporary);
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult result = restarted.RollbackPending(fixture.Profiles);
            Check(!result.RolledBack && result.Pending, "临时路径被外部不同文件替换时阻断还原");
            Check(File.Exists(temporary) && File.ReadAllText(temporary, Encoding.UTF8) == "外部进程创建的文件", "还原不删除身份不符的外部文件");
        }

        /// <summary>事务仅存在暂存目录时进程中断，不把未发布暂存作为待处理事务。</summary>
        private void VerifyUnpublishedStagingInterruption()
        {
            Fixture fixture = CreateFixture("interrupted-staging");
            Write(fixture.Root, @"Config\settings.cfg", "暂存中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "staging");
            RestoreService restarted = CreateRestartedService(fixture);
            Check(!restarted.GetPending(fixture.Library, fixture.Profiles).HasPending, "未发布事务暂存不中断正常任务");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "暂存中断前配置", "事务暂存阶段中断没有修改目标");
            ScopeScanResult scan = fixture.Scanner.Scan(fixture.Profile, fixture.Profiles, CancellationToken.None);
            BackupResult backup = fixture.Snapshots.Create(fixture.Library, scan, fixture.Profiles, "", "test", CancellationToken.None);
            Check(backup.Success, "未发布暂存不阻止后续备份：" + backup.Message);
        }

        /// <summary>事务已落盘但指针尚未创建时，重启可从备份库识别并安全结束。</summary>
        private void VerifyPreparingWithoutPointer()
        {
            Fixture fixture = CreateFixture("interrupted-preparing");
            Write(fixture.Root, @"Config\settings.cfg", "尚未修改的配置");
            StopRestoreWorkerAtCheckpoint(fixture, "preparing");
            Check(!File.Exists(Path.Combine(fixture.DataDirectory, "restore-pending.json")), "准备阶段中断确实发生在指针创建之前");
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending(fixture.Library).HasPending, "从库发现无指针的 Preparing 事务");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles, libraryDirectory: fixture.Library);
            Check(rollback.RolledBack && !rollback.Pending, "无指针的 Preparing 事务可安全结束：" + rollback.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "尚未修改的配置", "准备阶段中断及处理均不修改目标");
        }

        /// <summary>移除新增目录后中断时，重启还原能重建原有空目录。</summary>
        private void VerifyRemovedDirectoryInterruption()
        {
            Fixture fixture = CreateFixture("interrupted-removed-directory");
            Directory.CreateDirectory(Path.Combine(fixture.Root, @"Config\Temporary\Nested"));
            StopRestoreWorkerAtCheckpoint(fixture, "removed-directory");
            Check(!Directory.Exists(Path.Combine(fixture.Root, @"Config\Temporary\Nested")), "中断实际发生在嵌套目录移除之后");
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending, "移除目录后中断可还原：" + rollback.Message);
            Check(Directory.Exists(Path.Combine(fixture.Root, @"Config\Temporary\Nested")), "中断还原重建操作前存在的空目录");
        }

        /// <summary>中断后的目标又被外部改写时保留当前数据并保持待处理。</summary>
        private void VerifyInterruptedExternalChange()
        {
            Fixture fixture = CreateFixture("interrupted-external-change");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "中断前配方");
            StopRestoreWorkerAtCheckpoint(fixture, "written");
            Write(fixture.Root, @"Config\recipe.cfg", "中断后其他程序的新数据");
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(!rollback.RolledBack && rollback.Pending && restarted.GetPending().HasPending, "中断后发生外部修改时停止自动还原");
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "中断后其他程序的新数据", "中断冲突不覆盖其他程序的新数据");
        }

        /// <summary>待处理指针损坏时保留损坏字节并阻止新的文件修改。</summary>
        private void VerifyDamagedPendingRecord()
        {
            Fixture fixture = CreateFixture("damaged-pending");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "intent");
            string pointer = Path.Combine(fixture.DataDirectory, "restore-pending.json");
            byte[] damaged = Encoding.UTF8.GetBytes("{invalid restore pointer");
            File.WriteAllBytes(pointer, damaged);
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending().HasPending, "损坏的待处理指针仍被视为阻断");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(!rollback.RolledBack && rollback.Pending, "指针损坏时不猜测事务或报告已还原");
            ScopeScanResult scan = fixture.Scanner.Scan(fixture.Profile, fixture.Profiles, CancellationToken.None);
            BackupResult backup = fixture.Snapshots.Create(fixture.Library, scan, fixture.Profiles, "", "test", CancellationToken.None);
            Check(!backup.Success && damaged.SequenceEqual(File.ReadAllBytes(pointer)), "指针损坏时阻止备份并保全原始证据");
        }

        /// <summary>待处理指针被改成其他备份库时拒绝向错误位置操作。</summary>
        private void VerifyTamperedPendingPath()
        {
            Fixture fixture = CreateFixture("tampered-pointer");
            Write(fixture.Root, @"Config\settings.cfg", "指针篡改前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "intent");
            string otherLibrary = Path.Combine(_directory, "tampered-pointer", "other-library");
            Directory.CreateDirectory(otherLibrary);
            Write(otherLibrary, "sentinel.cfg", "其他库文件");
            string pointerPath = Path.Combine(fixture.DataDirectory, "restore-pending.json");
            JsonObject pointer = JsonNode.Parse(File.ReadAllText(pointerPath, Encoding.UTF8))!.AsObject();
            pointer["LibraryDirectory"] = otherLibrary;
            File.WriteAllText(pointerPath, pointer.ToJsonString(), new UTF8Encoding(false));
            byte[] tampered = File.ReadAllBytes(pointerPath);
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult result = restarted.RollbackPending(fixture.Profiles);
            Check(!result.RolledBack && result.Pending, "指针指向错误库时保持待处理");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "指针篡改前配置" && Read(otherLibrary, "sentinel.cfg") == "其他库文件", "指针路径篡改不修改原目标或其他库文件");
            Check(tampered.SequenceEqual(File.ReadAllBytes(pointerPath)), "指针路径篡改时保留原始证据");
        }

        /// <summary>事务目标路径被篡改时不向篡改目标或原软件目录写入。</summary>
        private void VerifyTamperedTransactionPath()
        {
            Fixture fixture = CreateFixture("tampered-transaction");
            Write(fixture.Root, @"Config\settings.cfg", "事务原目标配置");
            StopRestoreWorkerAtCheckpoint(fixture, "intent");
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            string journalPath = Path.Combine(operation, "transaction.json");
            JsonObject journal = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            string otherRoot = Path.Combine(_directory, "tampered-transaction", "other");
            Directory.CreateDirectory(otherRoot);
            Write(otherRoot, @"Config\settings.cfg", "不属于该事务的目标");
            journal["RootDirectory"] = otherRoot;
            File.WriteAllText(journalPath, journal.ToJsonString(), new UTF8Encoding(false));
            byte[] tampered = File.ReadAllBytes(journalPath);
            RestoreService restarted = CreateRestartedService(fixture);
            PendingRestoreResult description = restarted.GetPending(fixture.Library, fixture.Profiles);
            Check(description.HasPending && !description.CanRollback, "事务身份被篡改时禁用确认还原");
            RestoreResult result = restarted.RollbackPending(fixture.Profiles);
            Check(!result.RolledBack && result.Pending, "事务目标被篡改时保持待处理并阻止自动还原");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "事务原目标配置" && Read(otherRoot, @"Config\settings.cfg") == "不属于该事务的目标", "事务路径篡改不修改两个目录的数据");
            Check(tampered.SequenceEqual(File.ReadAllBytes(journalPath)), "事务路径篡改时保留原始证据");
        }

        /// <summary>指针丢失时仍能通过备份库内的事务记录阻断并还原。</summary>
        private void VerifyMissingPendingPointer()
        {
            Fixture fixture = CreateFixture("missing-pending-pointer");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "written");
            File.Delete(Path.Combine(fixture.DataDirectory, "restore-pending.json"));
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending(fixture.Library).HasPending, "待处理指针缺失时可从原备份库发现未完成事务");
            ScopeScanResult scan = fixture.Scanner.Scan(fixture.Profile, fixture.Profiles, CancellationToken.None);
            BackupResult backup = fixture.Snapshots.Create(fixture.Library, scan, fixture.Profiles, "", "test", CancellationToken.None);
            Check(!backup.Success, "指针缺失但库中存在未完成事务时仍阻止备份");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles, libraryDirectory: fixture.Library);
            Check(rollback.RolledBack && !rollback.Pending, "指针缺失时依据库内事务还原：" + rollback.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "中断前配置", "指针缺失时仍找回恢复前内容");
        }

        /// <summary>多档案场景准确显示事务所属目标；档案不匹配时禁止自动还原。</summary>
        private void VerifyPendingProfileIdentity()
        {
            Fixture fixture = CreateFixture("pending-profile-identity");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "intent");
            string otherRoot = Path.Combine(_directory, "pending-profile-identity", "other-software");
            Directory.CreateDirectory(otherRoot);
            SoftwareProfile other = new SoftwareProfile { Name = "其他软件", RootDirectory = otherRoot };
            RestoreService restarted = CreateRestartedService(fixture);
            PendingRestoreResult correct = restarted.GetPending(fixture.Library, new[] { other, fixture.Profile });
            Check(correct.HasPending && correct.CanRollback && correct.ProfileName == fixture.Profile.Name && string.Equals(correct.TargetDirectory, fixture.Root, StringComparison.OrdinalIgnoreCase) && string.Equals(correct.LibraryDirectory, fixture.Library, StringComparison.OrdinalIgnoreCase), "当前档案为其他软件时仍展示事务原软件、目录与备份库");
            PendingRestoreResult wrong = restarted.GetPending(fixture.Library, new[] { other });
            Check(wrong.HasPending && !wrong.CanRollback, "档案集合缺少原档案时不允许确认还原");
            RestoreResult denied = restarted.RollbackPending(new[] { other }, libraryDirectory: fixture.Library);
            Check(denied.Pending && !denied.RolledBack && Read(fixture.Root, @"Config\settings.cfg") == "中断前配置", "错档案不会修改原目标");
        }

        /// <summary>最后一项目标写入后档案或历史清单变化，不得宣称恢复成功。</summary>
        /// <param name="changeProfile">true 修改档案；false 修改历史清单中的版本文本。</param>
        private void VerifyLateSnapshotOrProfileChange(bool changeProfile)
        {
            Fixture fixture = CreateFixture(changeProfile ? "late-profile-change" : "late-manifest-change");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复前配方");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            RestorePlan plan = Prepare(fixture);
            string manifestPath = Path.Combine(fixture.SnapshotDirectory, "manifest.json");
            byte[] manifest = File.ReadAllBytes(manifestPath);
            string originalName = fixture.Profile.Name;
            LateChangeProgress progress = new LateChangeProgress(fixture, changeProfile);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success, "恢复末尾历史或档案变化不能报告成功：" + result.Message);
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "恢复前配方" && Read(fixture.Root, @"Config\settings.cfg") == "恢复前配置", "末尾身份变化后已尝试还原原目标");
            File.WriteAllBytes(manifestPath, manifest);
            fixture.Profile.Name = originalName;
            if (result.Pending)
            {
                RestoreResult retried = fixture.Restores.RollbackPending(fixture.Profiles);
                Check(retried.RolledBack && !retried.Pending, "恢复原身份后可完成未决还原：" + retried.Message);
            }
        }

        /// <summary>启动本套测试子进程，到指定事务节点后仅终止该子进程。</summary>
        /// <param name="fixture">专用临时目录及快照。</param>
        /// <param name="checkpoint">本套测试约定的事务进度节点。</param>
        /// <param name="partial">只恢复测试配置文件时为 true。</param>
        /// <param name="selectionMode">可选的目录选择策略；null 时按 partial 指定。</param>
        private static void StopRestoreWorkerAtCheckpoint(Fixture fixture, string checkpoint, bool partial = false, string? selectionMode = null)
        {
            ProcessStartInfo start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "BackupSoftwareManagment.Tests.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("--restore-crash-worker");
            start.ArgumentList.Add(fixture.Root);
            start.ArgumentList.Add(fixture.Library);
            start.ArgumentList.Add(fixture.DataDirectory);
            start.ArgumentList.Add(fixture.Profile.Id.ToString("N"));
            start.ArgumentList.Add(fixture.SnapshotId.ToString("N"));
            start.ArgumentList.Add(checkpoint);
            if (selectionMode != null)
            {
                start.ArgumentList.Add(selectionMode);
            }
            else if (partial)
            {
                start.ArgumentList.Add("partial");
            }
            using Process child = Process.Start(start)!;
            try
            {
                Task<string?> ready = child.StandardOutput.ReadLineAsync();
                if (!ready.Wait(15000) || ready.Result != "RESTORE-CHECKPOINT")
                {
                    throw new InvalidOperationException("恢复中断夹具未到达指定节点：" + checkpoint);
                }

                child.Kill(true);
                if (!child.WaitForExit(10000))
                {
                    throw new InvalidOperationException("测试子进程无法结束：" + checkpoint);
                }
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(true);
                    child.WaitForExit(10000);
                }
            }

        }

        /// <summary>以相同的隔离工具数据目录重建服务，模拟工具重启。</summary>
        /// <param name="fixture">已存在的专用测试目录。</param>
        /// <returns>不依赖之前实例内存状态的恢复服务。</returns>
        private static RestoreService CreateRestartedService(Fixture fixture)
        {
            RestoreGate gate = new RestoreGate(fixture.DataDirectory);
            ProfileValidator validator = new ProfileValidator(fixture.DataDirectory);
            ScopeScanner scanner = new ScopeScanner(validator);
            BackupLibraryValidator libraryValidator = new BackupLibraryValidator(validator, fixture.DataDirectory);
            SnapshotService snapshots = new SnapshotService(scanner, libraryValidator, gate);
            RestorePlanner planner = new RestorePlanner(scanner, snapshots, libraryValidator);
            return new RestoreService(planner, snapshots, libraryValidator, gate);
        }

        /// <summary>只由本套回归启动，在指定恢复进度节点停住等待父进程终止。</summary>
        /// <param name="args">测试根目录、库、工具数据、档案与快照 ID、指定节点及可选部分恢复标志。</param>
        /// <returns>若父进程没有终止，返回服务结果；参数无效返回 2。</returns>
        internal static int RunCrashWorker(string[] args)
        {
            string root = Path.GetFullPath(args[1]);
            string library = Path.GetFullPath(args[2]);
            string data = Path.GetFullPath(args[3]);
            string testBase = Path.GetFullPath(@"F:\Codex-临时工作").TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!root.StartsWith(testBase, StringComparison.OrdinalIgnoreCase) || !library.StartsWith(testBase, StringComparison.OrdinalIgnoreCase) || !data.StartsWith(testBase, StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(args[4], "N", out Guid profileId) || !Guid.TryParseExact(args[5], "N", out Guid snapshotId) || (args[6] != "staging" && args[6] != "preparing" && args[6] != "intent" && args[6] != "temporary" && args[6] != "written" && args[6] != "written-deep-file" && args[6] != "retained-deep" && args[6] != "completed" && args[6] != "removed-directory"))
            {
                return 2;
            }
            if (args.Length == 8 && args[7] != "partial" && args[7] != "preserve-directory" && args[7] != "preserve-deep" && args[7] != "rollback-deep" && args[7] != "legacy-keep-directory")
            {
                return 2;
            }

            SoftwareProfile profile = new SoftwareProfile { Id = profileId, Name = Path.GetFileName(Path.GetDirectoryName(root))!, RootDirectory = root };
            profile.Scope.IncludedDirectories.Add("Config");
            profile.Scope.ExcludedPaths.Add(@"Config\Records");
            profile.Scope.ExcludedPatterns.Add("*.csv");
            SoftwareProfile[] profiles = new[] { profile };
            ProfileValidator validator = new ProfileValidator(data);
            ScopeScanner scanner = new ScopeScanner(validator);
            BackupLibraryValidator libraryValidator = new BackupLibraryValidator(validator, data);
            RestoreGate gate = new RestoreGate(data);
            SnapshotService snapshots = new SnapshotService(scanner, libraryValidator, gate);
            RestorePlanner planner = new RestorePlanner(scanner, snapshots, libraryValidator);
            RestoreService restores = new RestoreService(planner, snapshots, libraryValidator, gate);
            if (args.Length == 8 && args[7] == "rollback-deep")
            {
                RestoreResult rollback = restores.RollbackPending(profiles, new CrashProgress(args[6]), library);
                Console.Error.WriteLine(rollback.Message);
                return 1;
            }
            RestorePlan plan;
            if (args.Length == 7)
            {
                plan = planner.Prepare(library, profile, profiles, snapshotId, CancellationToken.None);
            }
            else if (args[7] == "partial")
            {
                plan = planner.Prepare(library, profile, profiles, snapshotId, new RestoreSelection { Files = new List<string> { @"Config\settings.cfg" } }, CancellationToken.None);
            }
            else
            {
                string directory = args[7] == "preserve-deep" ? @"Config\Deep\Level" : "Config";
                RestoreSelection selection = new RestoreSelection { Directories = new List<string> { directory }, RemoveExtras = false, IgnoreExtraItems = args[7] != "legacy-keep-directory" };
                plan = planner.Prepare(library, profile, profiles, snapshotId, selection, CancellationToken.None);
            }
            if (!plan.Success)
            {
                Console.Error.WriteLine(plan.Message);
                return 1;
            }

            RestoreResult result = restores.Execute(library, profile, profiles, plan, CancellationToken.None, new CrashProgress(args[6]));
            Console.Error.WriteLine(result.Message);
            return 1;
        }

        /// <summary>创建隔离的软件目录和真实备份，并在需要时使用单文件冻结范围。</summary>
        /// <param name="name">当前验证场景的独立目录名。</param>
        /// <param name="singleFile">只备份根目录中的显式文件时为 true。</param>
        /// <param name="nestedSingleFile">只备份子目录中的显式文件时为 true。</param>
        /// <param name="nestedContent">在备份前建立嵌套文件和空目录时为 true。</param>
        /// <returns>包含真实服务、档案和历史快照的独立夹具。</returns>
        private Fixture CreateFixture(string name, bool singleFile = false, bool nestedSingleFile = false, bool nestedContent = false)
        {
            string root = Path.Combine(_directory, name, "software");
            string library = Path.Combine(_directory, name, "library");
            string data = Path.Combine(_directory, name, "tool-data");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(library);
            Directory.CreateDirectory(data);
            Write(root, @"Config\settings.cfg", "原始设备配置");
            Write(root, @"Config\recipe.cfg", "原始产品配方");
            Write(root, @"Config\Records\production.csv", "原有生产记录");
            Write(root, "standalone.cfg", "原始单文件");
            if (nestedContent)
            {
                Write(root, @"Config\Nested\first.cfg", "原始子目录配置");
                Write(root, @"Config\Deep\Level\child.cfg", "原始多级配置");
                Directory.CreateDirectory(Path.Combine(root, @"Config\Empty"));
            }

            SoftwareProfile profile = new SoftwareProfile { Name = name, RootDirectory = root };
            if (singleFile)
            {
                profile.Scope.IncludedFiles.Add("standalone.cfg");
            }
            else if (nestedSingleFile)
            {
                profile.Scope.IncludedFiles.Add(@"Config\settings.cfg");
            }
            else
            {
                profile.Scope.IncludedDirectories.Add("Config");
                profile.Scope.ExcludedPaths.Add(@"Config\Records");
                profile.Scope.ExcludedPatterns.Add("*.csv");
            }

            SoftwareProfile[] profiles = new[] { profile };
            ProfileValidator profileValidator = new ProfileValidator(data);
            ScopeScanner scanner = new ScopeScanner(profileValidator);
            BackupLibraryValidator libraryValidator = new BackupLibraryValidator(profileValidator, data);
            RestoreGate gate = new RestoreGate(data);
            SnapshotService snapshots = new SnapshotService(scanner, libraryValidator, gate);
            RestorePlanner planner = new RestorePlanner(scanner, snapshots, libraryValidator);
            RestoreService restores = new RestoreService(planner, snapshots, libraryValidator, gate);
            ScopeScanResult scan = scanner.Scan(profile, profiles, CancellationToken.None);
            BackupResult backup = snapshots.Create(library, scan, profiles, "回归夹具", "test", CancellationToken.None);
            Check(backup.Success && backup.SnapshotDirectory != null, name + "：创建完整历史快照：" + backup.Message);
            SnapshotHistoryResult history = snapshots.LoadHistory(library, profile.Id);
            Check(history.Success && history.Entries.Count == 1 && history.Entries[0].Manifest != null, name + "：真实历史可读取");
            return new Fixture { Root = root, Library = library, DataDirectory = data, Profile = profile, Profiles = profiles, Scanner = scanner, Snapshots = snapshots, Planner = planner, Restores = restores, SnapshotDirectory = backup.SnapshotDirectory!, SnapshotId = history.Entries[0].SnapshotId };
        }

        /// <summary>使用当前档案和指定历史生成恢复预览。</summary>
        /// <param name="fixture">本场景的真实服务与历史。</param>
        /// <returns>可执行计划或带原因的失败计划。</returns>
        private static RestorePlan Prepare(Fixture fixture)
        {
            return fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, CancellationToken.None);
        }

        /// <summary>检查计划中某个相对路径是否具有预期动作。</summary>
        /// <param name="plan">恢复预览。</param>
        /// <param name="path">预期的相对路径。</param>
        /// <param name="action">预期的恢复动作。</param>
        /// <returns>存在匹配项时为 true。</returns>
        private static bool HasAction(RestorePlan plan, string path, RestoreAction action)
        {
            return plan.Entries.Any(entry => string.Equals(entry.RelativePath, path, StringComparison.OrdinalIgnoreCase) && entry.Action == action);
        }

        /// <summary>在夹具根目录内创建父目录并写入 UTF-8 文件。</summary>
        /// <param name="root">当前测试软件根目录。</param>
        /// <param name="relative">夹具内相对文件路径。</param>
        /// <param name="content">要写入的文本。</param>
        private static void Write(string root, string relative, string content)
        {
            string path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        /// <summary>从夹具根目录读取 UTF-8 文本。</summary>
        /// <param name="root">当前测试软件根目录。</param>
        /// <param name="relative">夹具内相对文件路径。</param>
        /// <returns>原样读取的文本。</returns>
        private static string Read(string root, string relative)
        {
            return File.ReadAllText(Path.Combine(root, relative), Encoding.UTF8);
        }

        /// <summary>检查一个独立业务断言并累加通过数量，失败时保留全部测试文件。</summary>
        /// <param name="condition">实际验证结果。</param>
        /// <param name="description">便于定位的中文说明。</param>
        private void Check(bool condition, string description)
        {
            if (!condition)
            {
                throw new InvalidOperationException("恢复回归失败：" + description);
            }

            _passed++;
            Console.WriteLine("PASS: " + description);
        }

        /// <summary>保存每个测试的隔离目录、服务和真实快照身份。</summary>
        private sealed class Fixture
        {
            internal string Root { get; init; } = string.Empty;
            internal string Library { get; init; } = string.Empty;
            internal string DataDirectory { get; init; } = string.Empty;
            internal SoftwareProfile Profile { get; init; } = null!;
            internal IReadOnlyList<SoftwareProfile> Profiles { get; init; } = Array.Empty<SoftwareProfile>();
            internal ScopeScanner Scanner { get; init; } = null!;
            internal SnapshotService Snapshots { get; init; } = null!;
            internal RestorePlanner Planner { get; init; } = null!;
            internal RestoreService Restores { get; init; } = null!;
            internal string SnapshotDirectory { get; init; } = string.Empty;
            internal Guid SnapshotId { get; init; }
        }

        /// <summary>测试子进程到达指定真实事务进度后同步停住，供父进程模拟断电中断。</summary>
        private sealed class CrashProgress : IProgress<BackupProgress>
        {
            private readonly string _prefix;

            /// <summary>指定要暂停的已落盘事务节点。</summary>
            /// <param name="checkpoint">本套测试约定的事务进度节点。</param>
            internal CrashProgress(string checkpoint)
            {
                if (checkpoint == "staging")
                {
                    _prefix = "已暂存恢复事务";
                }
                else if (checkpoint == "preparing")
                {
                    _prefix = "已创建恢复事务";
                }
                else if (checkpoint == "intent")
                {
                    _prefix = "准备恢复：";
                }
                else if (checkpoint == "written")
                {
                    _prefix = "已写入目标：";
                }
                else if (checkpoint == "temporary")
                {
                    _prefix = "已创建临时文件：";
                }
                else if (checkpoint == "written-deep-file")
                {
                    _prefix = @"已写入目标：Config\Deep\Level\child.cfg";
                }
                else if (checkpoint == "retained-deep")
                {
                    _prefix = @"保留包含新增内容的目录：Config\Deep\Level";
                }
                else if (checkpoint == "removed-directory")
                {
                    _prefix = @"已写入目标：Config\Temporary\Nested";
                }
                else
                {
                    _prefix = "已恢复：";
                }
            }

            /// <summary>匹配目标节点时向父进程报告并等待终止。</summary>
            /// <param name="value">恢复服务报告的进度。</param>
            public void Report(BackupProgress value)
            {
                if (!value.Message.StartsWith(_prefix, StringComparison.Ordinal))
                {
                    return;
                }

                Console.WriteLine("RESTORE-CHECKPOINT");
                Console.Out.Flush();
                Console.ReadLine();
            }
        }

        /// <summary>在首个历史文件恢复后更新新增生产数据并请求取消。</summary>
        private sealed class PreserveCancellationProgress : IProgress<BackupProgress>
        {
            private readonly string _root;
            private readonly CancellationTokenSource _cancellation;
            private readonly string _triggerPath;
            private readonly string _extraPath;

            /// <summary>绑定独立软件夹具及取消令牌。</summary>
            /// <param name="root">测试软件根目录。</param>
            /// <param name="cancellation">首个恢复动作完成后请求取消的令牌源。</param>
            /// <param name="triggerPath">指定在该相对文件恢复完成后取消；空字符串表示首个文件。</param>
            /// <param name="extraPath">需要同步更新的新增生产数据相对路径。</param>
            internal PreserveCancellationProgress(string root, CancellationTokenSource cancellation, string triggerPath = "", string extraPath = @"Config\production.dat")
            {
                _root = root;
                _cancellation = cancellation;
                _triggerPath = triggerPath;
                _extraPath = extraPath;
            }

            internal bool Triggered { get; private set; }

            /// <summary>在指定恢复完成时更改本测试的新增文件并请求取消。</summary>
            /// <param name="value">恢复过程同步报告的进度。</param>
            public void Report(BackupProgress value)
            {
                if (Triggered || !value.Message.StartsWith("已恢复：", StringComparison.Ordinal))
                {
                    return;
                }
                if (_triggerPath.Length > 0 && !string.Equals(value.Message, "已恢复：" + _triggerPath, StringComparison.Ordinal))
                {
                    return;
                }
                Write(_root, _extraPath, "取消时生产数据更新");
                Triggered = true;
                _cancellation.Cancel();
            }
        }

        /// <summary>损坏本测试已保存的一个恢复前镜像，验证尚未完成保全时不会写目标。</summary>
        private sealed class DamageBeforeProgress : IProgress<BackupProgress>
        {
            private readonly string _library;

            /// <summary>绑定独立测试库。</summary>
            /// <param name="library">当前场景的临时备份库。</param>
            internal DamageBeforeProgress(string library)
            {
                _library = library;
            }

            internal bool Triggered { get; private set; }

            /// <summary>在首个镜像保存完成后破坏该文件，不修改目标软件目录。</summary>
            /// <param name="value">恢复服务的同步进度。</param>
            public void Report(BackupProgress value)
            {
                if (Triggered || !value.Message.StartsWith("已保存恢复前文件：", StringComparison.Ordinal))
                {
                    return;
                }

                string operations = Path.Combine(_library, "restore-operations");
                string operation = Directory.EnumerateDirectories(operations).Single();
                string firstImage = Directory.EnumerateFiles(Path.Combine(operation, "before")).First();
                File.WriteAllText(firstImage, "损坏的恢复前镜像", new UTF8Encoding(false));
                Triggered = true;
            }
        }

        /// <summary>在目标替换意图落盘后制造与计划临时路径同名的外部文件。</summary>
        private sealed class TemporaryCollisionProgress : IProgress<BackupProgress>
        {
            private readonly string _root;
            private readonly string _library;
            private readonly int _triggerAfter;
            private int _count;

            /// <summary>绑定测试目标和事务目录。</summary>
            /// <param name="root">测试软件根目录。</param>
            /// <param name="library">测试备份库。</param>
            /// <param name="triggerAfter">第几个恢复文件意图产生后制造冲突。</param>
            internal TemporaryCollisionProgress(string root, string library, int triggerAfter = 1)
            {
                _root = root;
                _library = library;
                _triggerAfter = triggerAfter;
            }

            internal bool Triggered { get; private set; }
            internal string Path { get; private set; } = string.Empty;

            /// <summary>从已落盘意图读取临时文件名并创建同名外部文件。</summary>
            /// <param name="value">恢复服务的同步进度。</param>
            public void Report(BackupProgress value)
            {
                const string prefix = "准备恢复：";
                if (Triggered || !value.Message.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return;
                }

                _count++;
                if (_count < _triggerAfter)
                {
                    return;
                }
                string relative = value.Message.Substring(prefix.Length);
                string operation = Directory.EnumerateDirectories(System.IO.Path.Combine(_library, "restore-operations")).Single();
                JsonObject journal = JsonNode.Parse(File.ReadAllText(System.IO.Path.Combine(operation, "transaction.json"), Encoding.UTF8))!.AsObject();
                JsonObject entry = journal["Entries"]!.AsArray().Select(item => item!.AsObject()).First(item => string.Equals((string?)item["RelativePath"], relative, StringComparison.OrdinalIgnoreCase));
                string name = (string)entry["TemporaryName"]!;
                string parent = System.IO.Path.GetDirectoryName(relative) ?? string.Empty;
                Path = System.IO.Path.Combine(_root, parent, name);
                File.WriteAllText(Path, "其他程序创建的文件", new UTF8Encoding(false));
                Triggered = true;
            }
        }

        /// <summary>在文件级预检后、复制前注入等长字节变化。</summary>
        private sealed class DamagePayloadBeforeCopyProgress : IProgress<BackupProgress>
        {
            private readonly string _path;
            private readonly string _relative;

            /// <summary>记录要破坏的隔离载荷文件和对应进度路径。</summary>
            /// <param name="path">隔离库内载荷文件路径。</param>
            /// <param name="relative">事务进度消息中的目标相对路径。</param>
            internal DamagePayloadBeforeCopyProgress(string path, string relative)
            {
                _path = path;
                _relative = relative;
            }

            internal bool Triggered { get; private set; }

            /// <summary>首次创建目标临时文件时改写一个字节，保留载荷的修改时间。</summary>
            /// <param name="value">同步事务进度。</param>
            public void Report(BackupProgress value)
            {
                if (Triggered || value.Message != "已创建临时文件：" + _relative)
                {
                    return;
                }
                DateTime timestamp = File.GetLastWriteTimeUtc(_path);
                byte[] bytes = File.ReadAllBytes(_path);
                bytes[0] ^= 1;
                File.WriteAllBytes(_path, bytes);
                File.SetLastWriteTimeUtc(_path, timestamp);
                Triggered = true;
            }
        }

        /// <summary>所有目标写入后改变档案或历史版本，验证最后的身份复核。</summary>
        private sealed class LateChangeProgress : IProgress<BackupProgress>
        {
            private readonly Fixture _fixture;
            private readonly bool _changeProfile;
            private int _completed;

            /// <summary>绑定隔离夹具及要改变的身份来源。</summary>
            /// <param name="fixture">当前独立恢复夹具。</param>
            /// <param name="changeProfile">true 修改档案名称；false 修改快照版本。</param>
            internal LateChangeProgress(Fixture fixture, bool changeProfile)
            {
                _fixture = fixture;
                _changeProfile = changeProfile;
            }

            internal bool Triggered { get; private set; }

            /// <summary>第二个文件恢复完成后执行一次身份修改。</summary>
            /// <param name="value">同步恢复进度。</param>
            public void Report(BackupProgress value)
            {
                if (Triggered || !value.Message.StartsWith("已恢复：", StringComparison.Ordinal))
                {
                    return;
                }
                _completed++;
                if (_completed < 2)
                {
                    return;
                }

                if (_changeProfile)
                {
                    _fixture.Profile.Name = "外部更改的名称";
                }
                else
                {
                    string manifestPath = Path.Combine(_fixture.SnapshotDirectory, "manifest.json");
                    JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8))!.AsObject();
                    manifest["ToolVersion"] = "external-change";
                    File.WriteAllText(manifestPath, manifest.ToJsonString(), new UTF8Encoding(false));
                }
                Triggered = true;
            }
        }

        /// <summary>在首项真实恢复完成后同步取消，并可锁住该文件验证还原失败。</summary>
        private sealed class RestoreProgress : IProgress<BackupProgress>, IDisposable
        {
            private readonly string _root;
            private readonly CancellationTokenSource _cancellation;
            private readonly bool _lockFile;
            private readonly int _afterCompletions;
            private int _completed;
            private FileStream? _heldFile;

            /// <summary>绑定当前夹具和取消请求，不启动额外线程。</summary>
            /// <param name="root">测试软件根目录。</param>
            /// <param name="cancellation">要在真实文件恢复后取消的令牌源。</param>
            /// <param name="lockFile">是否独占刚恢复的文件，模拟还原失败。</param>
            /// <param name="afterCompletions">收到多少项文件恢复完成进度后触发。</param>
            internal RestoreProgress(string root, CancellationTokenSource cancellation, bool lockFile, int afterCompletions = 1)
            {
                _root = root;
                _cancellation = cancellation;
                _lockFile = lockFile;
                _afterCompletions = afterCompletions;
            }

            internal bool Triggered { get; private set; }

            /// <summary>在首个恢复完成进度点注入真实取消及可选文件独占。</summary>
            /// <param name="value">服务同步报告的进度信息。</param>
            public void Report(BackupProgress value)
            {
                const string prefix = "已恢复：";
                if (Triggered || !value.Message.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return;
                }

                _completed++;
                if (_completed < _afterCompletions)
                {
                    return;
                }

                string path = Path.Combine(_root, value.Message.Substring(prefix.Length));
                if (_lockFile && File.Exists(path))
                {
                    _heldFile = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                Triggered = true;
                _cancellation.Cancel();
            }

            /// <summary>解除本测试持有的独占文件句柄。</summary>
            internal void ReleaseLock()
            {
                _heldFile?.Dispose();
                _heldFile = null;
            }

            /// <summary>释放测试创建的文件句柄。</summary>
            public void Dispose()
            {
                ReleaseLock();
            }
        }
    }
}
