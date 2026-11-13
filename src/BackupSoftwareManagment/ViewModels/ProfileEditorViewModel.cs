using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;
using BackupSoftwareManagment.Infrastructure.Dialogs;
using Prism.Commands;
using Prism.Mvvm;

namespace BackupSoftwareManagment.ViewModels
{
    /// <summary>
    /// 编辑软件档案与范围规则；不扫描目录内容，不执行备份、恢复或生产程序。
    /// </summary>
    public sealed class ProfileEditorViewModel : BindableBase
    {
        private readonly SoftwareProfile _original;
        private readonly IReadOnlyList<SoftwareProfile> _existingProfiles;
        private readonly Func<SoftwareProfile, ProfileSaveResult> _saveProfile;
        private readonly ProfileValidator _validator;
        private readonly IUserDialogs _dialogs;
        private readonly IApplicationLogger _logger;
        private string _name;
        private string _rootDirectory;
        private string _executablePath;
        private string _notes;
        private string _newPattern = string.Empty;
        private string _statusMessage = "当前只保存范围规则，不扫描文件，也不执行备份或恢复。";
        private string? _selectedIncludedFile;
        private string? _selectedIncludedDirectory;
        private string? _selectedExcludedPath;
        private string? _selectedExcludedPattern;
        private bool _saved;
        private DelegateCommand? _ChooseRootCommand;
        private DelegateCommand? _ChooseExecutableCommand;
        private DelegateCommand? _ClearExecutableCommand;
        private DelegateCommand? _AddIncludedFilesCommand;
        private DelegateCommand? _AddIncludedDirectoryCommand;
        private DelegateCommand? _IncludeRootCommand;
        private DelegateCommand? _AddExcludedFilesCommand;
        private DelegateCommand? _AddExcludedDirectoryCommand;
        private DelegateCommand? _AddPatternCommand;
        private DelegateCommand? _RemoveIncludedFileCommand;
        private DelegateCommand? _RemoveIncludedDirectoryCommand;
        private DelegateCommand? _RemoveExcludedPathCommand;
        private DelegateCommand? _RemoveExcludedPatternCommand;
        private DelegateCommand? _SaveCommand;
        private DelegateCommand? _CancelCommand;

        /// <summary>
        /// 从独立草稿建立编辑字段与规则集合，保留原值用于关闭时判断是否有未保存修改。
        /// </summary>
        /// <param name="draft">调用方提供的独立档案副本，编辑器不直接修改它。</param>
        /// <param name="existingProfiles">用于最终保存校验的当前档案。</param>
        /// <param name="saveProfile">接收完整候选档案并返回真实保存结果的委托。</param>
        /// <param name="validator">档案与路径校验服务。</param>
        /// <param name="dialogs">目录、文件选择与确认窗口入口。</param>
        /// <param name="logger">编辑器技术异常的日志入口。</param>
        public ProfileEditorViewModel(SoftwareProfile draft, IReadOnlyList<SoftwareProfile> existingProfiles, Func<SoftwareProfile, ProfileSaveResult> saveProfile, ProfileValidator validator, IUserDialogs dialogs, IApplicationLogger logger)
        {
            _original = draft;
            _existingProfiles = existingProfiles;
            _saveProfile = saveProfile;
            _validator = validator;
            _dialogs = dialogs;
            _logger = logger;
            _name = draft.Name;
            _rootDirectory = draft.RootDirectory;
            _executablePath = draft.ExecutablePath ?? string.Empty;
            _notes = draft.Notes ?? string.Empty;
            IncludedFiles = new ObservableCollection<string>(draft.Scope.IncludedFiles);
            IncludedDirectories = new ObservableCollection<string>(draft.Scope.IncludedDirectories);
            ExcludedPaths = new ObservableCollection<string>(draft.Scope.ExcludedPaths);
            ExcludedPatterns = new ObservableCollection<string>(draft.Scope.ExcludedPatterns);
        }

        /// <summary>请求模态窗口关闭，参数为 true 表示已经成功保存。</summary>
        public event Action<bool>? RequestClose;

        /// <summary>获取或设置档案名称。</summary>
        public string Name { get => _name; set => SetProperty(ref _name, value); }

        /// <summary>获取由目录选择窗口确定的软件根目录。</summary>
        public string RootDirectory { get => _rootDirectory; private set => SetProperty(ref _rootDirectory, value); }

