using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Models;

namespace BackupSoftwareManagment.Core.Restores
{
    /// <summary>恢复事务的可持久化阶段。</summary>
    internal enum RestoreJournalStatus { Preparing, Applying, RollingBack, Completed, RolledBack, Undoing, Undone }

    /// <summary>恢复事务和原始状态的完整记录。</summary>
    internal sealed class RestoreJournal
    {
        [JsonRequired] public int FormatVersion { get; set; } = 1;
        [JsonRequired] public Guid OperationId { get; set; }
        [JsonRequired] public Guid SnapshotId { get; set; }
        [JsonRequired] public string SnapshotFingerprint { get; set; } = string.Empty;
        [JsonRequired] public string ProfileFingerprint { get; set; } = string.Empty;
        [JsonRequired] public string LibraryDirectory { get; set; } = string.Empty;
        [JsonRequired] public string RootDirectory { get; set; } = string.Empty;
        [JsonRequired] public SoftwareProfile Profile { get; set; } = new SoftwareProfile();
        [JsonRequired] public DateTime CreatedUtc { get; set; }
        [JsonRequired] public RestoreJournalStatus Status { get; set; }
        [JsonRequired] public List<RestoreJournalEntry> Entries { get; set; } = new List<RestoreJournalEntry>();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RestoreSelection? Selection { get; set; }
    }

    /// <summary>一个目标路径的原状态、预期状态和已经持久化的操作意图。</summary>
    internal sealed class RestoreJournalEntry
    {
        [JsonRequired] public string RelativePath { get; set; } = string.Empty;
        [JsonRequired] public RestoreEntryKind Kind { get; set; }
        [JsonRequired] public RestoreAction Action { get; set; }
        [JsonRequired] public long BeforeLength { get; set; }
        [JsonRequired] public string BeforeSha256 { get; set; } = string.Empty;
        [JsonRequired] public DateTime BeforeLastWriteTimeUtc { get; set; }
        [JsonRequired] public long AfterLength { get; set; }
        [JsonRequired] public string AfterSha256 { get; set; } = string.Empty;
        [JsonRequired] public DateTime AfterLastWriteTimeUtc { get; set; }
        [JsonRequired] public string TemporaryName { get; set; } = string.Empty;
        [JsonRequired] public bool TemporaryCreated { get; set; }
        [JsonRequired] public uint TemporaryVolumeSerial { get; set; }
        [JsonRequired] public ulong TemporaryFileIndex { get; set; }
        [JsonRequired] public bool Intent { get; set; }
        [JsonRequired] public bool Applied { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool RetainedForExtraItems { get; set; }
    }

    /// <summary>工具数据目录中的待处理事务指针。</summary>
    internal sealed class PendingRestorePointer
    {
        [JsonRequired] public int FormatVersion { get; set; } = 1;
        [JsonRequired] public Guid OperationId { get; set; }
        [JsonRequired] public string LibraryDirectory { get; set; } = string.Empty;
    }

    /// <summary>以严格 JSON 和临时文件替换维护事务记录，不自行解释异常或删除证据。</summary>
    internal static class RestoreJournalStorage
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions { WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, AllowDuplicateProperties = false };

