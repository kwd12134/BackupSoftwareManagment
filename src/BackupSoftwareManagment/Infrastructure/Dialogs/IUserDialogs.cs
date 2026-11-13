using System;
using System.Collections.Generic;
using BackupSoftwareManagment.Core.Models;

namespace BackupSoftwareManagment.Infrastructure.Dialogs
{
    /// <summary>
    /// 提供交互窗口和系统路径选择，不执行档案存储或备份恢复。
    /// </summary>
    public interface IUserDialogs
    {
        /// <summary>
        /// 选择一个已有目录。
        /// </summary>
        /// <param name="title">选择窗口标题。</param>
        /// <param name="initialDirectory">可选的初始浏览目录。</param>
        /// <returns>选中的完整目录；取消时返回 null。</returns>
        string? ChooseFolder(string title, string? initialDirectory);

        /// <summary>
        /// 选择已有文件，可限定为可执行程序。
        /// </summary>
        /// <param name="title">选择窗口标题。</param>
        /// <param name="initialDirectory">可选的初始浏览目录。</param>
        /// <param name="multiple">是否允许一次选择多个文件。</param>
        /// <param name="executableOnly">是否仅显示 exe 文件。</param>
        /// <returns>选中的完整文件路径；取消时返回空数组。</returns>
        string[] ChooseFiles(string title, string? initialDirectory, bool multiple, bool executableOnly);

        /// <summary>
        /// 请求用户确认当前操作。
        /// </summary>
        /// <param name="message">确认说明。</param>
        /// <param name="title">窗口标题。</param>
        /// <returns>明确选择是时返回 true，否则返回 false。</returns>
        bool Confirm(string message, string title);

        /// <summary>
        /// 显示一条操作说明。
        /// </summary>
        /// <param name="message">说明内容。</param>
        /// <param name="title">窗口标题。</param>
        void ShowMessage(string message, string title);

        /// <summary>
        /// 模态编辑独立档案草稿；只有保存委托成功后才按成功状态关闭窗口。
        /// </summary>
        /// <param name="draft">调用方提供的独立可编辑副本，不与主列表共享可变集合。</param>
        /// <param name="existingProfiles">用于校验名称和目录冲突的当前档案。</param>
        /// <param name="saveProfile">接收校验通过的候选档案并返回真实保存结果的委托。</param>
        void EditProfile(SoftwareProfile draft, IReadOnlyList<SoftwareProfile> existingProfiles, Func<SoftwareProfile, ProfileSaveResult> saveProfile);
    }
}
