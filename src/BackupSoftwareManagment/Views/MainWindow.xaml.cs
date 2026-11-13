using System.Windows;
using BackupSoftwareManagment.ViewModels;

namespace BackupSoftwareManagment.Views
{
    /// <summary>
    /// 展示软件列表、备份历史空状态和应用日志入口。
    /// </summary>
    public partial class MainWindow : Window
    {
        /// <summary>
        /// 初始化窗口并绑定由应用组合入口创建的视图模型，不在窗口内创建业务服务。
        /// </summary>
        /// <param name="viewModel">供当前窗口使用的主窗口视图模型。</param>
        public MainWindow(MainWindowViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
        }
    }
}
