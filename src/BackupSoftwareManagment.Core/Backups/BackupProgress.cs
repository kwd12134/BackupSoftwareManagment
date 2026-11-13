namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>向界面报告文件任务进度，不引用调度器或界面控件。</summary>
    public sealed class BackupProgress
    {
        /// <summary>获取或设置当前步骤及路径说明。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>获取或设置已经处理的文件数。</summary>
        public int CompletedFiles { get; set; }
        /// <summary>获取或设置已知文件总数；扫描尚未知时为零。</summary>
        public int TotalFiles { get; set; }
    }
}
