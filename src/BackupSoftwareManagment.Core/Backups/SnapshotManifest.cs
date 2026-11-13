using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using BackupSoftwareManagment.Core.Models;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>冻结成功备份的身份、来源、范围和实际文件清单；不随当前档案修改。</summary>
    public sealed class SnapshotManifest
    {
        /// <summary>获取或设置格式版本，当前为 1。</summary>
        [JsonRequired]
        public int FormatVersion { get; set; } = 1;
        /// <summary>获取或设置快照固定标识。</summary>
        [JsonRequired]
        public Guid SnapshotId { get; set; }
        /// <summary>获取或设置所属软件档案标识。</summary>
        [JsonRequired]
        public Guid ProfileId { get; set; }
        /// <summary>获取或设置备份时的软件名称。</summary>
        [JsonRequired]
        public string ProfileName { get; set; } = string.Empty;
        /// <summary>获取或设置备份时的软件根目录。</summary>
        [JsonRequired]
        public string SourceRoot { get; set; } = string.Empty;
        /// <summary>获取或设置创建 UTC 时间。</summary>
        [JsonRequired]
        public DateTime CreatedUtc { get; set; }
        /// <summary>获取或设置创建工具版本。</summary>
        [JsonRequired]
        public string ToolVersion { get; set; } = string.Empty;
        /// <summary>获取或设置备份时的独立范围规则。</summary>
        [JsonRequired]
        public BackupScope Scope { get; set; } = new BackupScope();
        /// <summary>获取或设置全部实际备份文件。</summary>
        [JsonRequired]
        public List<SnapshotFile> Files { get; set; } = new List<SnapshotFile>();
        /// <summary>获取或设置纳入的目录，包括空目录。</summary>
        [JsonRequired]
        public List<string> Directories { get; set; } = new List<string>();
        /// <summary>获取或设置可选关联 exe 原路径；不复制此程序。</summary>
        [JsonRequired]
        public string? ExecutablePath { get; set; }
        /// <summary>获取或设置可选关联 exe 文件版本。</summary>
        [JsonRequired]
        public string? ExecutableVersion { get; set; }
        /// <summary>获取或设置可选关联 exe SHA-256。</summary>
        [JsonRequired]
        public string? ExecutableSha256 { get; set; }
    }

    /// <summary>保存一个备份文件的字节版本及原修改时间。</summary>
    public sealed class SnapshotFile
    {
        /// <summary>获取或设置相对软件根目录路径。</summary>
        [JsonRequired]
        public string RelativePath { get; set; } = string.Empty;
        /// <summary>获取或设置字节数。</summary>
        [JsonRequired]
        public long Length { get; set; }
        /// <summary>获取或设置 SHA-256。</summary>
        [JsonRequired]
        public string Sha256 { get; set; } = string.Empty;
        /// <summary>获取或设置原文件最后修改 UTC 时间。</summary>
        [JsonRequired]
        public DateTime LastWriteTimeUtc { get; set; }
    }
}
