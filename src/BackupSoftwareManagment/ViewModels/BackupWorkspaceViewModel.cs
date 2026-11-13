using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Storage;
using BackupSoftwareManagment.Infrastructure.Dialogs;
using Prism.Commands;
using Prism.Mvvm;

namespace BackupSoftwareManagment.ViewModels
{
    /// <summary>协调只读预览、真实备份与历史完整性检查；每次只运行一个文件任务。</summary>
    public sealed class BackupWorkspaceViewModel : BindableBase
    {
        private readonly ScopeScanner _scanner;
        private readonly SnapshotService _snapshots;
        private readonly BackupLibraryValidator _libraryValidator;
        private readonly BackupSettingsStore _settingsStore;
        private readonly IUserDialogs _dialogs;
        private readonly IApplicationLogger _logger;
        private IReadOnlyList<SoftwareProfile> _profiles = Array.Empty<SoftwareProfile>();
        private SoftwareProfile? _profile;
        private ScopeScanResult? _preview;
        private CancellationTokenSource? _cancellation;
        private string _libraryDirectory = string.Empty;
        private string _settingsRevision = string.Empty;
        private string _message = "请选择软件档案和备份库，再预览实际范围。";
        private string _notes = string.Empty;
        private bool _settingsAvailable;
        private bool _catalogAvailable;
        private bool _isBusy;
        private bool _canCancelTask;
        private SnapshotHistoryEntry? _selectedHistory;
        private DelegateCommand? _ChooseLibraryCommand;
        private DelegateCommand? _ReloadLibraryCommand;
        private DelegateCommand? _PreviewCommand;
        private DelegateCommand? _CreateBackupCommand;
        private DelegateCommand? _LoadHistoryCommand;
        private DelegateCommand? _VerifyCommand;
        private DelegateCommand? _CancelCommand;

        /// <summary>组合备份操作依赖并读取工具设置；设置失败只禁用文件任务，不影响主窗口启动。</summary>
        /// <param name="scanner">真实范围扫描。</param>
        /// <param name="snapshots">快照创建与只读检查。</param>
        /// <param name="libraryValidator">备份库位置校验。</param>
        /// <param name="settingsStore">库位置的持久化存储。</param>
        /// <param name="dialogs">选择目录和确认窗口。</param>
        /// <param name="logger">操作日志入口。</param>
        public BackupWorkspaceViewModel(ScopeScanner scanner, SnapshotService snapshots, BackupLibraryValidator libraryValidator, BackupSettingsStore settingsStore, IUserDialogs dialogs, IApplicationLogger logger)
        {
            _scanner = scanner;
            _snapshots = snapshots;
            _libraryValidator = libraryValidator;
            _settingsStore = settingsStore;
            _dialogs = dialogs;
            _logger = logger;
            ExecuteReloadLibraryCommand();
        }

