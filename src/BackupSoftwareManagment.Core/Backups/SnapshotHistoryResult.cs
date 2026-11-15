using System;
using System.Collections.Generic;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>保存一次只读历史枚举结果；损坏记录在列表中明确标记。</summary>
    public sealed class SnapshotHistoryResult
    {
        /// <summary>获取或设置历史目录是否成功枚举。</summary>
        public bool Success { get; set; }
        /// <summary>获取或设置枚举结果说明。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>获取或设置快照历史。</summary>
        public List<SnapshotHistoryEntry> Entries { get; set; } = new List<SnapshotHistoryEntry>();
    }

    /// <summary>展示一个成功快照的清单信息；未经完整检查不宣称内容仍然完整。</summary>
    public sealed class SnapshotHistoryEntry
    {
        /// <summary>获取或设置快照标识。</summary>
        public Guid SnapshotId { get; set; }
        /// <summary>获取或设置软件档案标识。</summary>
        public Guid ProfileId { get; set; }
        /// <summary>获取或设置创建 UTC 时间。</summary>
        public DateTime CreatedUtc { get; set; }
        /// <summary>获取或设置历史备注。</summary>
        public string Notes { get; set; } = string.Empty;
        /// <summary>获取或设置重要保护状态；清单或元信息损坏无法确认时为 null。</summary>
        public bool? IsProtected { get; set; }
        /// <summary>获取或设置用户看到的清单及元信息版本，用于阻止误操作已变化的历史。</summary>
        public string Revision { get; set; } = string.Empty;
        /// <summary>获取或设置文件数。</summary>
        public int FileCount { get; set; }
        /// <summary>获取或设置总字节数。</summary>
        public long TotalBytes { get; set; }
        /// <summary>获取或设置只读状态，清单可读不代表文件已经重新校验。</summary>
        public string Status { get; set; } = string.Empty;
        /// <summary>获取或设置快照实际目录。</summary>
        public string SnapshotDirectory { get; set; } = string.Empty;
        /// <summary>获取或设置通过格式校验的冻结清单；损坏时为 null。</summary>
        public SnapshotManifest? Manifest { get; set; }
    }
}
