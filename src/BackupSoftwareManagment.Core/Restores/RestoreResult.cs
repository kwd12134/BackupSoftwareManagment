using System;

namespace BackupSoftwareManagment.Core.Restores
{
    /// <summary>恢复、失败还原或撤销的实际结果。</summary>
    public sealed class RestoreResult
    {
        /// <summary>操作是否完整成功。</summary>
        public bool Success { get; set; }
        /// <summary>失败后是否已完整回到操作前。</summary>
        public bool RolledBack { get; set; }
        /// <summary>是否仍有待处理事务并阻止新的文件修改。</summary>
        public bool Pending { get; set; }
        /// <summary>结果及故障说明。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>用于人工核查的事务目录。</summary>
        public string OperationDirectory { get; set; } = string.Empty;
    }

    /// <summary>启动时识别的待处理恢复记录。</summary>
    public sealed class PendingRestoreResult
    {
        /// <summary>是否存在必须处理的记录。</summary>
        public bool HasPending { get; set; }
        /// <summary>状态及错误说明。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>记录指向的备份库，指针损坏时为空。</summary>
        public string LibraryDirectory { get; set; } = string.Empty;
        /// <summary>待处理事务 ID，指针损坏时为空。</summary>
        public Guid OperationId { get; set; }
        /// <summary>校验通过的事务所属软件名称。</summary>
        public string ProfileName { get; set; } = string.Empty;
        /// <summary>校验通过的事务目标根目录。</summary>
        public string TargetDirectory { get; set; } = string.Empty;
        /// <summary>当前档案、来源和事务均可核对，可以请求进一步还原。</summary>
        public bool CanRollback { get; set; }
    }
}
