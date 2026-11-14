using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using BackupSoftwareManagment.Core.Backups;

namespace BackupSoftwareManagment.Core.Restores
{
    /// <summary>区分恢复计划中的普通文件与目录。</summary>
    public enum RestoreEntryKind
    {
        /// <summary>普通文件。</summary>
        File,
        /// <summary>普通目录。</summary>
        Directory
    }

    /// <summary>表示目标相对于备份需要进行的操作。</summary>
    public enum RestoreAction
    {
        /// <summary>目标内容与备份一致。</summary>
        Keep,
        /// <summary>现有文件将由备份覆盖。</summary>
        Replace,
        /// <summary>补回当前缺失的文件。</summary>
        Add,
        /// <summary>移出备份范围内后来新增的文件。</summary>
        Remove,
        /// <summary>创建缺失的目录。</summary>
        CreateDirectory,
        /// <summary>仅在处理完子项且目录为空时移除额外目录。</summary>
        RemoveDirectory
    }

    /// <summary>恢复预览中的一个目标实体及其前后内容版本。</summary>
    public sealed class RestorePlanEntry
    {
        /// <summary>相对软件根目录的路径。</summary>
        public string RelativePath { get; set; } = string.Empty;
        /// <summary>实体类型。</summary>
        public RestoreEntryKind Kind { get; set; }
        /// <summary>计划动作。</summary>
        public RestoreAction Action { get; set; }
        /// <summary>恢复前文件长度；不存在或目录为零。</summary>
        public long BeforeLength { get; set; }
        /// <summary>恢复前文件哈希；不存在或目录为空。</summary>
        public string BeforeSha256 { get; set; } = string.Empty;
        /// <summary>恢复前文件修改时间；不存在或目录为默认值。</summary>
        public DateTime BeforeLastWriteTimeUtc { get; set; }
        /// <summary>备份文件长度；不存在或目录为零。</summary>
        public long AfterLength { get; set; }
        /// <summary>备份文件哈希；不存在或目录为空。</summary>
        public string AfterSha256 { get; set; } = string.Empty;
        /// <summary>备份文件修改时间；不存在或目录为默认值。</summary>
        public DateTime AfterLastWriteTimeUtc { get; set; }
    }

    /// <summary>一次只读恢复预览，执行前必须重新生成并核对。</summary>
    public sealed class RestorePlan
    {
        /// <summary>预览是否完成并通过检查。</summary>
        public bool Success { get; set; }
        /// <summary>预览是否可用于下一步确认，执行前仍需复核。</summary>
        public bool CanRestore => Success;
        /// <summary>检查结果说明。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>当前软件档案标识。</summary>
        public Guid ProfileId { get; set; }
        /// <summary>待恢复的历史快照标识。</summary>
        public Guid SnapshotId { get; set; }
        /// <summary>已校验的目标根目录。</summary>
        public string RootDirectory { get; set; } = string.Empty;
        /// <summary>已校验的历史快照目录。</summary>
        public string SnapshotDirectory { get; set; } = string.Empty;
        /// <summary>预览时当前档案内容的 SHA-256，用于发现范围或关联程序变化。</summary>
        public string ProfileFingerprint { get; set; } = string.Empty;
        /// <summary>本次校验使用的历史清单 SHA-256，用于发现预览后的清单变更。</summary>
        public string SnapshotFingerprint { get; set; } = string.Empty;
        /// <summary>获取或设置本次规范化选区；null 表示兼容旧版的历史完整范围。</summary>
        public RestoreSelection? Selection { get; set; }
        /// <summary>按稳定顺序排列的文件与目录动作；额外目录从深到浅排在最后。</summary>
        public List<RestorePlanEntry> Entries { get; set; } = new List<RestorePlanEntry>();

        /// <summary>核对恢复计划是否对应界面加载时展示的历史清单。</summary>
        /// <param name="manifest">界面展示的已通过结构检查的历史清单。</param>
        /// <returns>计划成功且清单身份和内容一致时为 true；不检查文件载荷。</returns>
        public bool MatchesSnapshot(SnapshotManifest manifest)
        {
            return Success && manifest.ProfileId == ProfileId && manifest.SnapshotId == SnapshotId && string.Equals(SnapshotFingerprint, ComputeSnapshotFingerprint(manifest), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>对已读取的历史清单计算稳定内容指纹，用于比较同一序列化格式下的清单版本。</summary>
        /// <param name="manifest">需要计算指纹的历史清单。</param>
        /// <returns>清单序列化内容的 SHA-256 十六进制文本。</returns>
        internal static string ComputeSnapshotFingerprint(SnapshotManifest manifest)
        {
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest)));
        }

        /// <summary>比较两次成功预览的身份、目标及各项内容版本，不访问文件系统。</summary>
        /// <param name="other">需要比较的另一次计划。</param>
        /// <returns>所有参与执行的字段一致时返回 true。</returns>
        public bool IsEquivalentTo(RestorePlan other)
        {
            if (!Success || !other.Success || ProfileId != other.ProfileId || SnapshotId != other.SnapshotId || !string.Equals(RootDirectory, other.RootDirectory, StringComparison.OrdinalIgnoreCase) || !string.Equals(SnapshotDirectory, other.SnapshotDirectory, StringComparison.OrdinalIgnoreCase) || ProfileFingerprint != other.ProfileFingerprint || SnapshotFingerprint != other.SnapshotFingerprint || (Selection == null ? other.Selection != null : !Selection.IsEquivalentTo(other.Selection)) || Entries.Count != other.Entries.Count)
            {
                return false;
            }

            for (int index = 0; index < Entries.Count; index++)
            {
                RestorePlanEntry first = Entries[index];
                RestorePlanEntry second = other.Entries[index];
                if (!string.Equals(first.RelativePath, second.RelativePath, StringComparison.OrdinalIgnoreCase) || first.Kind != second.Kind || first.Action != second.Action || first.BeforeLength != second.BeforeLength || !string.Equals(first.BeforeSha256, second.BeforeSha256, StringComparison.OrdinalIgnoreCase) || first.BeforeLastWriteTimeUtc != second.BeforeLastWriteTimeUtc || first.AfterLength != second.AfterLength || !string.Equals(first.AfterSha256, second.AfterSha256, StringComparison.OrdinalIgnoreCase) || first.AfterLastWriteTimeUtc != second.AfterLastWriteTimeUtc)
                {
                    return false;
                }
            }
            return true;
        }
    }
}
