using System;
using System.Collections.Generic;
using System.Windows;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;
using BackupSoftwareManagment.ViewModels;
using BackupSoftwareManagment.Views;
using Microsoft.Win32;

namespace BackupSoftwareManagment.Infrastructure.Dialogs
{
    /// <summary>
    /// 使用 WPF 和 Windows 原生选择窗口完成交互，将校验与保存交给编辑器和调用方。
    /// </summary>
    public sealed class UserDialogs : IUserDialogs
    {
        private readonly ProfileValidator _validator;
        private readonly IApplicationLogger _logger;

        /// <summary>
        /// 保存创建编辑器所需的校验与日志依赖，不创建或持有全局服务容器。
        /// </summary>
        /// <param name="validator">档案和相对路径校验服务。</param>
        /// <param name="logger">编辑器操作失败使用的日志入口。</param>
        public UserDialogs(ProfileValidator validator, IApplicationLogger logger)
        {
            _validator = validator;
            _logger = logger;
        }

        /// <summary>
        /// 打开原生目录选择窗口；界面技术异常交给调用命令处理。
        /// </summary>
        /// <param name="title">选择窗口标题。</param>
        /// <param name="initialDirectory">可选的初始浏览目录。</param>
        /// <returns>选中的完整目录，取消时返回 null。</returns>
        public string? ChooseFolder(string title, string? initialDirectory)
        {
            OpenFolderDialog dialog = new OpenFolderDialog { Title = title, InitialDirectory = initialDirectory ?? string.Empty, Multiselect = false };
            return dialog.ShowDialog() == true ? dialog.FolderName : null;
        }

        /// <summary>
        /// 打开原生文件选择窗口；不会读取、复制或运行所选文件。
        /// </summary>
        /// <param name="title">选择窗口标题。</param>
        /// <param name="initialDirectory">可选的初始浏览目录。</param>
        /// <param name="multiple">是否允许多选。</param>
        /// <param name="executableOnly">是否限定 exe 文件。</param>
        /// <returns>选中的完整文件路径；取消时返回空数组。</returns>
        public string[] ChooseFiles(string title, string? initialDirectory, bool multiple, bool executableOnly)
        {
            OpenFileDialog dialog = new OpenFileDialog { Title = title, InitialDirectory = initialDirectory ?? string.Empty, Multiselect = multiple, Filter = executableOnly ? "可执行程序 (*.exe)|*.exe" : "所有文件 (*.*)|*.*" };
            return dialog.ShowDialog() == true ? dialog.FileNames : Array.Empty<string>();
        }

        /// <summary>
        /// 显示默认拒绝的确认窗口，不执行被确认的业务操作。
        /// </summary>
        /// <param name="message">确认说明。</param>
        /// <param name="title">窗口标题。</param>
        /// <returns>用户选择是时返回 true。</returns>
        public bool Confirm(string message, string title)
        {
            return MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        /// <summary>
        /// 显示操作说明，不改变档案状态。
        /// </summary>
        /// <param name="message">说明内容。</param>
        /// <param name="title">窗口标题。</param>
        public void ShowMessage(string message, string title)
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>
        /// 为独立草稿创建编辑器和模态窗口，窗口归属于主窗口；保存委托仍由调用方负责。
        /// </summary>
        /// <param name="draft">调用方提供的独立档案草稿。</param>
        /// <param name="existingProfiles">用于冲突校验的当前档案列表。</param>
        /// <param name="saveProfile">执行真实保存并返回结果的委托。</param>
        public void EditProfile(SoftwareProfile draft, IReadOnlyList<SoftwareProfile> existingProfiles, Func<SoftwareProfile, ProfileSaveResult> saveProfile)
        {
            ProfileEditorViewModel viewModel = new ProfileEditorViewModel(draft, existingProfiles, saveProfile, _validator, this, _logger);
            ProfileEditorWindow window = new ProfileEditorWindow(viewModel) { Owner = Application.Current.MainWindow };
            window.ShowDialog();
        }
    }
}