        /// <summary>获取已保存的备份库位置。</summary>
        public string LibraryDirectory { get => _libraryDirectory; private set => SetProperty(ref _libraryDirectory, value); }
        /// <summary>获取最近结果、失败原因或当前进度。</summary>
        public string Message { get => _message; private set => SetProperty(ref _message, value); }
        /// <summary>获取或设置新备份备注。</summary>
        public string Notes { get => _notes; set => SetProperty(ref _notes, value); }
        /// <summary>获取任务是否运行；主窗口据此禁用档案变更和选择。</summary>
        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    RaisePropertyChanged(nameof(CanChangeContext));
                    RefreshCommands();
                }
            }
        }
        /// <summary>获取当前是否允许改变软件或库位置。</summary>
        public bool CanChangeContext => !IsBusy;
        /// <summary>获取实际范围条目；目录排除不会展开其子树。</summary>
        public ObservableCollection<ScopeEntry> PreviewEntries { get; } = new ObservableCollection<ScopeEntry>();
        /// <summary>获取独立清单构建的只读历史列表。</summary>
        public ObservableCollection<SnapshotHistoryEntry> History { get; } = new ObservableCollection<SnapshotHistoryEntry>();
        /// <summary>获取或设置当前查看的快照。</summary>
        public SnapshotHistoryEntry? SelectedHistory
        {
            get => _selectedHistory;
            set
            {
                if (SetProperty(ref _selectedHistory, value))
                {
                    RaisePropertyChanged(nameof(HistoryDetails));
                    _VerifyCommand?.RaiseCanExecuteChanged();
                }
            }
        }
        /// <summary>获取所选快照的冻结范围及其与当前档案的文本差异说明。</summary>
        public string HistoryDetails
        {
            get
            {
                SnapshotManifest? manifest = SelectedHistory?.Manifest;
                if (manifest == null)
                {
                    return "选择有效历史可查看备份时的来源和冻结范围。";
                }
                string comparison = "当前没有可比较的档案。";
                if (_profile != null)
                {
                    BackupScope old = manifest.Scope;
                    BackupScope current = _profile.Scope;
                    bool same = string.Equals(manifest.SourceRoot, _profile.RootDirectory, StringComparison.OrdinalIgnoreCase) && old.IncludedFiles.SequenceEqual(current.IncludedFiles, StringComparer.OrdinalIgnoreCase) && old.IncludedDirectories.SequenceEqual(current.IncludedDirectories, StringComparer.OrdinalIgnoreCase) && old.ExcludedPaths.SequenceEqual(current.ExcludedPaths, StringComparer.OrdinalIgnoreCase) && old.ExcludedPatterns.SequenceEqual(current.ExcludedPatterns, StringComparer.OrdinalIgnoreCase);
                    comparison = same ? "来源目录及范围规则与当前档案相同。" : "来源目录或范围规则与当前档案不同；历史仍保留备份时的规则。";
                }
                return $"来源：{manifest.SourceRoot}\n程序版本：{manifest.ExecutableVersion ?? "未关联"}\n{comparison}\n包含文件：{string.Join("；", manifest.Scope.IncludedFiles)}\n包含目录：{string.Join("；", manifest.Scope.IncludedDirectories)}\n排除路径：{string.Join("；", manifest.Scope.ExcludedPaths)}\n排除规则：{string.Join("；", manifest.Scope.ExcludedPatterns)}\n备注：{SelectedHistory!.Notes}";
            }
        }

        /// <summary>获取选择并保存库位置的命令。</summary>
        public DelegateCommand ChooseLibraryCommand => _ChooseLibraryCommand ?? (_ChooseLibraryCommand = new DelegateCommand(ExecuteChooseLibraryCommand, CanChooseLibrary));
        /// <summary>获取重新读取库设置的命令。</summary>
        public DelegateCommand ReloadLibraryCommand => _ReloadLibraryCommand ?? (_ReloadLibraryCommand = new DelegateCommand(ExecuteReloadLibraryCommand, CanChangeLibrary));
        /// <summary>获取扫描实际范围的命令。</summary>
        public DelegateCommand PreviewCommand => _PreviewCommand ?? (_PreviewCommand = new DelegateCommand(ExecutePreviewCommand, CanPreview));
        /// <summary>获取按当前预览创建备份的命令。</summary>
        public DelegateCommand CreateBackupCommand => _CreateBackupCommand ?? (_CreateBackupCommand = new DelegateCommand(ExecuteCreateBackupCommand, CanCreateBackup));
        /// <summary>获取重新读取历史的命令。</summary>
        public DelegateCommand LoadHistoryCommand => _LoadHistoryCommand ?? (_LoadHistoryCommand = new DelegateCommand(ExecuteLoadHistoryCommand, CanReadHistory));
        /// <summary>获取完整性检查命令，不更改人工验证状态。</summary>
        public DelegateCommand VerifyCommand => _VerifyCommand ?? (_VerifyCommand = new DelegateCommand(ExecuteVerifyCommand, CanVerify));
        /// <summary>获取请求取消当前文件任务的命令。</summary>
        public DelegateCommand CancelCommand => _CancelCommand ?? (_CancelCommand = new DelegateCommand(ExecuteCancelCommand, CanCancel));

        /// <summary>同步主列表的已保存档案，切换后丢弃过期预览，不修改档案对象。</summary>
        /// <param name="profile">当前选中档案，可以为空。</param>
        /// <param name="profiles">当前完整档案，用于库与软件目录隔离。</param>
        public void SetContext(SoftwareProfile? profile, IReadOnlyList<SoftwareProfile> profiles)
        {
            _profile = profile;
            _profiles = profiles;
            ClearPreviewAndHistory();
            RaisePropertyChanged(nameof(HistoryDetails));
            RefreshCommands();
        }

        /// <summary>同步档案加载状态；读取失败时禁止基于不可靠档案开始扫描或备份。</summary>
        /// <param name="available">档案存储已成功读取时为 true。</param>
        public void SetCatalogAvailability(bool available)
        {
            _catalogAvailable = available;
            RefreshCommands();
        }

        /// <summary>判定未运行任务时能否重新加载库设置。</summary>
        /// <returns>任务空闲时为 true。</returns>
        private bool CanChangeLibrary()
        {
            return !IsBusy;
        }
        /// <summary>判定设置有效且空闲时能否选择库，避免覆盖损坏设置。</summary>
        /// <returns>允许保存新库位置时为 true。</returns>
        private bool CanChooseLibrary()
        {
            return !IsBusy && _settingsAvailable;
        }
        /// <summary>判定是否具备扫描所需的档案和库。</summary>
        /// <returns>上下文完整且空闲时为 true。</returns>
        private bool CanPreview()
        {
            return CanReadHistory() && _catalogAvailable;
        }
        /// <summary>判定所选历史所属软件及库是否可读取。</summary>
        /// <returns>设置可用、档案已选中且空闲时为 true。</returns>
        private bool CanReadHistory()
        {
            return !IsBusy && _settingsAvailable && _profile != null && LibraryDirectory.Length > 0;
        }
        /// <summary>判定是否有完整且未阻断的预览。</summary>
        /// <returns>可以基于当前预览发起备份时为 true。</returns>
        private bool CanCreateBackup()
        {
            return CanPreview() && _preview != null && _preview.CanBackup;
        }
        /// <summary>判定是否可以检查所选有效历史。</summary>
        /// <returns>空闲且所选历史有有效清单时为 true。</returns>
        private bool CanVerify()
        {
            return CanReadHistory() && SelectedHistory?.Manifest != null;
        }
        /// <summary>判定是否有尚未收到取消请求的任务。</summary>
        /// <returns>运行中且尚未取消时为 true。</returns>
        private bool CanCancel()
        {
            return IsBusy && _canCancelTask && _cancellation != null && !_cancellation.IsCancellationRequested;
        }

        /// <summary>重新读取设置；格式或权限错误保留文件并停用新备份，不阻止档案管理。</summary>
        private void ExecuteReloadLibraryCommand()
        {
            try
            {
                BackupSettingsResult result = _settingsStore.Load();
                _settingsAvailable = result.Success;
                if (!result.Success)
                {
                    Message = result.Message;
                    _logger.WriteLogWarn(result.Message);
                }
                else
                {
                    LibraryDirectory = result.LibraryDirectory;
                    _settingsRevision = result.Revision;
                    Message = LibraryDirectory.Length == 0 ? "请先选择本机备份库目录。" : "备份库设置已加载，请预览范围或加载历史。";
                }
                ClearPreviewAndHistory();
            }
            catch (Exception exception)
            {
                _settingsAvailable = false;
                _logger.WriteLogError("读取备份库设置失败。", exception);
                Message = "无法读取备份库设置：" + exception.Message;
            }
            RefreshCommands();
        }

        /// <summary>选择本机库，校验与全部软件和工具数据的隔离后才保存新设置。</summary>
        private void ExecuteChooseLibraryCommand()
        {
            try
            {
                string? selected = _dialogs.ChooseFolder("选择备份库目录", LibraryDirectory);
                if (selected == null)
                {
                    return;
                }
                ValidationResult validation = _libraryValidator.Validate(selected, _profiles, out string normalized);
                if (!validation.IsValid)
                {
                    Message = validation.Message;
                    return;
                }
                BackupSettingsResult result = _settingsStore.Save(normalized, _settingsRevision);
                if (!result.Success)
                {
                    Message = result.Message;
                    return;
                }
                LibraryDirectory = result.LibraryDirectory;
                _settingsRevision = result.Revision;
                ClearPreviewAndHistory();
                RefreshCommands();
                Message = "备份库已保存；切换库不会移动原库中的备份。";
                _logger.WriteLogModify($"选择备份库：{LibraryDirectory}");
            }
            catch (Exception exception)
            {
                _logger.WriteLogError("保存备份库位置失败。", exception);
                Message = "备份库未更改：" + exception.Message;
            }
        }

        /// <summary>后台扫描当前档案；完成后在界面线程更新实际范围及阻断说明。</summary>
        private async void ExecutePreviewCommand()
        {
            SoftwareProfile profile = _profile!;
            IReadOnlyList<SoftwareProfile> profiles = _profiles;
            try
            {
                BeginTask("正在检查备份库和扫描范围……");
                _preview = null;
                PreviewEntries.Clear();
                ValidationResult validation = _libraryValidator.Validate(LibraryDirectory, profiles, out _);
                if (!validation.IsValid)
                {
                    Message = validation.Message;
                    return;
                }
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                ScopeScanResult result = await Task.Run(() => _scanner.Scan(profile, profiles, token, progress));
                _preview = result;
                foreach (ScopeEntry entry in result.Entries)
                {
                    PreviewEntries.Add(entry);
                }
                Message = $"{result.Message} 文件 {result.FileCount} 个，合计 {result.TotalBytes:N0} 字节。";
                _logger.WriteLogInfo($"范围预览：{profile.Name}；{Message}");
            }
            catch (OperationCanceledException)
            {
                Message = "范围扫描已取消。";
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"扫描范围失败：{profile.RootDirectory}", exception);
                Message = "扫描未完成：" + exception.Message;
            }
            finally
            {
                EndTask();
            }
        }

        /// <summary>确认已保存参数并退出软件后创建真实快照；取消或失败不报告成功。</summary>
        private async void ExecuteCreateBackupCommand()
        {
            if (!_dialogs.Confirm("请先在被管理软件中保存参数并退出软件。\n\n本工具只备份已经落盘的文件，不判断设备是否停机。确认开始备份？", "创建备份"))
            {
                return;
            }
            ScopeScanResult preview = _preview!;
            try
            {
                BeginTask("正在重新检查源文件并创建备份……");
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                string library = LibraryDirectory;
                string notes = Notes;
                string version = typeof(BackupWorkspaceViewModel).Assembly.GetName().Version!.ToString();
                BackupResult result = await Task.Run(() => _snapshots.Create(library, preview, _profiles, notes, version, token, progress));
                _preview = null;
                Message = result.Message;
                if (result.Success)
                {
                    _logger.WriteLogModify($"创建备份成功：{result.SnapshotDirectory}");
                    _canCancelTask = false;
                    _CancelCommand?.RaiseCanExecuteChanged();
                    try
                    {
                        SnapshotHistoryResult history = await Task.Run(() => _snapshots.LoadHistory(library, preview.Profile.Id));
                        ApplyHistory(history);
                        if (!history.Success)
                        {
                            Message = result.Message + "\n历史刷新失败：" + history.Message;
                        }
                    }
                    catch (Exception historyException)
                    {
                        _logger.WriteLogError($"备份已完成但历史刷新失败：{library}", historyException);
                        Message = result.Message + "\n备份已保留，但历史刷新失败：" + historyException.Message;
                    }
                }
                else
                {
                    _logger.WriteLogWarn($"创建备份未完成：{result.Message}；保留位置：{result.SnapshotDirectory}");
                }
            }
            catch (OperationCanceledException)
            {
                _preview = null;
                Message = "备份已取消，未完成文件保留在备份库 staging 中，不进入正常历史。";
                _logger.WriteLogInfo(Message);
            }
            catch (Exception exception)
            {
                _preview = null;
                _logger.WriteLogError($"创建备份失败：{preview.Profile.RootDirectory}", exception);
                Message = "备份未完成，暂存文件保留：" + exception.Message;
            }
            finally
            {
                EndTask();
            }
        }

        /// <summary>后台读取所选档案的独立历史清单，不读取或修改源软件。</summary>
        private async void ExecuteLoadHistoryCommand()
        {
            Guid profileId = _profile!.Id;
            string library = LibraryDirectory;
            try
            {
                BeginTask("正在加载备份历史……", false);
                SnapshotHistoryResult result = await Task.Run(() => _snapshots.LoadHistory(library, profileId));
                ApplyHistory(result);
                Message = result.Message;
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"加载备份历史失败：{library}", exception);
                Message = "历史读取未完成：" + exception.Message;
            }
            finally
            {
                EndTask();
            }
        }

        /// <summary>后台核对快照文件及清单，不修改备注、保护或现场验证标记。</summary>
        private async void ExecuteVerifyCommand()
        {
            SnapshotHistoryEntry selected = SelectedHistory!;
            try
            {
                BeginTask("正在检查备份完整性……");
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                BackupResult result = await Task.Run(() => _snapshots.Verify(LibraryDirectory, selected.ProfileId, selected.SnapshotId, token, progress));
                int index = History.IndexOf(selected);
                History.RemoveAt(index);
                selected.Status = result.Success ? "本次完整性检查通过；现场可用性尚未验证。" : "本次完整性检查失败：" + result.Message;
                History.Insert(index, selected);
                SelectedHistory = selected;
                Message = result.Message;
                if (result.Success)
                {
                    _logger.WriteLogInfo($"备份完整性检查通过：{selected.SnapshotDirectory}");
                }
                else
                {
                    _logger.WriteLogWarn($"备份完整性检查失败：{selected.SnapshotDirectory}；{result.Message}");
                }
            }
            catch (OperationCanceledException)
            {
                Message = "完整性检查已取消，未更改快照。";
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"完整性检查未完成：{selected.SnapshotDirectory}", exception);
                Message = "完整性检查未完成：" + exception.Message;
            }
            finally
            {
                EndTask();
            }
        }

        /// <summary>请求核心流程在安全的文件边界结束任务，不终止线程或删除暂存。</summary>
        private void ExecuteCancelCommand()
        {
            _cancellation!.Cancel();
            Message = "已请求取消，正在等待当前步骤结束……";
            _CancelCommand?.RaiseCanExecuteChanged();
        }

        /// <summary>在界面线程建立单任务取消源，并禁用上下文修改。</summary>
        /// <param name="message">任务开始说明。</param>
        /// <param name="canCancel">核心操作支持取消时为 true；短时历史枚举不显示取消入口。</param>
        private void BeginTask(string message, bool canCancel = true)
        {
            _cancellation = new CancellationTokenSource();
            _canCancelTask = canCancel;
            IsBusy = true;
            Message = message;
        }

        /// <summary>任务完成后释放取消资源，并恢复命令可用性。</summary>
        private void EndTask()
        {
            _cancellation!.Dispose();
            _cancellation = null;
            IsBusy = false;
        }

        /// <summary>通过创建在 UI 线程的 Progress 接收核心进度。</summary>
        /// <param name="progress">当前步骤及文件数量。</param>
        private void OnProgress(BackupProgress progress)
        {
            if (IsBusy && _canCancelTask)
            {
                Message = progress.TotalFiles > 0 ? $"{progress.Message}（{progress.CompletedFiles}/{progress.TotalFiles}）" : progress.Message;
            }
        }

        /// <summary>只在完整枚举成功后替换历史，读取失败保留已显示列表。</summary>
        /// <param name="result">历史枚举结果。</param>
        private void ApplyHistory(SnapshotHistoryResult result)
        {
            if (!result.Success)
            {
                Message = result.Message;
                return;
            }
            History.Clear();
            foreach (SnapshotHistoryEntry entry in result.Entries)
            {
                History.Add(entry);
            }
            SelectedHistory = History.Count > 0 ? History[0] : null;
        }

        /// <summary>更换档案或库后清空不再适用的预览和历史。</summary>
        private void ClearPreviewAndHistory()
        {
            _preview = null;
            PreviewEntries.Clear();
            History.Clear();
            SelectedHistory = null;
        }

        /// <summary>仅刷新已经实例化的命令。</summary>
        private void RefreshCommands()
        {
            _ChooseLibraryCommand?.RaiseCanExecuteChanged();
            _ReloadLibraryCommand?.RaiseCanExecuteChanged();
            _PreviewCommand?.RaiseCanExecuteChanged();
            _CreateBackupCommand?.RaiseCanExecuteChanged();
            _LoadHistoryCommand?.RaiseCanExecuteChanged();
            _VerifyCommand?.RaiseCanExecuteChanged();
            _CancelCommand?.RaiseCanExecuteChanged();
        }
    }
}
