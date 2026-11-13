using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Restores;
using BackupSoftwareManagment.Core.Storage;
using BackupSoftwareManagment.Infrastructure.Dialogs;
using Prism.Commands;
using Prism.Mvvm;

namespace BackupSoftwareManagment.ViewModels
{
    /// <summary>协调备份、历史查看和恢复任务；每次只运行一个文件任务。</summary>
    public sealed class BackupWorkspaceViewModel : BindableBase
    {
        private readonly ScopeScanner _scanner;
        private readonly SnapshotService _snapshots;
        private readonly BackupLibraryValidator _libraryValidator;
        private readonly BackupSettingsStore _settingsStore;
        private readonly RestorePlanner _restorePlanner;
        private readonly RestoreService _restoreService;
        private readonly IUserDialogs _dialogs;
        private readonly IApplicationLogger _logger;
        private IReadOnlyList<SoftwareProfile> _profiles = Array.Empty<SoftwareProfile>();
        private SoftwareProfile? _profile;
        private ScopeScanResult? _preview;
        private RestorePlan? _restorePlan;
        private CancellationTokenSource? _cancellation;
        private string _libraryDirectory = string.Empty;
        private string _settingsRevision = string.Empty;
        private string _message = "请选择软件档案和备份库，再预览实际范围。";
        private string _notes = string.Empty;
        private bool _settingsAvailable;
        private bool _catalogAvailable;
        private bool _isBusy;
        private bool _canCancelTask;
        private bool _hasPendingRestore;
        private bool _canResolvePendingRestore;
        private string _pendingRestoreMessage = string.Empty;
        private SnapshotHistoryEntry? _selectedHistory;
        private DelegateCommand? _ChooseLibraryCommand;
        private DelegateCommand? _ReloadLibraryCommand;
        private DelegateCommand? _PreviewCommand;
        private DelegateCommand? _CreateBackupCommand;
        private DelegateCommand? _LoadHistoryCommand;
        private DelegateCommand? _VerifyCommand;
        private DelegateCommand? _CancelCommand;
        private DelegateCommand? _PreviewRestoreCommand;
        private DelegateCommand? _RestoreCommand;
        private DelegateCommand? _RollbackPendingCommand;
        private DelegateCommand? _UndoRestoreCommand;
        private DelegateCommand? _RefreshPendingCommand;
        private DelegateCommand? _OpenHistoryFilesCommand;

