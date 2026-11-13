using System;
using System.Text.Json.Serialization;

namespace BackupSoftwareManagment.Core.Models
{
    /// <summary>
    /// 保存一个受管软件的档案信息及当前备份范围，不执行路径校验或文件操作。
    /// </summary>
    public class SoftwareProfile
    {
        /// <summary>
        /// 获取或设置档案的固定标识；新建档案时生成，读取已有档案时保留原值。
        /// </summary>
        [JsonRequired]
        public Guid Id { get; set; } = Guid.NewGuid();

        /// <summary>
        /// 获取或设置用于界面展示的软件名称。
        /// </summary>
        [JsonRequired]
        public string Name { get; set; } = string.Empty;

        /// <summary>
        /// 获取或设置软件根目录，备份范围中的相对路径以此目录为基准。
        /// </summary>
        [JsonRequired]
        public string RootDirectory { get; set; } = string.Empty;

        /// <summary>
        /// 获取或设置可选的关联程序路径；未关联程序时为 null，不据此自动改变备份范围。
        /// </summary>
        [JsonRequired]
        public string? ExecutablePath { get; set; }

        /// <summary>
        /// 获取或设置当前可编辑的备份范围，包含项与排除项均由用户指定。
        /// </summary>
        [JsonRequired]
        public BackupScope Scope { get; set; } = new BackupScope();

        /// <summary>
        /// 获取或设置档案备注，未填写时可以为 null。
        /// </summary>
        [JsonRequired]
        public string? Notes { get; set; }
    }
}