        /// <summary>读取并验证事务结构和身份；无效记录不返回可执行事务。</summary>
        /// <param name="directory">已经确认的事务目录。</param>
        /// <returns>完整有效的事务；不可信内容返回 null，访问异常上抛。</returns>
        internal static RestoreJournal? Read(string directory)
        {
            string path = Path.Combine(directory, "transaction.json");
            if (!SnapshotPaths.Exists(path) || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                return null;
            }
            RestoreJournal? journal = JsonSerializer.Deserialize<RestoreJournal>(File.ReadAllBytes(path), Options);
            if (journal == null || !ValidFormat(journal) || journal.OperationId == Guid.Empty || journal.SnapshotId == Guid.Empty || !IsHash(journal.SnapshotFingerprint) || !IsHash(journal.ProfileFingerprint) || journal.Profile == null || journal.Profile.Id == Guid.Empty || journal.Entries == null || !Path.IsPathFullyQualified(journal.LibraryDirectory) || !Path.IsPathFullyQualified(journal.RootDirectory) || !Enum.IsDefined(journal.Status))
            {
                return null;
            }
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (RestoreJournalEntry entry in journal.Entries)
            {
                if (entry == null || !SnapshotPaths.TryNormalizeRelative(entry.RelativePath, false, out string normalized) || normalized != entry.RelativePath || !paths.Add(normalized) || !Enum.IsDefined(entry.Kind) || !Enum.IsDefined(entry.Action) || entry.BeforeLength < 0 || entry.AfterLength < 0 || entry.Kind == RestoreEntryKind.File && string.Equals(Path.GetExtension(normalized), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                bool reverting = journal.Status == RestoreJournalStatus.RollingBack || journal.Status == RestoreJournalStatus.RolledBack || journal.Status == RestoreJournalStatus.Undoing || journal.Status == RestoreJournalStatus.Undone;
                if (entry.RetainedForExtraItems && (journal.FormatVersion != 3 || !reverting || entry.Kind != RestoreEntryKind.Directory || entry.Action != RestoreAction.CreateDirectory || !entry.Intent))
                {
                    return null;
                }
                if (entry.Kind == RestoreEntryKind.File && !ValidFileEntry(entry))
                {
                    return null;
                }
                if (entry.Kind == RestoreEntryKind.Directory && ((entry.Action != RestoreAction.CreateDirectory && entry.Action != RestoreAction.RemoveDirectory && entry.Action != RestoreAction.Keep) || entry.BeforeSha256 != string.Empty || entry.AfterSha256 != string.Empty || entry.TemporaryCreated || entry.TemporaryName != string.Empty))
                {
                    return null;
                }
                if (entry.Kind == RestoreEntryKind.File && (!entry.TemporaryName.StartsWith(".TeamAAS-restore-", StringComparison.Ordinal) || !entry.TemporaryName.EndsWith(".tmp", StringComparison.Ordinal) || !Guid.TryParseExact(entry.TemporaryName.Substring(17, entry.TemporaryName.Length - 21), "N", out _)))
                {
                    return null;
                }
            }
            return journal;
        }

        /// <summary>根据格式版本核对选择策略，保留旧事务处理新增文件的原有语义。</summary>
        /// <param name="journal">刚反序列化的恢复事务。</param>
        /// <returns>旧版范围或新版保留新增文件策略完整有效时为 true。</returns>
        private static bool ValidFormat(RestoreJournal journal)
        {
            if (journal.FormatVersion == 1)
            {
                return journal.Selection == null;
            }
            if (!ValidSelection(journal.Selection))
            {
                return false;
            }
            if (journal.FormatVersion == 2)
            {
                return !journal.Selection!.IgnoreExtraItems;
            }
            if (journal.FormatVersion == 3)
            {
                return journal.Selection!.IgnoreExtraItems && !journal.Selection.RemoveExtras;
            }
            return false;
        }

        /// <summary>检查新版事务的选区结构、相对路径及重复项；历史归属另由事务服务校验。</summary>
        /// <param name="selection">反序列化的恢复选区。</param>
        /// <returns>选区非空且文件和目录均为规范相对路径时返回 true。</returns>
        private static bool ValidSelection(RestoreSelection? selection)
        {
            if (selection == null || selection.Files == null || selection.Directories == null || selection.Files.Count + selection.Directories.Count == 0)
            {
                return false;
            }
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in selection.Files)
            {
                if (!SnapshotPaths.TryNormalizeRelative(path, false, out string normalized) || normalized != path || string.Equals(Path.GetExtension(normalized), ".exe", StringComparison.OrdinalIgnoreCase) || !paths.Add(normalized))
                {
                    return false;
                }
            }
            foreach (string path in selection.Directories)
            {
                if (!SnapshotPaths.TryNormalizeRelative(path, true, out string normalized) || normalized != path || !paths.Add(normalized))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>检查文件动作及两侧哈希组合，拒绝伪造或不完整的原始状态。</summary>
        /// <param name="entry">待读取的文件操作记录。</param>
        /// <returns>动作和哈希组合有效时为 true。</returns>
        private static bool ValidFileEntry(RestoreJournalEntry entry)
        {
            bool before = IsHash(entry.BeforeSha256);
            bool after = IsHash(entry.AfterSha256);
            return entry.Action switch
            {
                RestoreAction.Replace => before && after,
                RestoreAction.Add => entry.BeforeSha256 == string.Empty && after,
                RestoreAction.Remove => before && entry.AfterSha256 == string.Empty,
                RestoreAction.Keep => before && after && entry.BeforeLength == entry.AfterLength && string.Equals(entry.BeforeSha256, entry.AfterSha256, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        /// <summary>确认 SHA-256 为固定长度的十六进制字符串。</summary>
        /// <param name="value">待检查的哈希。</param>
        /// <returns>格式正确时为 true。</returns>
        private static bool IsHash(string value)
        {
            if (value == null || value.Length != 64)
            {
                return false;
            }
            foreach (char character in value)
            {
                if (!Uri.IsHexDigit(character))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>刷盘新版本并替换主记录，保留前一版；不清理失败时的临时文件。</summary>
        /// <param name="directory">事务目录。</param>
        /// <param name="journal">完整事务。</param>
        internal static void Write(string directory, RestoreJournal journal)
        {
            string path = Path.Combine(directory, "transaction.json");
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(journal, Options);
            using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (SnapshotPaths.Exists(path))
            {
                File.Replace(temporary, path, path + ".previous");
            }
            else
            {
                File.Move(temporary, path);
            }
        }

        /// <summary>创建并刷盘待处理指针，已有指针时绝不覆盖。</summary>
        /// <param name="path">指针文件路径。</param>
        /// <param name="pointer">事务标识与备份库。</param>
        internal static void WritePointer(string path, PendingRestorePointer pointer)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(pointer, Options);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, path);
        }

        /// <summary>严格读取待处理指针，不尝试修复损坏内容。</summary>
        /// <param name="path">指针文件路径。</param>
        /// <returns>有效指针；格式无效返回 null，访问异常上抛。</returns>
        internal static PendingRestorePointer? ReadPointer(string path)
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                return null;
            }
            PendingRestorePointer? pointer = JsonSerializer.Deserialize<PendingRestorePointer>(File.ReadAllBytes(path), Options);
            return pointer != null && pointer.FormatVersion == 1 && pointer.OperationId != Guid.Empty && Path.IsPathFullyQualified(pointer.LibraryDirectory) ? pointer : null;
        }
    }
}
