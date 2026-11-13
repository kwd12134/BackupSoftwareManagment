using System;
using System.IO;

namespace BackupSoftwareManagment.Infrastructure
{
    /// <summary>
    /// 保存工具自身的绝对路径，不创建目录，也不读取任何受管软件文件。
    /// </summary>
    public sealed class ApplicationPaths
    {
        /// <summary>
        /// 根据工具数据目录确定配置和日志位置，不依赖进程当前工作目录。
        /// </summary>
        /// <param name="dataDirectory">已经在启动入口确认的绝对数据目录。</param>
        public ApplicationPaths(string dataDirectory)
        {
            BaseDirectory = AppContext.BaseDirectory;
            DataDirectory = Path.GetFullPath(dataDirectory);
            LogDirectory = Path.Combine(DataDirectory, "Logs");
            ProfilesDirectory = Path.Combine(DataDirectory, "profiles");
            LogConfigurationFile = Path.Combine(BaseDirectory, "log4net.config");
        }

        /// <summary>获取当前工具程序所在目录。</summary>
        public string BaseDirectory { get; }

        /// <summary>获取工具自身的数据目录，不等同于用户将来选择的备份库。</summary>
        public string DataDirectory { get; }

        /// <summary>获取工具诊断日志目录。</summary>
        public string LogDirectory { get; }

        /// <summary>获取本工具的软件档案存储目录。</summary>
        public string ProfilesDirectory { get; }

        /// <summary>获取随程序部署的日志配置文件绝对路径。</summary>
        public string LogConfigurationFile { get; }
    }
}