        /// <summary>获取可选关联程序路径；关联不表示纳入备份范围。</summary>
        public string ExecutablePath { get => _executablePath; private set => SetProperty(ref _executablePath, value); }

        /// <summary>获取或设置档案备注。</summary>
        public string Notes { get => _notes; set => SetProperty(ref _notes, value); }

        /// <summary>获取或设置尚未加入集合的排除规则文本。</summary>
        public string NewPattern { get => _newPattern; set => SetProperty(ref _newPattern, value); }

        /// <summary>获取最近一次操作或校验结果。</summary>
        public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

        /// <summary>获取明确包含的相对文件路径。</summary>
        public ObservableCollection<string> IncludedFiles { get; }

        /// <summary>获取递归包含的相对目录路径；点号表示软件根目录。</summary>
        public ObservableCollection<string> IncludedDirectories { get; }

        /// <summary>获取明确排除的相对文件或目录路径。</summary>
        public ObservableCollection<string> ExcludedPaths { get; }

        /// <summary>获取用户手动输入的排除规则。</summary>
        public ObservableCollection<string> ExcludedPatterns { get; }

        /// <summary>获取或设置当前选中的包含文件。</summary>
        public string? SelectedIncludedFile { get => _selectedIncludedFile; set => SetProperty(ref _selectedIncludedFile, value); }

        /// <summary>获取或设置当前选中的包含目录。</summary>
        public string? SelectedIncludedDirectory { get => _selectedIncludedDirectory; set => SetProperty(ref _selectedIncludedDirectory, value); }

        /// <summary>获取或设置当前选中的排除路径。</summary>
        public string? SelectedExcludedPath { get => _selectedExcludedPath; set => SetProperty(ref _selectedExcludedPath, value); }

        /// <summary>获取或设置当前选中的排除规则。</summary>
        public string? SelectedExcludedPattern { get => _selectedExcludedPattern; set => SetProperty(ref _selectedExcludedPattern, value); }

        /// <summary>获取软件根目录选择命令。</summary>
        public DelegateCommand ChooseRootCommand => _ChooseRootCommand ?? (_ChooseRootCommand = new DelegateCommand(ExecuteChooseRootCommand));
        /// <summary>获取关联程序选择命令。</summary>
        public DelegateCommand ChooseExecutableCommand => _ChooseExecutableCommand ?? (_ChooseExecutableCommand = new DelegateCommand(ExecuteChooseExecutableCommand));
        /// <summary>获取清除可选关联程序的命令。</summary>
        public DelegateCommand ClearExecutableCommand => _ClearExecutableCommand ?? (_ClearExecutableCommand = new DelegateCommand(ExecuteClearExecutableCommand));
        /// <summary>获取添加包含文件的命令。</summary>
        public DelegateCommand AddIncludedFilesCommand => _AddIncludedFilesCommand ?? (_AddIncludedFilesCommand = new DelegateCommand(ExecuteAddIncludedFilesCommand));
        /// <summary>获取添加包含目录的命令。</summary>
        public DelegateCommand AddIncludedDirectoryCommand => _AddIncludedDirectoryCommand ?? (_AddIncludedDirectoryCommand = new DelegateCommand(ExecuteAddIncludedDirectoryCommand));
        /// <summary>获取将根目录加入包含项的命令。</summary>
        public DelegateCommand IncludeRootCommand => _IncludeRootCommand ?? (_IncludeRootCommand = new DelegateCommand(ExecuteIncludeRootCommand));
        /// <summary>获取添加排除文件的命令。</summary>
        public DelegateCommand AddExcludedFilesCommand => _AddExcludedFilesCommand ?? (_AddExcludedFilesCommand = new DelegateCommand(ExecuteAddExcludedFilesCommand));
        /// <summary>获取添加排除目录的命令。</summary>
        public DelegateCommand AddExcludedDirectoryCommand => _AddExcludedDirectoryCommand ?? (_AddExcludedDirectoryCommand = new DelegateCommand(ExecuteAddExcludedDirectoryCommand));
        /// <summary>获取添加手输排除规则的命令。</summary>
        public DelegateCommand AddPatternCommand => _AddPatternCommand ?? (_AddPatternCommand = new DelegateCommand(ExecuteAddPatternCommand));
        /// <summary>获取移除选中包含文件的命令。</summary>
        public DelegateCommand RemoveIncludedFileCommand => _RemoveIncludedFileCommand ?? (_RemoveIncludedFileCommand = new DelegateCommand(ExecuteRemoveIncludedFileCommand));
        /// <summary>获取移除选中包含目录的命令。</summary>
        public DelegateCommand RemoveIncludedDirectoryCommand => _RemoveIncludedDirectoryCommand ?? (_RemoveIncludedDirectoryCommand = new DelegateCommand(ExecuteRemoveIncludedDirectoryCommand));
        /// <summary>获取移除选中排除路径的命令。</summary>
        public DelegateCommand RemoveExcludedPathCommand => _RemoveExcludedPathCommand ?? (_RemoveExcludedPathCommand = new DelegateCommand(ExecuteRemoveExcludedPathCommand));
        /// <summary>获取移除选中排除规则的命令。</summary>
        public DelegateCommand RemoveExcludedPatternCommand => _RemoveExcludedPatternCommand ?? (_RemoveExcludedPatternCommand = new DelegateCommand(ExecuteRemoveExcludedPatternCommand));
        /// <summary>获取校验并保存完整档案的命令。</summary>
        public DelegateCommand SaveCommand => _SaveCommand ?? (_SaveCommand = new DelegateCommand(ExecuteSaveCommand));
        /// <summary>获取请求取消编辑的命令，未保存确认由窗口关闭流程统一执行。</summary>
        public DelegateCommand CancelCommand => _CancelCommand ?? (_CancelCommand = new DelegateCommand(ExecuteCancelCommand));

