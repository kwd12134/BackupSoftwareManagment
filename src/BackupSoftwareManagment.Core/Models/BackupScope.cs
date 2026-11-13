using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BackupSoftwareManagment.Core.Models
{
    /// <summary>
    /// 保存用户选择的包含项与排除项；路径均相对于软件根目录，本模型不执行扫描、匹配或校验。
    /// </summary>
    public class BackupScope
    {
        /// <summary>
        /// 获取或设置明确包含的文件相对路径，不使用通配符，也不包含同目录下的其他文件。
        /// </summary>
        [JsonRequired]
        public List<string> IncludedFiles { get; set; } = new List<string>();

        /// <summary>
        /// 获取或设置递归包含的目录相对路径，目录内文件仍受排除项约束。
        /// </summary>
        [JsonRequired]
        public List<string> IncludedDirectories { get; set; } = new List<string>();

        /// <summary>
        /// 获取或设置明确排除的文件或目录相对路径；目录排除包含其子项，排除优先于包含。
        /// </summary>
        [JsonRequired]
        public List<string> ExcludedPaths { get; set; } = new List<string>();

        /// <summary>
        /// 获取或设置相对路径的简单通配排除规则文本，使用 * 表示任意长度字符、? 表示单个字符，不使用正则表达式。
        /// </summary>
        [JsonRequired]
        public List<string> ExcludedPatterns { get; set; } = new List<string>();
    }
}
