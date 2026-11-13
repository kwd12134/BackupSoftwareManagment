using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Storage;
using BackupSoftwareManagment.Infrastructure;
using BackupSoftwareManagment.Infrastructure.Dialogs;
using Prism.Commands;
using Prism.Mvvm;

namespace BackupSoftwareManagment.ViewModels
{
    /// <summary>
    /// 管理软件档案列表与保存边界；编辑使用独立副本，成功落盘后才更新主界面。
    /// </summary>
    public class MainWindowViewModel : BindableBase
    {
        private readonly IApplicationLogger _logger;
        private readonly ApplicationPaths _paths;
        private readonly ProfileCatalogStore _profileStore;
        private readonly IUserDialogs _dialogs;
        private DelegateCommand? _OpenLogDirectoryCommand;
        private DelegateCommand? _AddProfileCommand;
        private DelegateCommand? _EditProfileCommand;
        private DelegateCommand? _DeleteProfileCommand;
        private DelegateCommand? _ReloadProfilesCommand;
        private string _statusMessage = "就绪";
        private string _profileStoreMessage = string.Empty;
        private string _revision = string.Empty;
        private bool _canManageProfiles;
        private SoftwareProfile? _selectedProfile;

        /// <summary>
        /// 取得显示版本并加载档案；读取失败时保留错误提示并禁用修改，不把失败当作空档案保存。
        /// </summary>
        /// <param name="logger">应用日志服务。</param>
        /// <param name="paths">工具自身路径。</param>
        /// <param name="profileStore">只负责本工具档案的存储服务。</param>
        /// <param name="dialogs">选择、编辑和确认操作的界面对话框。</param>
        /// <param name="backupWorkspace">独立的扫描、备份和历史操作区域。</param>
        public MainWindowViewModel(IApplicationLogger logger, ApplicationPaths paths, ProfileCatalogStore profileStore, IUserDialogs dialogs, BackupWorkspaceViewModel backupWorkspace)
        {
            _logger = logger;
            _paths = paths;
            _profileStore = profileStore;
            _dialogs = dialogs;
            BackupWorkspace = backupWorkspace;
            BackupWorkspace.PropertyChanged += OnBackupWorkspaceChanged;
            ToolVersion = typeof(MainWindowViewModel).Assembly.GetName().Version!.ToString();
            ExecuteReloadProfilesCommand();
        }

        /// <summary>获取已经成功读取或保存的软件档案。</summary>
        public ObservableCollection<SoftwareProfile> SoftwareProfiles { get; } = new ObservableCollection<SoftwareProfile>();

        /// <summary>获取独立文件任务区域，任务进行时锁定档案变更。</summary>
        public BackupWorkspaceViewModel BackupWorkspace { get; }

