namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>明确表达快照创建或完整性检查结果，不用成功结果承载部分完成。</summary>
    public sealed class BackupResult
    {
        /// <summary>获取或设置操作是否完整成功。</summary>
        public bool Success { get; set; }
        /// <summary>获取或设置结果及失败原因。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>获取或设置成功快照或失败暂存的实际目录。</summary>
        public string? SnapshotDirectory { get; set; }
        /// <summary>完整性检查成功时实际用于校验 payload 的清单；其他操作不设置。</summary>
        public SnapshotManifest? VerifiedManifest { get; set; }
    }
}
