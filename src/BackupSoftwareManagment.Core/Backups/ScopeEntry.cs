using System;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>区分范围预览中的文件和目录。</summary>
    public enum ScopeEntryKind
    {
        /// <summary>普通文件。</summary>
        File,
        /// <summary>目录。</summary>
        Directory
    }

    /// <summary>说明条目是否进入本次备份。</summary>
    public enum ScopeEntryDisposition
    {
        /// <summary>纳入备份。</summary>
        Included,
        /// <summary>命中用户排除规则。</summary>
        Excluded,
        /// <summary>存在必须先处理的问题。</summary>
        Blocked
    }

    /// <summary>保存扫描时的相对路径、处理结果及文件内容版本，不修改源文件。</summary>
    public sealed class ScopeEntry
    {
        /// <summary>获取或设置相对软件根目录的路径；点号表示根目录。</summary>
        public string RelativePath { get; set; } = string.Empty;
        /// <summary>获取或设置实体类型。</summary>
        public ScopeEntryKind Kind { get; set; }
        /// <summary>获取或设置是否纳入备份。</summary>
        public ScopeEntryDisposition Disposition { get; set; }
        /// <summary>获取或设置排除或阻断的具体原因。</summary>
        public string Reason { get; set; } = string.Empty;
        /// <summary>获取或设置文件字节数，目录为零。</summary>
        public long Length { get; set; }
        /// <summary>获取或设置文件最后修改的 UTC 时间。</summary>
        public DateTime LastWriteTimeUtc { get; set; }
        /// <summary>获取或设置纳入文件的 SHA-256；不读取排除项内容。</summary>
        public string Sha256 { get; set; } = string.Empty;
    }
}
