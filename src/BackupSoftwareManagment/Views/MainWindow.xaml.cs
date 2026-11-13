using System.ComponentModel;
using System.Windows;
using BackupSoftwareManagment.ViewModels;

namespace BackupSoftwareManagment.Views
{
    /// <summary>
    /// 展示软件档案与真实备份区域，并避免文件任务尚未结束时关闭窗口。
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
            Closing += OnWindowClosing;
        }

        /// <summary>文件任务运行时保留窗口，提示用户等待安全结束，避免中途关闭。</summary>
        /// <param name="sender">正在关闭的主窗口。</param>
        /// <param name="e">可取消关闭的事件参数。</param>
        private void OnWindowClosing(object? sender, CancelEventArgs e)
        {
            MainWindowViewModel viewModel = (MainWindowViewModel)DataContext;
            if (viewModel.BackupWorkspace.IsBusy)
            {
                e.Cancel = true;
                MessageBox.Show(this, "文件任务仍在处理，请等待任务安全结束后退出；可取消的任务可先请求取消。", "任务进行中", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }
}
