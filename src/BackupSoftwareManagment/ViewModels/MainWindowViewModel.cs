using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Infrastructure;
using Prism.Commands;
using Prism.Mvvm;

namespace BackupSoftwareManagment.ViewModels
{
    /// <summary>
    /// 提供主窗口的基础展示与日志目录操作；当前不加载软件档案，也不执行备份或恢复。
    /// </summary>
    public class MainWindowViewModel : BindableBase
    {
        private readonly IApplicationLogger _logger;
        private readonly ApplicationPaths _paths;
        private DelegateCommand? _OpenLogDirectoryCommand;
        private string _statusMessage = "就绪";

        /// <summary>
        /// 使用应用已初始化的日志服务与路径创建主窗口数据，读取当前工具程序集版本。
        /// </summary>
        /// <param name="logger">记录用户操作和目录打开失败的应用日志服务。</param>
        /// <param name="paths">应用启动时确定的路径，其中日志目录已完成初始化。</param>
        public MainWindowViewModel(IApplicationLogger logger, ApplicationPaths paths)
        {
            _logger = logger;
            _paths = paths;
            ToolVersion = typeof(MainWindowViewModel).Assembly.GetName().Version!.ToString();
        }

        /// <summary>
        /// 获取软件档案列表；当前阶段为空，后续由档案加载流程填充。
        /// </summary>
        public ObservableCollection<SoftwareProfile> SoftwareProfiles { get; } = new ObservableCollection<SoftwareProfile>();

        /// <summary>
        /// 获取当前工具程序集的实际版本号。
        /// </summary>
        public string ToolVersion { get; }

        /// <summary>
        /// 获取本次应用运行使用的日志目录。
        /// </summary>
        public string LogDirectory => _paths.LogDirectory;

        /// <summary>
        /// 获取最近一次界面操作的状态说明。
        /// </summary>
        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        /// <summary>
        /// 获取通过 Windows 文件管理器打开日志目录的命令。
        /// </summary>
        public DelegateCommand OpenLogDirectoryCommand => _OpenLogDirectoryCommand ?? (_OpenLogDirectoryCommand = new DelegateCommand(ExecuteOpenLogDirectoryCommand));

        /// <summary>
        /// 请求系统打开已初始化的日志目录，并记录操作；打开失败时记录异常并更新界面状态。
        /// </summary>
        private void ExecuteOpenLogDirectoryCommand()
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = LogDirectory, UseShellExecute = true });
                _logger.WriteLogModify($"用户操作：打开日志目录，路径：{LogDirectory}");
                StatusMessage = "已请求打开日志目录。";
            }
            catch (Exception ex)
            {
                _logger.WriteLogError($"打开日志目录失败，路径：{LogDirectory}", ex);
                StatusMessage = "打开日志目录失败，请检查目录权限或系统关联。";
            }
        }
    }
}
