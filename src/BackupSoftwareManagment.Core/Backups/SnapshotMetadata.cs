using System.Text.Json.Serialization;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>与冻结清单分开保存的备注和人工状态。</summary>
    public sealed class SnapshotMetadata
    {
        /// <summary>获取或设置格式版本，当前为 1。</summary>
        [JsonRequired]
        public int FormatVersion { get; set; } = 1;
        /// <summary>获取或设置创建备注。</summary>
        [JsonRequired]
        public string Notes { get; set; } = string.Empty;
        /// <summary>获取或设置重要保护标记；受保护时禁止工具内删除。</summary>
        [JsonRequired]
        public bool IsProtected { get; set; }
        /// <summary>获取或设置人工现场验证标记；哈希校验不更改此值。</summary>
        [JsonRequired]
        public bool IsFieldVerified { get; set; }
    }
}
