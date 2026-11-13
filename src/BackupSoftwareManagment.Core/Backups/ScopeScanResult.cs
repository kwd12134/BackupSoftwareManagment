using System.Collections.Generic;
using BackupSoftwareManagment.Core.Models;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>保存一次完整扫描的档案副本与预览；只在成功且无阻断时允许备份。</summary>
    public sealed class ScopeScanResult
    {
        /// <summary>获取或设置扫描是否完成；取消和技术异常由操作边界处理。</summary>
        public bool Success { get; set; }
        /// <summary>获取或设置扫描结果说明。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>获取或设置此次扫描使用的独立档案副本。</summary>
        public SoftwareProfile Profile { get; set; } = new SoftwareProfile();
        /// <summary>获取或设置确定排序的实际范围条目。</summary>
        public List<ScopeEntry> Entries { get; set; } = new List<ScopeEntry>();
        /// <summary>获取纳入的文件数。</summary>
        public int FileCount
        {
            get
            {
                int count = 0;
                foreach (ScopeEntry entry in Entries)
                {
                    if (entry.Kind == ScopeEntryKind.File && entry.Disposition == ScopeEntryDisposition.Included)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
        /// <summary>获取纳入文件的总字节数。</summary>
        public long TotalBytes
        {
            get
            {
                long total = 0;
                foreach (ScopeEntry entry in Entries)
                {
                    if (entry.Kind == ScopeEntryKind.File && entry.Disposition == ScopeEntryDisposition.Included)
                    {
                        total = checked(total + entry.Length);
                    }
                }
                return total;
            }
        }
        /// <summary>获取扫描完成、有效范围非空且没有待处理条目时是否可以备份。</summary>
        public bool CanBackup
        {
            get
            {
                if (!Success)
                {
                    return false;
                }
                bool hasIncluded = false;
                foreach (ScopeEntry entry in Entries)
                {
                    if (entry.Disposition == ScopeEntryDisposition.Blocked)
                    {
                        return false;
                    }
                    if (entry.Disposition == ScopeEntryDisposition.Included)
                    {
                        hasIncluded = true;
                    }
                }
                return hasIncluded;
            }
        }
    }
}
