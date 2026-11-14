using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace BackupSoftwareManagment.Core.Restores
{
    /// <summary>指定在一份历史快照内需要恢复的文件、完整目录及额外文件处理方式。</summary>
    public sealed class RestoreSelection
    {
        /// <summary>获取或设置显式选中的历史文件相对路径。</summary>
        [JsonRequired]
        public List<string> Files { get; set; } = new List<string>();

        /// <summary>获取或设置显式选中的完整历史目录相对路径；点号表示根目录。</summary>
        [JsonRequired]
        public List<string> Directories { get; set; } = new List<string>();

        /// <summary>获取或设置是否先保全再移出所选完整目录中后来新增的有效文件；不能与忽略新增项目同时启用。</summary>
        [JsonRequired]
        public bool RemoveExtras { get; set; } = true;

        /// <summary>获取或设置是否只扫描历史中选定的项目，不枚举或读取范围内后来新增的文件；启用时必须保留新增文件。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IgnoreExtraItems { get; set; }

        /// <summary>复制选区及其可变集合，不与调用方共享列表。</summary>
        /// <returns>具有相同路径、额外文件处理及扫描策略的独立选区。</returns>
        public RestoreSelection Clone()
        {
            return new RestoreSelection { Files = new List<string>(Files), Directories = new List<string>(Directories), RemoveExtras = RemoveExtras, IgnoreExtraItems = IgnoreExtraItems };
        }

        /// <summary>按 Windows 不区分大小写的路径语义比较已规范化的选区及额外文件策略。</summary>
        /// <param name="other">需要比较的另一个选区；null 不匹配显式选择。</param>
        /// <returns>路径集合、额外文件处理及扫描策略相同时返回 true。</returns>
        public bool IsEquivalentTo(RestoreSelection? other)
        {
            return other != null && RemoveExtras == other.RemoveExtras && IgnoreExtraItems == other.IgnoreExtraItems && new HashSet<string>(Files, StringComparer.OrdinalIgnoreCase).SetEquals(other.Files) && new HashSet<string>(Directories, StringComparer.OrdinalIgnoreCase).SetEquals(other.Directories);
        }

        /// <summary>判断文件是否被显式选择或位于已选完整目录中。</summary>
        /// <param name="path">已规范化的历史相对文件路径。</param>
        /// <returns>文件属于选区时返回 true；调用方仍须校验历史范围和排除规则。</returns>
        internal bool IncludesFile(string path)
        {
            path = path.Replace('/', '\\');
            foreach (string file in Files)
            {
                if (string.Equals(file, path, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return CoversDirectory(Path.GetDirectoryName(path) ?? ".");
        }

        /// <summary>判断目录是否为已选完整目录、自身的后代或所选项目必需的父目录。</summary>
        /// <param name="path">已规范化的相对目录。</param>
        /// <returns>目录是选区的一部分或必要父目录时返回 true。</returns>
        internal bool IncludesDirectory(string path)
        {
            path = path.Replace('/', '\\');
            if (CoversDirectory(path))
            {
                return true;
            }
            foreach (string directory in Directories)
            {
                if (IsWithin(directory, path))
                {
                    return true;
                }
            }
            foreach (string file in Files)
            {
                if (IsWithin(file, path))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>判断目录是否等于或位于显式选中的完整目录之下。</summary>
        /// <param name="path">已规范化的相对目录。</param>
        /// <returns>目录位于完整目录选择内时返回 true。</returns>
        internal bool CoversDirectory(string path)
        {
            path = path.Replace('/', '\\');
            foreach (string directory in Directories)
            {
                if (IsWithin(path, directory))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>按完整路径段比较相对路径，根目录点号覆盖全部子项。</summary>
        /// <param name="path">待判断路径。</param>
        /// <param name="directory">包含范围的相对目录。</param>
        /// <returns>路径等于或位于目录下时返回 true。</returns>
        internal static bool IsWithin(string path, string directory)
        {
            path = path.Replace('/', '\\');
            directory = directory.Replace('/', '\\');
            return directory == "." || string.Equals(path, directory, StringComparison.OrdinalIgnoreCase) || path.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase);
        }
    }
}
