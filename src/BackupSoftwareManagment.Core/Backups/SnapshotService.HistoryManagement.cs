using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Restores;

namespace BackupSoftwareManagment.Core.Backups
{
    public sealed partial class SnapshotService
    {
        /// <summary>在库独占锁内重新核对快照身份和原保护状态，刷盘并原子替换元信息，保留上一版本。</summary>
        /// <param name="libraryDirectory">本机备份库。</param>
        /// <param name="profileId">快照所属档案 ID。</param>
        /// <param name="snapshotId">选中的快照 ID。</param>
        /// <param name="expectedIsProtected">用户看到并确认的原保护状态。</param>
        /// <param name="isProtected">本次需要设置的保护状态。</param>
        /// <param name="expectedRevision">加载历史时读取的清单及元信息字节版本。</param>
        /// <param name="profiles">当前完整软件档案，用于验证库不与受管范围重叠。</param>
        /// <returns>操作结果；无效清单、状态变化或恢复事务阻断时不会修改元信息。</returns>
        public BackupResult SetProtection(string libraryDirectory, Guid profileId, Guid snapshotId, bool expectedIsProtected, bool isProtected, string expectedRevision, IReadOnlyList<SoftwareProfile> profiles)
        {
            ValidationResult validation = _libraryValidator.Validate(libraryDirectory, profiles, out string library);
            if (!validation.IsValid || profileId == Guid.Empty || snapshotId == Guid.Empty)
            {
                return new BackupResult { Message = validation.IsValid ? "快照或档案 ID 无效。" : validation.Message };
            }
            if (!TryAcquireLibraryLock(library, out FileStream? libraryLock, out string reason))
            {
                return new BackupResult { Message = reason };
            }
            using (libraryLock)
            {
                validation = _libraryValidator.Validate(libraryDirectory, profiles, out string lockedLibrary);
                if (!validation.IsValid || !string.Equals(library, lockedLibrary, StringComparison.OrdinalIgnoreCase))
                {
                    return new BackupResult { Message = validation.IsValid ? "备份库位置已变化，请重新选择。" : validation.Message };
                }
                RestoreGateResult gate = _restoreGate.Check(library);
                if (gate.IsBlocked)
                {
                    return new BackupResult { Message = gate.Message };
                }
                validation = _paths.Resolve(library, Path.Combine("snapshots", profileId.ToString("N"), snapshotId.ToString("N")), true, out string snapshot);
                if (!validation.IsValid || !_reader.TryRead(snapshot, profileId, snapshotId, includeRevision: true, out _, out SnapshotMetadata? metadata, out string revision, out reason))
                {
                    return new BackupResult { Message = validation.IsValid ? reason : validation.Message };
                }
                if (metadata!.IsProtected != expectedIsProtected || !string.Equals(expectedRevision, revision, StringComparison.Ordinal))
                {
                    return new BackupResult { Message = "历史内容或保护状态已变化，请重新加载历史后确认。" };
                }
                if (metadata.IsProtected == isProtected)
                {
                    return new BackupResult { Success = true, Message = "重要保护状态未改变。", SnapshotDirectory = snapshot };
                }
                validation = _paths.Resolve(snapshot, "metadata.json", false, out string metadataPath);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message };
                }
                string previous = Path.Combine(snapshot, "metadata.previous.json");
                if (SnapshotPaths.Exists(previous))
                {
                    validation = _paths.Resolve(snapshot, "metadata.previous.json", false, out previous);
                    if (!validation.IsValid)
                    {
                        return new BackupResult { Message = "无法安全保留上一份元信息：" + validation.Message };
                    }
                }
                byte[] original = File.ReadAllBytes(metadataPath);
                SnapshotMetadata? currentMetadata;
                try
                {
                    currentMetadata = JsonSerializer.Deserialize<SnapshotMetadata>(original, _reader.JsonOptions);
                }
                catch (JsonException)
                {
                    return new BackupResult { Message = "元信息在保护设置期间已损坏或改变，请重新加载历史。" };
                }
                if (currentMetadata == null || currentMetadata.FormatVersion != metadata.FormatVersion || currentMetadata.IsProtected != metadata.IsProtected || currentMetadata.IsFieldVerified != metadata.IsFieldVerified || currentMetadata.Notes != metadata.Notes)
                {
                    return new BackupResult { Message = "元信息在保护设置期间发生变化，请重新加载历史。" };
                }
                metadata = currentMetadata;
                metadata.IsProtected = isProtected;
                byte[] content = JsonSerializer.SerializeToUtf8Bytes(metadata, _reader.JsonOptions);
                string temporary = Path.Combine(snapshot, $"metadata.{Guid.NewGuid():N}.tmp");
                WriteDurable(temporary, content, FileMode.CreateNew);
                validation = _paths.Resolve(snapshot, "metadata.json", false, out metadataPath);
                if (!validation.IsValid || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(original), SHA256.HashData(File.ReadAllBytes(metadataPath))) || !_reader.TryRead(snapshot, profileId, snapshotId, includeRevision: true, out _, out _, out revision, out _) || !string.Equals(expectedRevision, revision, StringComparison.Ordinal))
                {
                    return new BackupResult { Message = "保护设置期间元信息发生变化；未覆盖原文件，请核对暂存：" + temporary };
                }
                File.Replace(temporary, metadataPath, previous);
                return new BackupResult { Success = true, Message = isProtected ? "已设置重要备份保护。" : "已解除重要备份保护。", SnapshotDirectory = snapshot };
            }
        }

        /// <summary>在库锁内校验快照及保护和恢复依赖，移入隔离目录后逐项安全清理；失败保留剩余路径。</summary>
        /// <param name="libraryDirectory">本机备份库。</param>
        /// <param name="profileId">选中快照所属档案 ID。</param>
        /// <param name="snapshotId">需要删除的快照 ID。</param>
        /// <param name="expectedIsProtected">用户确认时看到的保护状态；受保护历史禁止删除。</param>
        /// <param name="expectedRevision">加载历史时读取的清单及元信息字节版本。</param>
        /// <param name="profiles">当前完整软件档案，用于验证库不与受管范围重叠。</param>
        /// <returns>删除结果；清理失败时返回隔离残留路径，不保证残留快照完整。</returns>
        public BackupResult Delete(string libraryDirectory, Guid profileId, Guid snapshotId, bool expectedIsProtected, string expectedRevision, IReadOnlyList<SoftwareProfile> profiles)
        {
            ValidationResult validation = _libraryValidator.Validate(libraryDirectory, profiles, out string library);
            if (!validation.IsValid || profileId == Guid.Empty || snapshotId == Guid.Empty)
            {
                return new BackupResult { Message = validation.IsValid ? "快照或档案 ID 无效。" : validation.Message };
            }
            if (!TryAcquireLibraryLock(library, out FileStream? libraryLock, out string reason))
            {
                return new BackupResult { Message = reason };
            }
            using (libraryLock)
            {
                validation = _libraryValidator.Validate(libraryDirectory, profiles, out string lockedLibrary);
                if (!validation.IsValid || !string.Equals(library, lockedLibrary, StringComparison.OrdinalIgnoreCase))
                {
                    return new BackupResult { Message = validation.IsValid ? "备份库位置已变化，请重新选择。" : validation.Message };
                }
                RestoreGateResult gate = _restoreGate.Check(library);
                if (gate.IsBlocked)
                {
                    return new BackupResult { Message = gate.Message };
                }
                validation = _paths.Resolve(library, Path.Combine("snapshots", profileId.ToString("N"), snapshotId.ToString("N")), true, out string snapshot);
                if (!validation.IsValid || !_reader.TryRead(snapshot, profileId, snapshotId, includeRevision: true, out _, out SnapshotMetadata? metadata, out string revision, out reason))
                {
                    return new BackupResult { Message = validation.IsValid ? reason : validation.Message };
                }
                if (metadata!.IsProtected != expectedIsProtected || !string.Equals(expectedRevision, revision, StringComparison.Ordinal))
                {
                    return new BackupResult { Message = "历史内容或保护状态已变化，请重新加载历史后确认。" };
                }
                if (metadata.IsProtected)
                {
                    return new BackupResult { Message = "该备份受到重要保护，请先明确解除保护。" };
                }
                validation = CheckUndoDependencies(library, profileId, snapshotId);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message };
                }
                BackupResult verified = Verify(library, profileId, snapshotId, CancellationToken.None);
                if (!verified.Success)
                {
                    return new BackupResult { Message = "无法确认备份完整，未删除：" + verified.Message };
                }
                if (!_reader.TryRead(snapshot, profileId, snapshotId, includeRevision: true, out _, out metadata, out revision, out reason) || metadata!.IsProtected || !string.Equals(expectedRevision, revision, StringComparison.Ordinal))
                {
                    return new BackupResult { Message = "确认完整性后保护状态或清单已变化，未删除：" + reason };
                }
                foreach (string path in Directory.EnumerateFileSystemEntries(snapshot))
                {
                    string name = Path.GetFileName(path);
                    if (name != "manifest.json" && name != "metadata.json" && name != "metadata.previous.json" && name != "payload")
                    {
                        return new BackupResult { Message = "备份含未知项目，未删除，请人工核对：" + name };
                    }
                }
                validation = _paths.CreateDirectory(library, "deleting", out string deleting);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message };
                }
                string isolated = Path.Combine(deleting, snapshotId.ToString("N") + "-" + Guid.NewGuid().ToString("N"));
                Directory.Move(snapshot, isolated);
                try
                {
                    DeleteIsolatedDirectory(deleting, isolated);
                    return new BackupResult { Success = true, Message = "备份历史已删除。" };
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidOperationException)
                {
                    return new BackupResult { Message = "备份已移出历史，但清理未完成；剩余内容不保证完整，请人工核对：" + isolated + "；" + exception.Message, SnapshotDirectory = isolated };
                }
            }
        }

        /// <summary>检查所有仍可作为撤销候选的已完成恢复事务，无法确认身份时阻止删除。</summary>
        /// <param name="library">已校验并持锁的备份库。</param>
        /// <param name="profileId">档案 ID。</param>
        /// <param name="snapshotId">选中的快照 ID。</param>
        /// <returns>存在依赖或事务无法核实时返回失败及原因。</returns>
        private ValidationResult CheckUndoDependencies(string library, Guid profileId, Guid snapshotId)
        {
            string operations = Path.Combine(library, "restore-operations");
            if (!SnapshotPaths.Exists(operations))
            {
                return ValidationResult.Valid();
            }
            ValidationResult validation = _paths.Resolve(library, "restore-operations", true, out operations);
            if (!validation.IsValid)
            {
                return ValidationResult.Invalid("无法确认恢复事务目录：" + validation.Message);
            }
            try
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(operations))
                {
                    if (!Guid.TryParseExact(Path.GetFileName(path), "N", out Guid operationId) || operationId == Guid.Empty)
                    {
                        return ValidationResult.Invalid("恢复事务目录包含无法识别的记录，未删除备份。");
                    }
                    validation = _paths.Resolve(operations, operationId.ToString("N"), true, out string directory);
                    if (!validation.IsValid)
                    {
                        return ValidationResult.Invalid("无法确认恢复事务路径，未删除备份：" + validation.Message);
                    }
                    RestoreJournal? journal = RestoreJournalStorage.Read(directory);
                    if (journal == null || journal.OperationId != operationId || !string.Equals(journal.LibraryDirectory, library, StringComparison.OrdinalIgnoreCase))
                    {
                        return ValidationResult.Invalid("无法确认恢复事务身份，未删除备份：" + directory);
                    }
                    if (journal.Status != RestoreJournalStatus.Completed && journal.Status != RestoreJournalStatus.RolledBack && journal.Status != RestoreJournalStatus.Undone)
                    {
                        return ValidationResult.Invalid("存在未完成恢复事务，未删除备份。");
                    }
                    if (journal.Status == RestoreJournalStatus.Completed && journal.Profile.Id == profileId && journal.SnapshotId == snapshotId)
                    {
                        return ValidationResult.Invalid("该备份被可撤销的恢复记录引用，暂不能删除。");
                    }
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is JsonException)
            {
                return ValidationResult.Invalid("无法核对恢复事务，未删除备份：" + exception.Message);
            }
            return ValidationResult.Valid();
        }

        /// <summary>逐层检查隔离区内路径并非递归删除普通文件与目录，不跟随重解析点。</summary>
        /// <param name="root">已检查的隔离区根目录。</param>
        /// <param name="directory">隔离区内当前目录。</param>
        private void DeleteIsolatedDirectory(string root, string directory)
        {
            ValidationResult validation = _paths.Resolve(root, Path.GetRelativePath(root, directory), true, out string resolved);
            if (!validation.IsValid)
            {
                throw new InvalidOperationException(validation.Message);
            }
            foreach (string path in Directory.EnumerateFileSystemEntries(resolved))
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("隔离目录包含链接，已停止清理：" + path);
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    DeleteIsolatedDirectory(root, path);
                }
                else
                {
                    validation = _paths.Resolve(root, Path.GetRelativePath(root, path), false, out string file);
                    if (!validation.IsValid)
                    {
                        throw new InvalidOperationException(validation.Message);
                    }
                    File.Delete(file);
                }
            }
            Directory.Delete(resolved, false);
        }
    }
}
