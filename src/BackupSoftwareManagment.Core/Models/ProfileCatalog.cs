using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BackupSoftwareManagment.Core.Models
{
    /// <summary>
    /// 保存本工具的软件档案集合及其文件格式版本，不包含受管软件的数据。
    /// </summary>
    public sealed class ProfileCatalog
    {
        /// <summary>
        /// 获取或设置档案格式版本；当前仅支持版本 1，不自动迁移其他版本。
        /// </summary>
        [JsonRequired]
        public int FormatVersion { get; set; } = 1;

        /// <summary>
        /// 获取或设置完整的软件档案集合；空集合表示尚未添加档案。
        /// </summary>
        [JsonRequired]
        public List<SoftwareProfile> Profiles { get; set; } = new List<SoftwareProfile>();
    }
}
