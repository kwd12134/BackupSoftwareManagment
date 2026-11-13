using System;
using System.ComponentModel;
using System.Windows;
using BackupSoftwareManagment.ViewModels;

namespace BackupSoftwareManagment.Views
{
    /// <summary>
    /// 承载档案规则编辑器，统一处理保存完成、取消和系统关闭按钮。
    /// </summary>
    public partial class ProfileEditorWindow : Window
    {
        private readonly ProfileEditorViewModel _viewModel;

        /// <summary>
        /// 初始化模态编辑窗口并订阅关闭请求，不创建业务服务。
        /// </summary>
        /// <param name="viewModel">持有独立草稿、校验器和保存委托的编辑器。</param>
        public ProfileEditorWindow(ProfileEditorViewModel viewModel)
        {
            InitializeComponent();
            _viewModel = viewModel;
            DataContext = viewModel;
            _viewModel.RequestClose += OnRequestClose;
            Closing += OnWindowClosing;
            Closed += OnWindowClosed;
        }

        /// <summary>
        /// 设置模态结果以触发窗口关闭；保存成功时为 true，取消时为 false。
        /// </summary>
        /// <param name="saved">本次编辑是否已经成功保存。</param>
        private void OnRequestClose(bool saved)
        {
            DialogResult = saved;
        }

        /// <summary>
        /// 在所有关闭入口统一确认未保存修改，未确认时取消关闭。
        /// </summary>
        /// <param name="sender">正在关闭的窗口。</param>
        /// <param name="e">允许取消本次关闭的事件参数。</param>
        private void OnWindowClosing(object? sender, CancelEventArgs e)
        {
            if (!_viewModel.CanClose())
            {
                e.Cancel = true;
            }
        }

        /// <summary>
        /// 关闭后解除窗口与编辑器事件订阅，释放相互引用。
        /// </summary>
        /// <param name="sender">已关闭的窗口。</param>
        /// <param name="e">关闭事件参数。</param>
        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _viewModel.RequestClose -= OnRequestClose;
            Closing -= OnWindowClosing;
            Closed -= OnWindowClosed;
        }
    }
}