        /// <summary>获取或设置当前查看的档案，选择变化时刷新修改命令状态。</summary>
        public SoftwareProfile? SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                if (SetProperty(ref _selectedProfile, value))
                {
                    RaisePropertyChanged(nameof(HasSelectedProfile));
                    BackupWorkspace.SetContext(value, new List<SoftwareProfile>(SoftwareProfiles));
                    RefreshProfileCommands();
                }
            }
        }

        /// <summary>获取当前是否选中档案。</summary>
        public bool HasSelectedProfile => SelectedProfile != null;

        /// <summary>获取当前工具程序集的实际版本号。</summary>
        public string ToolVersion { get; }

        /// <summary>获取本次运行使用的日志目录。</summary>
        public string LogDirectory => _paths.LogDirectory;

        /// <summary>获取最近一次操作状态。</summary>
        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        /// <summary>获取档案加载状态或需要人工处理的错误。</summary>
        public string ProfileStoreMessage
        {
            get => _profileStoreMessage;
            private set => SetProperty(ref _profileStoreMessage, value);
        }

        /// <summary>获取当前是否允许修改档案；加载失败后只允许查看和重新加载。</summary>
        public bool CanManageProfiles
        {
            get => _canManageProfiles;
            private set
            {
                if (SetProperty(ref _canManageProfiles, value))
                {
                    BackupWorkspace.SetCatalogAvailability(value);
                    RefreshProfileCommands();
                }
            }
        }

        /// <summary>获取打开日志目录的命令。</summary>
        public DelegateCommand OpenLogDirectoryCommand => _OpenLogDirectoryCommand ?? (_OpenLogDirectoryCommand = new DelegateCommand(ExecuteOpenLogDirectoryCommand));

        /// <summary>获取创建新档案草稿的命令。</summary>
        public DelegateCommand AddProfileCommand => _AddProfileCommand ?? (_AddProfileCommand = new DelegateCommand(ExecuteAddProfileCommand, CanAddProfile));

        /// <summary>获取编辑当前档案副本的命令。</summary>
        public DelegateCommand EditProfileCommand => _EditProfileCommand ?? (_EditProfileCommand = new DelegateCommand(ExecuteEditProfileCommand, CanEditProfile));

        /// <summary>获取从本工具移除当前档案的命令。</summary>
        public DelegateCommand DeleteProfileCommand => _DeleteProfileCommand ?? (_DeleteProfileCommand = new DelegateCommand(ExecuteDeleteProfileCommand, CanEditProfile));

        /// <summary>获取重新加载磁盘档案的命令。</summary>
        public DelegateCommand ReloadProfilesCommand => _ReloadProfilesCommand ?? (_ReloadProfilesCommand = new DelegateCommand(ExecuteReloadProfilesCommand, CanReloadProfiles));

        /// <summary>根据档案加载、文件任务及未完成恢复状态判断是否允许添加档案。</summary>
        /// <returns>档案可用且没有文件任务或未完成恢复时为 true。</returns>
        private bool CanAddProfile()
        {
            return CanManageProfiles && BackupWorkspace.CanModifyProfiles;
        }

        /// <summary>根据已加载状态和选择判断是否允许编辑或移除档案。</summary>
        /// <returns>允许修改且有选择时为 true。</returns>
        private bool CanEditProfile()
        {
            return CanAddProfile() && HasSelectedProfile;
        }

        /// <summary>文件任务进行时禁止替换已冻结的档案上下文。</summary>
        /// <returns>当前没有文件任务时为 true。</returns>
        private bool CanReloadProfiles()
        {
            return BackupWorkspace.CanChangeContext;
        }

        /// <summary>文件任务或恢复阻断状态变化时刷新主窗口档案命令。</summary>
        /// <param name="sender">独立备份区域。</param>
        /// <param name="e">发生变化的属性。</param>
        private void OnBackupWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(BackupWorkspaceViewModel.IsBusy) || e.PropertyName == nameof(BackupWorkspaceViewModel.CanModifyProfiles))
            {
                RefreshProfileCommands();
            }
        }

        /// <summary>仅刷新已经创建的命令，避免为了刷新而提前创建所有命令。</summary>
        private void RefreshProfileCommands()
        {
            _AddProfileCommand?.RaiseCanExecuteChanged();
            _EditProfileCommand?.RaiseCanExecuteChanged();
            _DeleteProfileCommand?.RaiseCanExecuteChanged();
            _ReloadProfilesCommand?.RaiseCanExecuteChanged();
        }

        /// <summary>创建独立新草稿并打开编辑器，取消不会产生持久化档案。</summary>
        private void ExecuteAddProfileCommand()
        {
            _dialogs.EditProfile(new SoftwareProfile(), new List<SoftwareProfile>(SoftwareProfiles), SaveProfile);
        }

        /// <summary>复制所选档案及规则后打开编辑器，不直接绑定已保存的模型。</summary>
        private void ExecuteEditProfileCommand()
        {
            SoftwareProfile source = SelectedProfile!;
            SoftwareProfile draft = new SoftwareProfile
            {
                Id = source.Id,
                Name = source.Name,
                RootDirectory = source.RootDirectory,
                ExecutablePath = source.ExecutablePath,
                Notes = source.Notes,
                Scope = new BackupScope
                {
                    IncludedFiles = new List<string>(source.Scope.IncludedFiles),
                    IncludedDirectories = new List<string>(source.Scope.IncludedDirectories),
                    ExcludedPaths = new List<string>(source.Scope.ExcludedPaths),
                    ExcludedPatterns = new List<string>(source.Scope.ExcludedPatterns)
                }
            };
            _dialogs.EditProfile(draft, new List<SoftwareProfile>(SoftwareProfiles), SaveProfile);
        }

        /// <summary>保存已经通过编辑器校验的草稿；按固定 ID 更新或添加，仅成功时替换列表。</summary>
        /// <param name="profile">编辑器独立构造并验证过的候选档案。</param>
        /// <returns>存储结果；失败时编辑器继续保留输入。</returns>
        private ProfileSaveResult SaveProfile(SoftwareProfile profile)
        {
            List<SoftwareProfile> proposedProfiles = new List<SoftwareProfile>(SoftwareProfiles);
            int existingIndex = -1;
            for (int index = 0; index < proposedProfiles.Count; index++)
            {
                if (proposedProfiles[index].Id == profile.Id)
                {
                    existingIndex = index;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                proposedProfiles[existingIndex] = profile;
            }
            else
            {
                proposedProfiles.Add(profile);
            }

            ProfileSaveResult result = SaveCatalog(proposedProfiles, profile.Id);
            if (result.Success)
            {
                _logger.WriteLogModify($"保存软件档案：{profile.Name}；ID：{profile.Id}；目录：{profile.RootDirectory}");
                StatusMessage = $"已保存软件档案：{profile.Name}";
            }

            return result;
        }

        /// <summary>明确确认后只从档案集合中移除所选软件，不删除软件目录或其中的文件。</summary>
        private void ExecuteDeleteProfileCommand()
        {
            SoftwareProfile selected = SelectedProfile!;
            if (!_dialogs.Confirm($"从本工具移除“{selected.Name}”的档案及范围规则？\n\n软件目录和其中的文件会保留。", "移除软件档案"))
            {
                return;
            }

            List<SoftwareProfile> proposedProfiles = new List<SoftwareProfile>(SoftwareProfiles);
            proposedProfiles.Remove(selected);
            ProfileSaveResult result = SaveCatalog(proposedProfiles, null);
            if (!result.Success)
            {
                _dialogs.ShowMessage(result.Message, "档案未移除");
                return;
            }

            _logger.WriteLogModify($"移除软件档案：{selected.Name}；ID：{selected.Id}；保留目录：{selected.RootDirectory}");
            StatusMessage = $"已移除档案：{selected.Name}，原软件目录保留。";
        }

        /// <summary>使用加载时的文件版本保存整套档案，统一处理存储异常；成功后才更新版本和显示集合。</summary>
        /// <param name="profiles">拟保存的完整档案集合。</param>
        /// <param name="preferredId">成功后优先选择的档案 ID；null 时选择首个档案。</param>
        /// <returns>持久化结果；技术异常记录为错误并转换为界面可展示的失败。</returns>
        private ProfileSaveResult SaveCatalog(IReadOnlyList<SoftwareProfile> profiles, Guid? preferredId)
        {
            ProfileSaveResult result;
            try
            {
                result = _profileStore.Save(profiles, _revision);
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"保存软件档案失败；存储目录：{_paths.ProfilesDirectory}", exception);
                result = ProfileSaveResult.Failed($"保存未完成：{exception.Message}\n输入已保留，请检查目录权限或日志后重试。");
            }

            if (!result.Success)
            {
                StatusMessage = result.Message;
                return result;
            }

            _revision = result.Revision;
            ApplyProfiles(profiles, preferredId);
            ProfileStoreMessage = $"共 {SoftwareProfiles.Count} 个软件档案；保存位置：{_paths.ProfilesDirectory}";
            return result;
        }

        /// <summary>从磁盘重新加载；失败时保留上次显示内容并禁用修改，成功后更新版本和选择。</summary>
        private void ExecuteReloadProfilesCommand()
        {
            try
            {
                ProfileLoadResult result = _profileStore.Load();
                if (!result.Success)
                {
                    CanManageProfiles = false;
                    ProfileStoreMessage = result.Message;
                    StatusMessage = "档案读取失败，修改已停用；请处理文件问题后重新加载。";
                    _logger.WriteLogWarn($"档案读取失败：{result.Message}");
                    return;
                }

                _revision = result.Revision;
                ApplyProfiles(result.Profiles, SelectedProfile?.Id);
                CanManageProfiles = true;
                ProfileStoreMessage = $"共 {SoftwareProfiles.Count} 个软件档案；保存位置：{_paths.ProfilesDirectory}";
                StatusMessage = "软件档案已加载。";
                _logger.WriteLogInfo($"软件档案已加载，共 {SoftwareProfiles.Count} 个；目录：{_paths.ProfilesDirectory}");
            }
            catch (Exception exception)
            {
                CanManageProfiles = false;
                _logger.WriteLogError($"读取软件档案失败；存储目录：{_paths.ProfilesDirectory}", exception);
                ProfileStoreMessage = $"无法读取档案：{exception.Message}";
                StatusMessage = "档案读取失败，修改已停用；请检查目录权限后重新加载。";
            }
        }

        /// <summary>用已读取或已保存的集合更新界面，并按固定 ID 恢复选择。</summary>
        /// <param name="profiles">独立于界面集合的有效档案列表。</param>
        /// <param name="preferredId">优先选择的固定 ID。</param>
        private void ApplyProfiles(IReadOnlyList<SoftwareProfile> profiles, Guid? preferredId)
        {
            SoftwareProfile? preferred = null;
            SoftwareProfiles.Clear();
            foreach (SoftwareProfile profile in profiles)
            {
                SoftwareProfiles.Add(profile);
                if (profile.Id == preferredId)
                {
                    preferred = profile;
                }
            }

            if (preferred == null && SoftwareProfiles.Count > 0)
            {
                preferred = SoftwareProfiles[0];
            }

            SelectedProfile = preferred;
        }

        /// <summary>请求系统打开日志目录并记录操作；失败时记录异常并更新界面状态。</summary>
        private void ExecuteOpenLogDirectoryCommand()
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = LogDirectory, UseShellExecute = true });
                _logger.WriteLogModify($"用户操作：打开日志目录，路径：{LogDirectory}");
                StatusMessage = "已请求打开日志目录。";
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"打开日志目录失败，路径：{LogDirectory}", exception);
                StatusMessage = "打开日志目录失败，请检查目录权限或系统关联。";
            }
        }
    }
}