        /// <summary>
        /// 选择根目录；已有规则或关联程序时先确认，确认后清空依赖旧根目录的内容。
        /// </summary>
        private void ExecuteChooseRootCommand()
        {
            try
            {
                string? selected = _dialogs.ChooseFolder("选择软件根目录", RootDirectory);
                if (selected == null || string.Equals(selected, RootDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                bool hasDependentValues = IncludedFiles.Count > 0 || IncludedDirectories.Count > 0 || ExcludedPaths.Count > 0 || ExcludedPatterns.Count > 0 || !string.IsNullOrEmpty(ExecutablePath) || !string.IsNullOrWhiteSpace(NewPattern);
                if (hasDependentValues && !_dialogs.Confirm("更换根目录会清空当前包含项、排除项、正在输入的排除规则及关联程序，避免旧规则作用于新目录。是否继续？", "更换软件根目录"))
                {
                    return;
                }

                RootDirectory = selected;
                ExecutablePath = string.Empty;
                IncludedFiles.Clear();
                IncludedDirectories.Clear();
                ExcludedPaths.Clear();
                ExcludedPatterns.Clear();
                NewPattern = string.Empty;
                StatusMessage = "根目录已更改，请为此目录设置需要保存的范围规则。";
            }
            catch (Exception ex)
            {
                _logger.WriteLogError("选择软件根目录失败。", ex);
                StatusMessage = $"选择根目录失败：{ex.Message}";
            }
        }

        /// <summary>
        /// 选择可选关联程序，不运行程序，也不将它加入包含项。
        /// </summary>
        private void ExecuteChooseExecutableCommand()
        {
            try
            {
                string[] selected = _dialogs.ChooseFiles("选择关联程序", RootDirectory, false, true);
                if (selected.Length == 0)
                {
                    return;
                }

                ExecutablePath = selected[0];
                StatusMessage = "已选择关联程序；该程序不会自动加入备份范围。";
            }
            catch (Exception ex)
            {
                _logger.WriteLogError("选择关联程序失败。", ex);
                StatusMessage = $"选择关联程序失败：{ex.Message}";
            }
        }

        /// <summary>清除可选关联程序，只修改编辑草稿。</summary>
        private void ExecuteClearExecutableCommand()
        {
            ExecutablePath = string.Empty;
        }

        /// <summary>选择包含文件，将校验通过的相对路径加入草稿。</summary>
        private void ExecuteAddIncludedFilesCommand()
        {
            ChooseFilesForScope(IncludedFiles, "添加包含文件");
        }

        /// <summary>选择递归包含的目录，不枚举目录内容。</summary>
        private void ExecuteAddIncludedDirectoryCommand()
        {
            ChooseDirectoryForScope(IncludedDirectories, "添加包含目录");
        }

        /// <summary>将根目录作为点号规则加入包含目录，不扫描其内容。</summary>
        private void ExecuteIncludeRootCommand()
        {
            try
            {
                AddSelectedPaths(IncludedDirectories, new[] { RootDirectory }, true);
            }
            catch (Exception ex)
            {
                _logger.WriteLogError("加入软件根目录范围失败。", ex);
                StatusMessage = $"加入根目录失败：{ex.Message}";
            }
        }

        /// <summary>选择排除文件，将其相对路径加入草稿。</summary>
        private void ExecuteAddExcludedFilesCommand()
        {
            ChooseFilesForScope(ExcludedPaths, "添加排除文件");
        }

        /// <summary>选择排除目录，将其相对路径加入草稿。</summary>
        private void ExecuteAddExcludedDirectoryCommand()
        {
            ChooseDirectoryForScope(ExcludedPaths, "添加排除目录");
        }

        /// <summary>
        /// 在已有根目录下选择文件并校验相对路径；负责本次文件选择的异常记录与状态提示。
        /// </summary>
        /// <param name="target">待添加的包含文件或排除路径集合。</param>
        /// <param name="title">窗口标题和操作说明。</param>
        private void ChooseFilesForScope(ObservableCollection<string> target, string title)
        {
            if (string.IsNullOrWhiteSpace(RootDirectory))
            {
                StatusMessage = "请先选择软件根目录。";
                return;
            }

            try
            {
                string[] selected = _dialogs.ChooseFiles(title, RootDirectory, true, false);
                AddSelectedPaths(target, selected, false);
            }
            catch (Exception ex)
            {
                _logger.WriteLogError($"{title}失败。", ex);
                StatusMessage = $"{title}失败：{ex.Message}";
            }
        }

        /// <summary>
        /// 在已有根目录下选择目录并校验相对路径；不递归扫描，负责选择异常的日志与提示。
        /// </summary>
        /// <param name="target">待添加的包含目录或排除路径集合。</param>
        /// <param name="title">窗口标题和操作说明。</param>
        private void ChooseDirectoryForScope(ObservableCollection<string> target, string title)
        {
            if (string.IsNullOrWhiteSpace(RootDirectory))
            {
                StatusMessage = "请先选择软件根目录。";
                return;
            }

            try
            {
                string? selected = _dialogs.ChooseFolder(title, RootDirectory);
                if (selected == null)
                {
                    return;
                }

                AddSelectedPaths(target, new[] { selected }, true);
            }
            catch (Exception ex)
            {
                _logger.WriteLogError($"{title}失败。", ex);
                StatusMessage = $"{title}失败：{ex.Message}";
            }
        }

        /// <summary>
        /// 将一批选择转换为根目录内相对路径；整批通过校验后才添加，避免只保存部分选择。
        /// </summary>
        /// <param name="target">接收通过校验的规则集合。</param>
        /// <param name="selectedPaths">系统选择窗口返回的完整路径。</param>
        /// <param name="isDirectory">所选对象是否为目录。</param>
        private void AddSelectedPaths(ObservableCollection<string> target, IEnumerable<string> selectedPaths, bool isDirectory)
        {
            List<string> additions = new List<string>();
            foreach (string selected in selectedPaths)
            {
                ValidationResult result = _validator.TryGetRelativePath(RootDirectory, selected, isDirectory, out string relative);
                if (!result.IsValid)
                {
                    StatusMessage = result.Message;
                    return;
                }

                if (!target.Contains(relative, StringComparer.OrdinalIgnoreCase) && !additions.Contains(relative, StringComparer.OrdinalIgnoreCase))
                {
                    additions.Add(relative);
                }
            }

            foreach (string relative in additions)
            {
                target.Add(relative);
            }

            if (additions.Count > 0)
            {
                StatusMessage = $"已添加 {additions.Count} 条范围规则，尚未保存。";
            }
        }

        /// <summary>添加用户手输的排除规则；格式与范围约束在保存时由 Core 统一校验。</summary>
        private void ExecuteAddPatternCommand()
        {
            string pattern = NewPattern.Trim();
            if (pattern.Length == 0)
            {
                StatusMessage = "请输入排除规则，例如 *.log。";
                return;
            }

            if (ExcludedPatterns.Contains(pattern, StringComparer.OrdinalIgnoreCase))
            {
                StatusMessage = "该排除规则已经存在。";
                return;
            }

            ExcludedPatterns.Add(pattern);
            NewPattern = string.Empty;
            StatusMessage = "已添加排除规则，尚未保存。";
        }

        /// <summary>移除选中的包含文件规则，不删除源文件。</summary>
        private void ExecuteRemoveIncludedFileCommand()
        {
            if (SelectedIncludedFile != null)
            {
                IncludedFiles.Remove(SelectedIncludedFile);
            }
        }

        /// <summary>移除选中的包含目录规则，不删除源目录。</summary>
        private void ExecuteRemoveIncludedDirectoryCommand()
        {
            if (SelectedIncludedDirectory != null)
            {
                IncludedDirectories.Remove(SelectedIncludedDirectory);
            }
        }

        /// <summary>移除选中的排除路径规则，不修改源文件或目录。</summary>
        private void ExecuteRemoveExcludedPathCommand()
        {
            if (SelectedExcludedPath != null)
            {
                ExcludedPaths.Remove(SelectedExcludedPath);
            }
        }

        /// <summary>移除选中的手输排除规则。</summary>
        private void ExecuteRemoveExcludedPatternCommand()
        {
            if (SelectedExcludedPattern != null)
            {
                ExcludedPatterns.Remove(SelectedExcludedPattern);
            }
        }

        /// <summary>
        /// 生成独立候选档案并先校验再保存；预期失败保留窗口和输入，只有真实保存成功才请求关闭。
        /// </summary>
        private void ExecuteSaveCommand()
        {
            if (!string.IsNullOrWhiteSpace(NewPattern))
            {
                StatusMessage = "请先添加或清空正在输入的排除规则，再保存。";
                return;
            }

            try
            {
                SoftwareProfile candidate = new SoftwareProfile
                {
                    Id = _original.Id,
                    Name = Name.Trim(),
                    RootDirectory = RootDirectory,
                    ExecutablePath = string.IsNullOrEmpty(ExecutablePath) ? null : ExecutablePath,
                    Notes = string.IsNullOrEmpty(Notes) ? null : Notes,
                    Scope = new BackupScope
                    {
                        IncludedFiles = new List<string>(IncludedFiles),
                        IncludedDirectories = new List<string>(IncludedDirectories),
                        ExcludedPaths = new List<string>(ExcludedPaths),
                        ExcludedPatterns = new List<string>(ExcludedPatterns)
                    }
                };
                ValidationResult validation = _validator.Validate(candidate, _existingProfiles);
                if (!validation.IsValid)
                {
                    StatusMessage = validation.Message;
                    return;
                }

                ProfileSaveResult result = _saveProfile(candidate);
                if (!result.Success)
                {
                    StatusMessage = result.Message;
                    return;
                }

                _saved = true;
                RequestClose?.Invoke(true);
            }
            catch (Exception ex)
            {
                _logger.WriteLogError($"保存软件档案失败，档案名称：{Name}。", ex);
                StatusMessage = $"保存失败：{ex.Message}";
            }
        }

        /// <summary>请求取消编辑；窗口关闭事件统一检查未保存修改。</summary>
        private void ExecuteCancelCommand()
        {
            RequestClose?.Invoke(false);
        }

        /// <summary>
        /// 在取消或关闭窗口前比较原值；有未保存修改时请求确认，确认失败或界面异常时保留窗口。
        /// </summary>
        /// <returns>已保存、未修改或用户确认放弃修改时返回 true。</returns>
        public bool CanClose()
        {
            if (_saved)
            {
                return true;
            }

            bool identityUnchanged = Name == _original.Name && RootDirectory == _original.RootDirectory && ExecutablePath == (_original.ExecutablePath ?? string.Empty) && Notes == (_original.Notes ?? string.Empty);
            bool includedUnchanged = IncludedFiles.SequenceEqual(_original.Scope.IncludedFiles) && IncludedDirectories.SequenceEqual(_original.Scope.IncludedDirectories);
            bool excludedUnchanged = ExcludedPaths.SequenceEqual(_original.Scope.ExcludedPaths) && ExcludedPatterns.SequenceEqual(_original.Scope.ExcludedPatterns) && string.IsNullOrWhiteSpace(NewPattern);
            if (identityUnchanged && includedUnchanged && excludedUnchanged)
            {
                return true;
            }

            try
            {
                return _dialogs.Confirm("当前修改尚未保存，是否放弃修改并关闭？", "未保存的修改");
            }
            catch (Exception ex)
            {
                _logger.WriteLogError("确认放弃档案修改失败。", ex);
                StatusMessage = $"无法完成关闭确认：{ex.Message}";
                return false;
            }
        }
    }
}