        /// <summary>组合备份操作依赖并读取工具设置；设置失败只禁用文件任务，不影响主窗口启动。</summary>
        /// <param name="scanner">真实范围扫描。</param>
        /// <param name="snapshots">快照创建与只读检查。</param>
        /// <param name="libraryValidator">备份库位置校验。</param>
        /// <param name="settingsStore">库位置的持久化存储。</param>
        /// <param name="restorePlanner">历史恢复预览与差异计划。</param>
        /// <param name="restoreService">恢复事务和中断处理。</param>
        /// <param name="dialogs">选择目录和确认窗口。</param>
        /// <param name="logger">操作日志入口。</param>
        public BackupWorkspaceViewModel(ScopeScanner scanner, SnapshotService snapshots, BackupLibraryValidator libraryValidator, BackupSettingsStore settingsStore, RestorePlanner restorePlanner, RestoreService restoreService, IUserDialogs dialogs, IApplicationLogger logger)
        {
            _scanner = scanner;
            _snapshots = snapshots;
            _libraryValidator = libraryValidator;
            _settingsStore = settingsStore;
            _restorePlanner = restorePlanner;
            _restoreService = restoreService;
            _dialogs = dialogs;
            _logger = logger;
            ExecuteReloadLibraryCommand();
            RefreshPendingRestore();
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
                    RaisePropertyChanged(nameof(CanModifyProfiles));
                    RefreshCommands();
                }
            }
        }
        /// <summary>获取当前是否允许改变软件或库位置。</summary>
        public bool CanChangeContext => !IsBusy;
        /// <summary>获取是否允许修改档案；未完成恢复需要保留其档案上下文。</summary>
        public bool CanModifyProfiles => !IsBusy && !_hasPendingRestore;
        /// <summary>获取未完成恢复的状态及处理提示。</summary>
        public string PendingRestoreMessage { get => _pendingRestoreMessage; private set => SetProperty(ref _pendingRestoreMessage, value); }
        /// <summary>获取历史恢复预览的逐项差异。</summary>
        public ObservableCollection<RestorePlanEntry> RestoreEntries { get; } = new ObservableCollection<RestorePlanEntry>();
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
                    RaisePropertyChanged(nameof(SelectedHistoryIdentity));
                    RaisePropertyChanged(nameof(SelectedHistoryInfo));
                    ClearRestorePlan();
                    RefreshCommands();
                }
            }
        }
        /// <summary>获取当前选中备份的时间和唯一标识；无选择或清单损坏时明确提示。</summary>
        public string SelectedHistoryIdentity
        {
            get
            {
                SnapshotHistoryEntry? selected = SelectedHistory;
                if (selected == null)
                {
                    return "尚未选择备份，请先在“备份历史”中选择。";
                }
                string id = selected.SnapshotId == Guid.Empty ? "无法识别" : selected.SnapshotId.ToString("N");
                if (selected.Manifest == null)
                {
                    return $"已选中损坏的备份记录（不可恢复）  |  备份 ID：{id}";
                }
                return $"备份时间：{selected.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}（本地） / {selected.CreatedUtc:yyyy-MM-dd HH:mm:ss}（UTC）  |  备份 ID：{id}";
            }
        }
        /// <summary>获取选中备份的备注、文件数和检查状态，未选择时提示默认行为。</summary>
        public string SelectedHistoryInfo
        {
            get
            {
                SnapshotHistoryEntry? selected = SelectedHistory;
                if (selected == null)
                {
                    return "加载历史后默认选中第一条，可点击其他记录切换。";
                }
                if (selected.Manifest == null)
                {
                    return "状态：" + selected.Status;
                }
                string notes = string.IsNullOrWhiteSpace(selected.Notes) ? "无备注" : string.Join(" ", selected.Notes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                return $"备注：{notes}  |  文件：{selected.FileCount} 个  |  状态：{selected.Status}";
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
        /// <summary>获取检查历史快照并生成恢复差异的命令。</summary>
        public DelegateCommand PreviewRestoreCommand => _PreviewRestoreCommand ?? (_PreviewRestoreCommand = new DelegateCommand(ExecutePreviewRestoreCommand, CanPreviewRestore));
        /// <summary>获取按确认的计划恢复的命令。</summary>
        public DelegateCommand RestoreCommand => _RestoreCommand ?? (_RestoreCommand = new DelegateCommand(ExecuteRestoreCommand, CanRestore));
        /// <summary>获取处理未完成恢复并还原的命令。</summary>
        public DelegateCommand RollbackPendingCommand => _RollbackPendingCommand ?? (_RollbackPendingCommand = new DelegateCommand(ExecuteRollbackPendingCommand, CanRollbackPending));
        /// <summary>获取撤销最近一次恢复的命令。</summary>
        public DelegateCommand UndoRestoreCommand => _UndoRestoreCommand ?? (_UndoRestoreCommand = new DelegateCommand(ExecuteUndoRestoreCommand, CanUndoRestore));
        /// <summary>获取重新检查待处理恢复的命令。</summary>
        public DelegateCommand RefreshPendingCommand => _RefreshPendingCommand ?? (_RefreshPendingCommand = new DelegateCommand(ExecuteRefreshPendingCommand, CanRefreshPending));
        /// <summary>获取校验后打开所选历史文件目录的命令。</summary>
        public DelegateCommand OpenHistoryFilesCommand => _OpenHistoryFilesCommand ?? (_OpenHistoryFilesCommand = new DelegateCommand(ExecuteOpenHistoryFilesCommand, CanVerify));

        /// <summary>同步主列表的已保存档案，切换后丢弃过期预览，不修改档案对象。</summary>
        /// <param name="profile">当前选中档案，可以为空。</param>
        /// <param name="profiles">当前完整档案，用于库与软件目录隔离。</param>
        public void SetContext(SoftwareProfile? profile, IReadOnlyList<SoftwareProfile> profiles)
        {
            _profile = profile;
            _profiles = profiles;
            ClearPreviewAndHistory();
            RaisePropertyChanged(nameof(HistoryDetails));
            RefreshPendingRestore();
            RefreshCommands();
        }

        /// <summary>同步档案加载状态；读取失败时禁止基于不可靠档案开始扫描或备份。</summary>
        /// <param name="available">档案存储已成功读取时为 true。</param>
        public void SetCatalogAvailability(bool available)
        {
            _catalogAvailable = available;
            RefreshPendingRestore();
            RefreshCommands();
        }

        /// <summary>判定未运行任务且无未完成恢复时能否重新加载库设置。</summary>
        /// <returns>任务空闲且没有待处理恢复时为 true。</returns>
        private bool CanChangeLibrary()
        {
            return !IsBusy && !_hasPendingRestore;
        }
        /// <summary>判定设置有效且空闲时能否选择库，避免覆盖损坏设置。</summary>
        /// <returns>允许保存新库位置时为 true。</returns>
        private bool CanChooseLibrary()
        {
            return CanChangeLibrary() && _settingsAvailable;
        }
        /// <summary>判断是否可以重新检查待处理恢复状态。</summary>
        /// <returns>没有正在运行的文件任务时为 true。</returns>
        private bool CanRefreshPending()
        {
            return !IsBusy;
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
            return CanPreview() && !_hasPendingRestore && _preview != null && _preview.CanBackup;
        }
        /// <summary>判断是否可对所选历史生成恢复预览。</summary>
        /// <returns>档案及历史有效、没有待处理恢复且空闲时为 true。</returns>
        private bool CanPreviewRestore()
        {
            return CanVerify() && _catalogAvailable && !_hasPendingRestore;
        }
        /// <summary>判断是否有可执行的恢复预览。</summary>
        /// <returns>已选历史和当前计划一致且允许恢复时为 true。</returns>
        private bool CanRestore()
        {
            return CanPreviewRestore() && _restorePlan != null && _restorePlan.CanRestore;
        }
        /// <summary>判断是否允许处理未完成恢复。</summary>
        /// <returns>空闲、档案可用且存在待处理恢复时为 true。</returns>
        private bool CanRollbackPending()
        {
            return !IsBusy && _catalogAvailable && _hasPendingRestore && _canResolvePendingRestore;
        }
        /// <summary>判断是否允许请求撤销最近一次恢复；实际冲突由核心服务检查。</summary>
        /// <returns>当前档案和备份库可用且没有未完成恢复时为 true。</returns>
        private bool CanUndoRestore()
        {
            return CanReadHistory() && _catalogAvailable && !_hasPendingRestore;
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
                RefreshPendingRestore();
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
                RefreshPendingRestore();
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
                RaisePropertyChanged(nameof(SelectedHistoryInfo));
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

        /// <summary>重新校验快照后打开其文件目录，供用户查看实际备份文件。</summary>
        private async void ExecuteOpenHistoryFilesCommand()
        {
            SnapshotHistoryEntry selected = SelectedHistory!;
            try
            {
                BeginTask("正在校验历史文件，完成后打开文件夹……");
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                BackupResult result = await Task.Run(() => _snapshots.Verify(LibraryDirectory, selected.ProfileId, selected.SnapshotId, token, progress));
                if (!result.Success)
                {
                    Message = "历史完整性检查未通过，未打开文件夹：" + result.Message;
                    _logger.WriteLogWarn($"查看历史文件前校验失败：{selected.SnapshotDirectory}；{result.Message}");
                    return;
                }
                string payload = Path.Combine(result.SnapshotDirectory!, "payload");
                Process.Start(new ProcessStartInfo { FileName = payload, UseShellExecute = true });
                Message = "已请求打开历史文件夹；请勿修改其中的备份文件。";
                _logger.WriteLogInfo($"查看历史文件：{payload}");
            }
            catch (OperationCanceledException)
            {
                Message = "历史文件校验已取消，未打开文件夹。";
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"打开历史文件夹失败：{selected.SnapshotDirectory}", exception);
                Message = "无法打开历史文件夹：" + exception.Message;
            }
            finally
            {
                EndTask();
            }
        }

        /// <summary>重新校验所选快照并只读计算目标的逐文件恢复差异。</summary>
        private async void ExecutePreviewRestoreCommand()
        {
            SoftwareProfile profile = _profile!;
            SnapshotHistoryEntry history = SelectedHistory!;
            try
            {
                BeginTask("正在校验历史文件并计算恢复范围……");
                ClearRestorePlan();
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                RestorePlan plan = await Task.Run(() => _restorePlanner.Prepare(LibraryDirectory, profile, _profiles, history.SnapshotId, token, progress));
                _restorePlan = plan;
                foreach (RestorePlanEntry entry in plan.Entries)
                {
                    RestoreEntries.Add(entry);
                }
                Message = plan.Message;
                _logger.WriteLogInfo($"恢复预览：{profile.Name}；快照：{history.SnapshotId}；{plan.Message}");
            }
            catch (OperationCanceledException)
            {
                Message = "恢复预览已取消，目标文件未修改。";
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"恢复预览失败：{history.SnapshotDirectory}", exception);
                Message = "恢复预览未完成：" + exception.Message;
            }
            finally
            {
                EndTask();
            }
        }

        /// <summary>确认来源、目标和生产记录后执行计划，并按结果刷新待处理状态。</summary>
        private async void ExecuteRestoreCommand()
        {
            RestorePlan plan = _restorePlan!;
            SoftwareProfile profile = _profile!;
            SnapshotHistoryEntry history = SelectedHistory!;
            int replace = 0;
            int add = 0;
            int remove = 0;
            int removeDirectories = 0;
            foreach (RestorePlanEntry entry in plan.Entries)
            {
                switch (entry.Action)
                {
                    case RestoreAction.Replace: replace++; break;
                    case RestoreAction.Add: add++; break;
                    case RestoreAction.Remove: remove++; break;
                    case RestoreAction.RemoveDirectory: removeDirectories++; break;
                }
            }
            string question = $"软件：{profile.Name}\n目标：{plan.RootDirectory}\n备份时间（UTC）：{history.CreatedUtc:yyyy-MM-dd HH:mm:ss}\n备份 ID：{history.SnapshotId:N}\n备注：{history.Notes}\n\n覆盖 {replace} 个，补回 {add} 个，移出 {remove} 个文件；移除 {removeDirectories} 个空目录。请先退出被管理软件，并核对生产记录已排除。\n\n确认创建恢复前快照并开始恢复？";
            if (!_dialogs.Confirm(question, "确认恢复历史备份"))
            {
                return;
            }
            try
            {
                BeginTask("正在检查恢复条件并创建恢复前快照……");
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                RestoreResult result = await Task.Run(() => _restoreService.Execute(LibraryDirectory, profile, _profiles, plan, token, progress));
                ClearRestorePlan();
                Message = result.Message;
                if (result.Success)
                {
                    _logger.WriteLogModify($"恢复完成：{profile.Name}；快照：{history.SnapshotId}；操作目录：{result.OperationDirectory}");
                }
                else
                {
                    _logger.WriteLogWarn($"恢复未完成：{result.Message}；操作目录：{result.OperationDirectory}");
                }
            }
            catch (Exception exception)
            {
                ClearRestorePlan();
                _logger.WriteLogError($"恢复处理异常：{profile.RootDirectory}", exception);
                Message = "恢复处理异常，请检查待处理状态和日志：" + exception.Message;
            }
            finally
            {
                RefreshPendingRestore();
                EndTask();
            }
        }

        /// <summary>由用户确认后恢复未完成事务的操作前状态；还原期间不提供取消。</summary>
        private async void ExecuteRollbackPendingCommand()
        {
            if (!_dialogs.Confirm($"{PendingRestoreMessage}\n\n请先退出被管理软件。工具将根据事务状态处理：中断的恢复尝试还原到操作前；已经结束的事务清除遗留标记。发现外部修改时将停止。确认继续？", "处理未完成恢复"))
            {
                return;
            }
            try
            {
                BeginTask("正在检查并还原未完成操作……", false);
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                RestoreResult result = await Task.Run(() => _restoreService.RollbackPending(_profiles, progress, LibraryDirectory.Length > 0 ? LibraryDirectory : null));
                Message = result.Message;
                _logger.WriteLogInfo($"处理未完成恢复：{result.Message}；操作目录：{result.OperationDirectory}");
            }
            catch (Exception exception)
            {
                _logger.WriteLogError("处理未完成恢复失败。", exception);
                Message = "未完成恢复仍需处理：" + exception.Message;
            }
            finally
            {
                RefreshPendingRestore();
                EndTask();
            }
        }

        /// <summary>确认后尝试撤销当前档案最近一次恢复，外部修改冲突由服务阻止。</summary>
        private async void ExecuteUndoRestoreCommand()
        {
            SoftwareProfile profile = _profile!;
            if (!_dialogs.Confirm($"将尝试撤销“{profile.Name}”最近一次恢复，目标目录：\n{profile.RootDirectory}\n\n请先退出被管理软件。若文件在恢复后发生变化，工具会停止并保留当前状态。确认继续？", "撤销最近恢复"))
            {
                return;
            }
            try
            {
                BeginTask("正在检查并撤销最近一次恢复……");
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                RestoreResult result = await Task.Run(() => _restoreService.UndoLast(LibraryDirectory, profile, _profiles, token, progress));
                ClearRestorePlan();
                Message = result.Message;
                _logger.WriteLogInfo($"撤销恢复：{profile.Name}；{result.Message}；操作目录：{result.OperationDirectory}");
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"撤销恢复失败：{profile.RootDirectory}", exception);
                Message = "撤销未完成，请检查待处理状态和日志：" + exception.Message;
            }
            finally
            {
                RefreshPendingRestore();
                EndTask();
            }
        }

        /// <summary>重新检查持久化的未完成恢复，失败时保持阻断并保留文件。</summary>
        private void RefreshPendingRestore()
        {
            try
            {
                PendingRestoreResult pending = _restoreService.GetPending(LibraryDirectory.Length > 0 ? LibraryDirectory : null, _profiles);
                _hasPendingRestore = pending.HasPending;
                _canResolvePendingRestore = pending.CanRollback;
                PendingRestoreMessage = pending.HasPending && pending.CanRollback ? $"{pending.Message}\n软件：{pending.ProfileName}\n目标：{pending.TargetDirectory}\n备份库：{pending.LibraryDirectory}\n事务：{pending.OperationId}" : pending.HasPending ? pending.Message : "当前没有待处理的恢复。";
            }
            catch (Exception exception)
            {
                _hasPendingRestore = true;
                _canResolvePendingRestore = false;
                PendingRestoreMessage = "无法确认恢复状态，文件修改已阻止：" + exception.Message;
                _logger.WriteLogError("检查待处理恢复失败。", exception);
            }
            RaisePropertyChanged(nameof(CanModifyProfiles));
            RefreshCommands();
        }

        /// <summary>手动重新读取待处理恢复状态。</summary>
        private void ExecuteRefreshPendingCommand()
        {
            RefreshPendingRestore();
            Message = PendingRestoreMessage;
        }

        /// <summary>清除与先前档案、历史或目标状态相关的过期恢复计划。</summary>
        private void ClearRestorePlan()
        {
            _restorePlan = null;
            RestoreEntries.Clear();
            _RestoreCommand?.RaiseCanExecuteChanged();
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
            if (IsBusy)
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
            ClearRestorePlan();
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
            _PreviewRestoreCommand?.RaiseCanExecuteChanged();
            _RestoreCommand?.RaiseCanExecuteChanged();
            _RollbackPendingCommand?.RaiseCanExecuteChanged();
            _UndoRestoreCommand?.RaiseCanExecuteChanged();
            _RefreshPendingCommand?.RaiseCanExecuteChanged();
            _OpenHistoryFilesCommand?.RaiseCanExecuteChanged();
        }
    }
}
