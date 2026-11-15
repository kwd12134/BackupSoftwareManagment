using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Restores;
using BackupSoftwareManagment.Core.Storage;
using BackupSoftwareManagment.Infrastructure;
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
        private readonly WorkspaceCollection<SnapshotHistoryEntry> _history = new WorkspaceCollection<SnapshotHistoryEntry>();
        private readonly WorkspaceCollection<RestoreSelectionItemViewModel> _restoreSelectionItems = new WorkspaceCollection<RestoreSelectionItemViewModel>();
        private IReadOnlyList<SoftwareProfile> _profiles = Array.Empty<SoftwareProfile>();
        private SoftwareProfile? _profile;
        private ScopeScanResult? _preview;
        private RestorePlan? _restorePlan;
        private CancellationTokenSource? _cancellation;
        private string _libraryDirectory = string.Empty;
        private string _settingsRevision = string.Empty;
        private string _message = "请选择软件档案和备份库，再预览实际范围。";
        private string _restoreOutcome = string.Empty;
        private string _historyManagementMessage = string.Empty;
        private string _notes = string.Empty;
        private string _restorePathSearch = string.Empty;
        private string _normalizedRestorePathSearch = string.Empty;
        private bool _settingsAvailable;
        private bool _catalogAvailable;
        private bool _isBusy;
        private bool _canCancelTask;
        private bool _hasPendingRestore;
        private bool _canResolvePendingRestore;
        private bool _updatingRestoreSelection;
        private string _pendingRestoreMessage = string.Empty;
        private SnapshotHistoryEntry? _selectedHistory;
        private DelegateCommand? _ChooseLibraryCommand;
        private DelegateCommand? _ReloadLibraryCommand;
        private DelegateCommand? _PreviewCommand;
        private DelegateCommand? _CreateBackupCommand;
        private DelegateCommand? _LoadHistoryCommand;
        private DelegateCommand? _VerifyCommand;
        private DelegateCommand? _ProtectHistoryCommand;
        private DelegateCommand? _UnprotectHistoryCommand;
        private DelegateCommand? _DeleteHistoryCommand;
        private DelegateCommand? _CancelCommand;
        private DelegateCommand? _PreviewRestoreCommand;
        private DelegateCommand? _RestoreCommand;
        private DelegateCommand? _RollbackPendingCommand;
        private DelegateCommand? _UndoRestoreCommand;
        private DelegateCommand? _RefreshPendingCommand;
        private DelegateCommand? _OpenHistoryFilesCommand;
        private DelegateCommand? _SelectAllRestoreItemsCommand;
        private DelegateCommand? _ClearRestoreSelectionCommand;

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
            RestoreSelectionView = CollectionViewSource.GetDefaultView(RestoreSelectionItems);
            RestoreSelectionView.Filter = MatchesRestorePath;
            ExecuteReloadLibraryCommand();
            RefreshPendingRestore();
        }

        /// <summary>获取已保存的备份库位置。</summary>
        public string LibraryDirectory { get => _libraryDirectory; private set => SetProperty(ref _libraryDirectory, value); }
        /// <summary>获取最近结果、失败原因或当前进度。</summary>
        public string Message { get => _message; private set => SetProperty(ref _message, value); }
        /// <summary>获取本次运行中最近一次恢复、撤销或中断处理的结果及其对象。</summary>
        public string RestoreOutcome { get => _restoreOutcome; private set => SetProperty(ref _restoreOutcome, value); }
        /// <summary>获取当前档案最近一次历史保护或删除的结果。</summary>
        public string HistoryManagementMessage { get => _historyManagementMessage; private set => SetProperty(ref _historyManagementMessage, value); }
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
        /// <summary>获取所选历史中可供勾选的文件和目录。</summary>
        public ObservableCollection<RestoreSelectionItemViewModel> RestoreSelectionItems => _restoreSelectionItems;
        /// <summary>获取仅用于显示的历史文件筛选视图，不改变实际恢复范围。</summary>
        public ICollectionView RestoreSelectionView { get; }
        /// <summary>获取或设置历史相对路径的搜索文字，搜索不会改变勾选或恢复预览。</summary>
        public string RestorePathSearch
        {
            get => _restorePathSearch;
            set
            {
                if (UpdateRestorePathSearch(value))
                {
                    RestoreSelectionView.Refresh();
                }
            }
        }

        /// <summary>更新搜索文字及用于匹配的值；由调用方决定何时刷新文件视图。</summary>
        /// <param name="value">输入框中的搜索文字。</param>
        /// <returns>文字发生变化时为 true。</returns>
        private bool UpdateRestorePathSearch(string value)
        {
            if (_restorePathSearch == value)
            {
                return false;
            }
            _normalizedRestorePathSearch = value.Trim().Replace('/', '\\');
            return SetProperty(ref _restorePathSearch, value, nameof(RestorePathSearch));
        }

        /// <summary>使用已规范化的搜索文字筛选历史路径，比较时忽略大小写。</summary>
        /// <param name="value">历史文件或目录条目。</param>
        /// <returns>搜索为空或相对路径包含搜索文字时返回 true。</returns>
        private bool MatchesRestorePath(object value)
        {
            RestoreSelectionItemViewModel item = (RestoreSelectionItemViewModel)value;
            if (_normalizedRestorePathSearch.Length == 0 || item.RelativePath.Contains(_normalizedRestorePathSearch, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return item.RelativePath == "." && item.DisplayPath.Contains(_normalizedRestorePathSearch, StringComparison.OrdinalIgnoreCase);
        }
        /// <summary>获取用户明确勾选的恢复范围及包含的历史文件数量。</summary>
        public string RestoreSelectionSummary
        {
            get
            {
                int directories = 0;
                int files = 0;
                int includedFiles = 0;
                foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
                {
                    if (item.IsChecked && !item.IsDirectory)
                    {
                        includedFiles++;
                    }
                    if (!item.IsExplicitlySelected || item.IsCoveredByDirectory)
                    {
                        continue;
                    }
                    if (item.IsDirectory)
                    {
                        directories++;
                    }
                    else
                    {
                        files++;
                    }
                }
                return directories == 0 && files == 0 ? "尚未勾选恢复内容，请在“历史文件”中选择。" : $"已选择整目录 {directories} 个、单独文件 {files} 个，共包含历史文件 {includedFiles} 个。";
            }
        }
        /// <summary>获取实际范围条目；目录排除不会展开其子树。</summary>
        public ObservableCollection<ScopeEntry> PreviewEntries { get; } = new ObservableCollection<ScopeEntry>();
        /// <summary>获取独立清单构建的只读历史列表。</summary>
        public ObservableCollection<SnapshotHistoryEntry> History => _history;
        /// <summary>获取或设置当前查看的快照。</summary>
        public SnapshotHistoryEntry? SelectedHistory
        {
            get => _selectedHistory;
            set
            {
                if (SetProperty(ref _selectedHistory, value))
                {
                    UpdateRestorePathSearch(string.Empty);
                    RaisePropertyChanged(nameof(HistoryDetails));
                    RaisePropertyChanged(nameof(SelectedHistoryIdentity));
                    RaisePropertyChanged(nameof(SelectedHistoryInfo));
                    ClearRestorePlan();
                    LoadRestoreSelectionItems(value?.Manifest);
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
                return $"备份时间：{ChinaTimeConverter.ToChinaTime(selected.CreatedUtc):yyyy-MM-dd HH:mm:ss}（中国时间 UTC+8） / {selected.CreatedUtc:yyyy-MM-dd HH:mm:ss}（UTC）  |  备份 ID：{id}";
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
                string protection = selected.IsProtected == true ? "已保护" : selected.IsProtected == false ? "未保护" : "保护状态未知";
                return $"备注：{notes}  |  文件：{selected.FileCount} 个  |  {protection}  |  状态：{selected.Status}";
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
        /// <summary>获取将所选备份标为重要并保护的命令。</summary>
        public DelegateCommand ProtectHistoryCommand => _ProtectHistoryCommand ?? (_ProtectHistoryCommand = new DelegateCommand(ExecuteProtectHistoryCommand, CanProtectHistory));
        /// <summary>获取解除所选重要备份保护的命令。</summary>
        public DelegateCommand UnprotectHistoryCommand => _UnprotectHistoryCommand ?? (_UnprotectHistoryCommand = new DelegateCommand(ExecuteUnprotectHistoryCommand, CanUnprotectHistory));
        /// <summary>获取确认后删除所选未保护备份的命令。</summary>
        public DelegateCommand DeleteHistoryCommand => _DeleteHistoryCommand ?? (_DeleteHistoryCommand = new DelegateCommand(ExecuteDeleteHistoryCommand, CanDeleteHistory));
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
        /// <summary>获取显式选择全部历史文件和目录的命令。</summary>
        public DelegateCommand SelectAllRestoreItemsCommand => _SelectAllRestoreItemsCommand ?? (_SelectAllRestoreItemsCommand = new DelegateCommand(ExecuteSelectAllRestoreItemsCommand, CanChangeRestoreSelection));
        /// <summary>获取清空本次恢复勾选的命令。</summary>
        public DelegateCommand ClearRestoreSelectionCommand => _ClearRestoreSelectionCommand ?? (_ClearRestoreSelectionCommand = new DelegateCommand(ExecuteClearRestoreSelectionCommand, CanChangeRestoreSelection));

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
        /// <returns>档案及历史有效、已明确勾选且没有待处理恢复时为 true。</returns>
        private bool CanPreviewRestore()
        {
            return CanVerify() && _catalogAvailable && !_hasPendingRestore && HasRestoreSelection();
        }
        /// <summary>判断历史清单是否可供调整恢复勾选。</summary>
        /// <returns>空闲且有效历史包含可选条目时为 true。</returns>
        private bool CanChangeRestoreSelection()
        {
            return !IsBusy && SelectedHistory?.Manifest != null && RestoreSelectionItems.Count > 0;
        }
        /// <summary>判断是否有可执行的恢复预览。</summary>
        /// <returns>已选历史和当前计划一致、具有冻结选区且允许恢复时为 true。</returns>
        private bool CanRestore()
        {
            return CanPreviewRestore() && _restorePlan != null && _restorePlan.CanRestore && _restorePlan.Selection != null;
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
        /// <summary>判断是否允许保护有效且当前未保护的备份。</summary>
        /// <returns>上下文可靠、没有待处理恢复且保护状态为未保护时返回 true。</returns>
        private bool CanProtectHistory()
        {
            return CanVerify() && _catalogAvailable && !_hasPendingRestore && SelectedHistory!.IsProtected == false;
        }
        /// <summary>判断是否允许解除有效备份的重要保护。</summary>
        /// <returns>上下文可靠、没有待处理恢复且保护状态为已保护时返回 true。</returns>
        private bool CanUnprotectHistory()
        {
            return CanVerify() && _catalogAvailable && !_hasPendingRestore && SelectedHistory!.IsProtected == true;
        }
        /// <summary>判断是否允许请求删除所选未保护的有效备份，实际依赖和保护状态由核心再次校验。</summary>
        /// <returns>可以请求删除时返回 true。</returns>
        private bool CanDeleteHistory()
        {
            return CanProtectHistory();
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

        /// <summary>将所选备份标记为重要并请求核心服务持久化保护状态。</summary>
        private void ExecuteProtectHistoryCommand()
        {
            ExecuteSetHistoryProtection(true);
        }

        /// <summary>确认后解除所选重要备份保护，允许之后手动删除。</summary>
        private void ExecuteUnprotectHistoryCommand()
        {
            SnapshotHistoryEntry selected = SelectedHistory!;
            if (!_dialogs.Confirm($"{DescribeHistoryForManagement(selected)}\n\n解除后该备份可被手动删除。确认解除重要保护？", "解除重要保护"))
            {
                return;
            }
            ExecuteSetHistoryProtection(false);
        }

        /// <summary>更新选中备份保护状态，并重新读取历史以避免显示过期保护状态。</summary>
        /// <param name="protect">true 标记重要备份，false 解除保护。</param>
        private async void ExecuteSetHistoryProtection(bool protect)
        {
            SnapshotHistoryEntry selected = SelectedHistory!;
            string library = LibraryDirectory;
            IReadOnlyList<SoftwareProfile> profiles = _profiles;
            string operation = protect ? "标记重要备份" : "解除重要保护";
            try
            {
                BeginTask($"正在{operation}……", false);
                BackupResult result = await Task.Run(() => _snapshots.SetProtection(library, selected.ProfileId, selected.SnapshotId, !protect, protect, selected.Revision, profiles));
                SnapshotHistoryResult history = await Task.Run(() => _snapshots.LoadHistory(library, selected.ProfileId));
                ApplyManagedHistory(history, selected.SnapshotId, true);
                HistoryManagementMessage = $"{operation}（备份 {selected.SnapshotId:N}）：{result.Message}" + (history.Success ? string.Empty : "；历史刷新失败：" + history.Message);
                Message = HistoryManagementMessage;
                if (result.Success)
                {
                    _logger.WriteLogModify($"{operation}：{selected.SnapshotId:N}；备份库：{library}；{result.Message}");
                }
                else
                {
                    _logger.WriteLogWarn($"{operation}未完成：{selected.SnapshotId:N}；备份库：{library}；{result.Message}");
                }
            }
            catch (Exception exception)
            {
                History.Clear();
                SelectedHistory = null;
                _logger.WriteLogError($"{operation}异常：{selected.SnapshotId:N}；备份库：{library}", exception);
                HistoryManagementMessage = $"{operation}未能确认结果，请重新加载历史：{exception.Message}";
                Message = HistoryManagementMessage;
            }
            finally
            {
                RefreshPendingRestore();
                EndTask();
            }
        }

        /// <summary>确认不可撤销操作后删除所选未保护历史，并重载列表。</summary>
        private async void ExecuteDeleteHistoryCommand()
        {
            SnapshotHistoryEntry selected = SelectedHistory!;
            string library = LibraryDirectory;
            IReadOnlyList<SoftwareProfile> profiles = _profiles;
            if (!_dialogs.Confirm($"{DescribeHistoryForManagement(selected)}\n\n删除备份历史不可撤销。此操作只删除所选备份，不修改软件目录和生产记录。\n\n确认删除？", "确认删除备份"))
            {
                return;
            }
            try
            {
                BeginTask("正在删除所选备份……", false);
                BackupResult result = await Task.Run(() => _snapshots.Delete(library, selected.ProfileId, selected.SnapshotId, false, selected.Revision, profiles));
                SnapshotHistoryResult history = await Task.Run(() => _snapshots.LoadHistory(library, selected.ProfileId));
                ApplyManagedHistory(history, selected.SnapshotId, !result.Success);
                HistoryManagementMessage = $"删除备份（{selected.SnapshotId:N}）：{result.Message}" + (history.Success ? string.Empty : "；历史刷新失败：" + history.Message);
                Message = HistoryManagementMessage;
                if (result.Success)
                {
                    _logger.WriteLogModify($"删除备份：{selected.SnapshotId:N}；备份库：{library}；{result.Message}");
                }
                else
                {
                    _logger.WriteLogWarn($"删除备份未完成：{selected.SnapshotId:N}；备份库：{library}；{result.Message}");
                }
            }
            catch (Exception exception)
            {
                History.Clear();
                SelectedHistory = null;
                _logger.WriteLogError($"删除备份异常：{selected.SnapshotId:N}；备份库：{library}", exception);
                HistoryManagementMessage = "删除结果未能确认，请重新加载历史并检查日志：" + exception.Message;
                Message = HistoryManagementMessage;
            }
            finally
            {
                RefreshPendingRestore();
                EndTask();
            }
        }

        /// <summary>生成操作确认信息，便于现场核对软件、时间和备份身份。</summary>
        /// <param name="history">准备操作的有效历史。</param>
        /// <returns>包含来源和保护状态的确认文本。</returns>
        private string DescribeHistoryForManagement(SnapshotHistoryEntry history)
        {
            string notes = string.IsNullOrWhiteSpace(history.Notes) ? "无备注" : history.Notes;
            string protection = history.IsProtected == true ? "已保护" : "未保护";
            return $"软件：{_profile!.Name}\n来源：{history.Manifest!.SourceRoot}\n备份时间（中国时间 UTC+8）：{ChinaTimeConverter.ToChinaTime(history.CreatedUtc):yyyy-MM-dd HH:mm:ss}\n备份 ID：{history.SnapshotId:N}\n备份库：{LibraryDirectory}\n备注：{notes}\n保护状态：{protection}";
        }

        /// <summary>应用管理操作后的历史；读取失败清空旧列表，避免基于过期保护状态操作。</summary>
        /// <param name="result">重新枚举的历史。</param>
        /// <param name="snapshotId">原先选中的备份 ID。</param>
        /// <param name="keepSelection">需要尽可能保留原选择时为 true；删除成功后不自动选中其他备份。</param>
        private void ApplyManagedHistory(SnapshotHistoryResult result, Guid snapshotId, bool keepSelection)
        {
            History.Clear();
            SelectedHistory = null;
            if (!result.Success)
            {
                return;
            }
            foreach (SnapshotHistoryEntry entry in result.Entries)
            {
                History.Add(entry);
                if (keepSelection && entry.SnapshotId == snapshotId)
                {
                    SelectedHistory = entry;
                }
            }
        }

        /// <summary>后台核对快照文件及清单，保留同一历史的勾选和搜索，不修改备注、保护或现场验证标记。</summary>
        private async void ExecuteVerifyCommand()
        {
            SnapshotHistoryEntry selected = SelectedHistory!;
            RestoreSelection priorSelection = CreateRestoreSelection(true);
            string priorSearch = RestorePathSearch;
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
                ApplyRestoreSelection(priorSelection);
                RestorePathSearch = priorSearch;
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

        /// <summary>重新校验所选快照，与界面清单一致时只读计算选中范围的恢复差异。</summary>
        private async void ExecutePreviewRestoreCommand()
        {
            SoftwareProfile profile = _profile!;
            SnapshotHistoryEntry history = SelectedHistory!;
            RestoreSelection selection = CreateRestoreSelection(false);
            try
            {
                BeginTask("正在校验历史文件并计算恢复范围……");
                ClearRestorePlan();
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                RestorePlan plan = await Task.Run(() => _restorePlanner.Prepare(LibraryDirectory, profile, _profiles, history.SnapshotId, selection, token, progress));
                if (plan.Success && !plan.MatchesSnapshot(history.Manifest!))
                {
                    Message = "备份清单已发生变化，请重新加载历史并选择恢复范围。";
                    _logger.WriteLogWarn($"恢复预览时历史清单与界面不一致：{history.SnapshotDirectory}");
                    return;
                }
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
            int createDirectories = 0;
            foreach (RestorePlanEntry entry in plan.Entries)
            {
                switch (entry.Action)
                {
                    case RestoreAction.Replace: replace++; break;
                    case RestoreAction.Add: add++; break;
                    case RestoreAction.CreateDirectory: createDirectories++; break;
                }
            }
            string selectionDescription = DescribeRestoreSelection(plan.Selection!);
            string question = $"软件：{profile.Name}\n目标：{plan.RootDirectory}\n备份时间（中国时间 UTC+8）：{ChinaTimeConverter.ToChinaTime(history.CreatedUtc):yyyy-MM-dd HH:mm:ss}\n备份 ID：{history.SnapshotId:N}\n备注：{history.Notes}\n\n{selectionDescription}\n\n覆盖 {replace} 个文件，补回 {add} 个文件，创建 {createDirectories} 个缺失目录。备份后新增的文件和目录会保留。请先退出被管理软件，并核对生产记录已排除。\n\n确认创建恢复前快照并开始恢复？";
            if (!_dialogs.Confirm(question, "确认恢复历史备份"))
            {
                return;
            }
            string outcomeContext = $"软件：{profile.Name}；目标：{plan.RootDirectory}；备份 ID：{history.SnapshotId:N}";
            try
            {
                RestoreOutcome = $"正在执行恢复……\n{outcomeContext}";
                BeginTask("正在检查恢复条件并创建恢复前快照……");
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                RestoreResult result = await Task.Run(() => _restoreService.Execute(LibraryDirectory, profile, _profiles, plan, token, progress));
                ClearRestorePlan();
                Message = result.Message;
                if (result.Success)
                {
                    RestoreOutcome = $"{result.Message}\n已覆盖 {replace} 个文件，补回 {add} 个文件，创建 {createDirectories} 个目录。可尝试撤销最近恢复，执行时会检查文件状态。\n{outcomeContext}";
                    _logger.WriteLogModify($"恢复完成：{profile.Name}；快照：{history.SnapshotId}；操作目录：{result.OperationDirectory}");
                }
                else
                {
                    RestoreOutcome = $"{result.Message}\n{outcomeContext}";
                    _logger.WriteLogWarn($"恢复未完成：{result.Message}；操作目录：{result.OperationDirectory}");
                }
            }
            catch (Exception exception)
            {
                ClearRestorePlan();
                _logger.WriteLogError($"恢复处理异常：{profile.RootDirectory}", exception);
                Message = "恢复处理异常，请检查待处理状态和日志：" + exception.Message;
                RestoreOutcome = $"{Message}\n{outcomeContext}";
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
            string outcomeContext = PendingRestoreMessage;
            try
            {
                RestoreOutcome = $"处理未完成恢复：正在执行……\n{outcomeContext}";
                BeginTask("正在检查并还原未完成操作……", false);
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                RestoreResult result = await Task.Run(() => _restoreService.RollbackPending(_profiles, progress, LibraryDirectory.Length > 0 ? LibraryDirectory : null));
                Message = result.Message;
                RestoreOutcome = $"处理未完成恢复：{result.Message}\n处理前状态：{outcomeContext}";
                _logger.WriteLogInfo($"处理未完成恢复：{result.Message}；操作目录：{result.OperationDirectory}");
            }
            catch (Exception exception)
            {
                _logger.WriteLogError("处理未完成恢复失败。", exception);
                Message = "未完成恢复仍需处理：" + exception.Message;
                RestoreOutcome = $"{Message}\n处理前状态：{outcomeContext}";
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
            string outcomeContext = $"软件：{profile.Name}；目标：{profile.RootDirectory}；备份库：{LibraryDirectory}";
            try
            {
                RestoreOutcome = $"正在撤销最近恢复……\n{outcomeContext}";
                BeginTask("正在检查并撤销最近一次恢复……");
                CancellationToken token = _cancellation!.Token;
                IProgress<BackupProgress> progress = new Progress<BackupProgress>(OnProgress);
                RestoreResult result = await Task.Run(() => _restoreService.UndoLast(LibraryDirectory, profile, _profiles, token, progress));
                ClearRestorePlan();
                Message = result.Message;
                RestoreOutcome = $"{result.Message}\n{outcomeContext}";
                _logger.WriteLogInfo($"撤销恢复：{profile.Name}；{result.Message}；操作目录：{result.OperationDirectory}");
            }
            catch (Exception exception)
            {
                _logger.WriteLogError($"撤销恢复失败：{profile.RootDirectory}", exception);
                Message = "撤销未完成，请检查待处理状态和日志：" + exception.Message;
                RestoreOutcome = $"{Message}\n{outcomeContext}";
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

        /// <summary>为新选历史重建默认未勾选的文件与目录列表，并一次更新界面视图。</summary>
        /// <param name="manifest">有效历史的清单；null 表示清空选择。</param>
        private void LoadRestoreSelectionItems(SnapshotManifest? manifest)
        {
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                item.SelectionChanged -= OnRestoreSelectionChanged;
                item.CoveredSelectionRemovalRequested -= OnCoveredSelectionRemovalRequested;
            }
            List<RestoreSelectionItemViewModel> items = new List<RestoreSelectionItemViewModel>(manifest?.Files.Count ?? 0);
            if (manifest != null)
            {
                foreach (string directory in GetRestoreSelectionDirectories(manifest))
                {
                    items.Add(new RestoreSelectionItemViewModel(directory, true, null, null, string.Empty));
                }
                foreach (SnapshotFile file in manifest.Files)
                {
                    items.Add(new RestoreSelectionItemViewModel(file.RelativePath.Replace('/', '\\'), false, file.Length, file.LastWriteTimeUtc, file.Sha256));
                }
                items.Sort(CompareRestoreSelectionItems);
                foreach (RestoreSelectionItemViewModel item in items)
                {
                    item.SelectionChanged += OnRestoreSelectionChanged;
                    item.CoveredSelectionRemovalRequested += OnCoveredSelectionRemovalRequested;
                }
            }
            _restoreSelectionItems.ReplaceAll(items);
            RaisePropertyChanged(nameof(RestoreSelectionSummary));
        }

        /// <summary>从历史文件与目录构造去重的父目录集合，供选择历史范围的目录节点。</summary>
        /// <param name="manifest">已校验的历史清单。</param>
        /// <returns>包含根目录、已备份目录和历史文件所需父目录的集合。</returns>
        private static HashSet<string> GetRestoreSelectionDirectories(SnapshotManifest manifest)
        {
            HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "." };
            foreach (string directory in manifest.Directories)
            {
                string normalized = directory.Replace('/', '\\');
                directories.Add(normalized);
                AddRestoreSelectionParents(normalized, directories);
            }
            foreach (SnapshotFile file in manifest.Files)
            {
                AddRestoreSelectionParents(file.RelativePath.Replace('/', '\\'), directories);
            }
            return directories;
        }

        /// <summary>将历史路径的父目录加入界面集合，不访问目标文件系统。</summary>
        /// <param name="path">历史相对文件或目录路径。</param>
        /// <param name="directories">用于去重的目录集合。</param>
        private static void AddRestoreSelectionParents(string path, HashSet<string> directories)
        {
            string? parent = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(parent))
            {
                directories.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
        }

        /// <summary>按路径排列历史条目，使目录及其文件靠近显示。</summary>
        /// <param name="first">第一个历史条目。</param>
        /// <param name="second">第二个历史条目。</param>
        /// <returns>按 Windows 路径规则排序的比较结果。</returns>
        private static int CompareRestoreSelectionItems(RestoreSelectionItemViewModel first, RestoreSelectionItemViewModel second)
        {
            return StringComparer.OrdinalIgnoreCase.Compare(first.RelativePath, second.RelativePath);
        }

        /// <summary>响应用户更改勾选；取消目录时清除其子项选择，并使旧预览失效。</summary>
        /// <param name="sender">发生变化的历史条目。</param>
        /// <param name="e">选择变化通知。</param>
        private void OnRestoreSelectionChanged(object? sender, EventArgs e)
        {
            if (!_updatingRestoreSelection)
            {
                if (sender is RestoreSelectionItemViewModel changed && changed.IsDirectory && !changed.IsChecked)
                {
                    foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
                    {
                        if (!ReferenceEquals(item, changed) && IsRestorePathWithin(item.RelativePath, changed.RelativePath))
                        {
                            item.ClearSelection();
                        }
                    }
                }
                UpdateRestoreSelection();
            }
        }

        /// <summary>取消被父目录覆盖的项目，将其余已选历史项目展开，避免祖先目录重新包含它。</summary>
        /// <param name="sender">用户取消的历史文件或目录。</param>
        /// <param name="e">取消请求通知。</param>
        private void OnCoveredSelectionRemovalRequested(object? sender, EventArgs e)
        {
            RestoreSelectionItemViewModel removed = (RestoreSelectionItemViewModel)sender!;
            HashSet<RestoreSelectionItemViewModel> retained = new HashSet<RestoreSelectionItemViewModel>();
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                bool isRemoved = IsRestorePathWithin(item.RelativePath, removed.RelativePath);
                bool isAncestor = item.IsDirectory && IsRestorePathWithin(removed.RelativePath, item.RelativePath);
                if (item.IsChecked && !isRemoved && !isAncestor)
                {
                    retained.Add(item);
                }
            }

            _updatingRestoreSelection = true;
            try
            {
                foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
                {
                    item.SetCoveredByDirectory(false);
                    item.IsChecked = retained.Contains(item);
                }
            }
            finally
            {
                _updatingRestoreSelection = false;
            }
            UpdateRestoreSelection();
        }

        /// <summary>按完整路径段判断历史条目是否等于指定路径或位于其下。</summary>
        /// <param name="path">历史相对路径。</param>
        /// <param name="root">待比较的相对路径；点号表示根目录。</param>
        /// <returns>路径相等或位于指定路径下时为 true。</returns>
        private static bool IsRestorePathWithin(string path, string root)
        {
            return root == "." || string.Equals(path, root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>刷新目录覆盖和部分选中提示，清除旧恢复计划并刷新命令。</summary>
        private void UpdateRestoreSelection()
        {
            HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                if (item.IsDirectory && item.IsExplicitlySelected)
                {
                    directories.Add(item.RelativePath);
                }
            }
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                bool covered = item.RelativePath != "." && directories.Contains(".");
                string? parent = Path.GetDirectoryName(item.RelativePath);
                while (!covered && !string.IsNullOrEmpty(parent))
                {
                    covered = directories.Contains(parent);
                    parent = Path.GetDirectoryName(parent);
                }
                item.SetCoveredByDirectory(covered);
            }
            HashSet<string> partialDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                if (!item.IsChecked || item.RelativePath == ".")
                {
                    continue;
                }
                partialDirectories.Add(".");
                AddRestoreSelectionParents(item.RelativePath, partialDirectories);
            }
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                item.SetPartiallySelected(item.IsDirectory && !item.IsChecked && partialDirectories.Contains(item.RelativePath));
            }
            ClearRestorePlan();
            RaisePropertyChanged(nameof(RestoreSelectionSummary));
            RefreshCommands();
        }

        /// <summary>判断当前是否存在用户明确勾选的文件或目录。</summary>
        /// <returns>至少有一个不被父目录覆盖的显式勾选时为 true。</returns>
        private bool HasRestoreSelection()
        {
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                if (item.IsExplicitlySelected && !item.IsCoveredByDirectory)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>构造独立的用户勾选副本，供恢复预览或清单刷新后恢复界面选择。</summary>
        /// <param name="includeCovered">true 时也包含先前明确勾选、目前被父目录覆盖的子项。</param>
        /// <returns>新的恢复选择；仅恢复备份中已有的文件和目录，保留新增内容。</returns>
        private RestoreSelection CreateRestoreSelection(bool includeCovered)
        {
            RestoreSelection selection = new RestoreSelection { RemoveExtras = false, IgnoreExtraItems = true };
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                if (!item.IsExplicitlySelected || !includeCovered && item.IsCoveredByDirectory)
                {
                    continue;
                }
                if (item.IsDirectory)
                {
                    selection.Directories.Add(item.RelativePath);
                }
                else
                {
                    selection.Files.Add(item.RelativePath);
                }
            }
            return selection;
        }

        /// <summary>同一历史的状态刷新后恢复显式勾选，不恢复已经失效的恢复预览。</summary>
        /// <param name="selection">刷新前独立保存的勾选。</param>
        private void ApplyRestoreSelection(RestoreSelection selection)
        {
            HashSet<string> files = new HashSet<string>(selection.Files, StringComparer.OrdinalIgnoreCase);
            HashSet<string> directories = new HashSet<string>(selection.Directories, StringComparer.OrdinalIgnoreCase);
            _updatingRestoreSelection = true;
            try
            {
                foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
                {
                    item.SetCoveredByDirectory(false);
                    item.IsChecked = item.IsDirectory ? directories.Contains(item.RelativePath) : files.Contains(item.RelativePath);
                }
            }
            finally
            {
                _updatingRestoreSelection = false;
            }
            UpdateRestoreSelection();
        }

        /// <summary>选择历史根目录以包含全部历史条目，备份后新增的内容仍保留。</summary>
        private void ExecuteSelectAllRestoreItemsCommand()
        {
            _updatingRestoreSelection = true;
            try
            {
                foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
                {
                    item.SetCoveredByDirectory(false);
                    item.IsChecked = item.RelativePath == ".";
                }
            }
            finally
            {
                _updatingRestoreSelection = false;
            }
            UpdateRestoreSelection();
        }

        /// <summary>清除全部显式勾选，并使之前的恢复预览失效。</summary>
        private void ExecuteClearRestoreSelectionCommand()
        {
            foreach (RestoreSelectionItemViewModel item in RestoreSelectionItems)
            {
                item.ClearSelection();
            }
            UpdateRestoreSelection();
        }

        /// <summary>生成确认框中的范围说明，限制显示长度并指明其余条目需返回界面核对。</summary>
        /// <param name="selection">恢复计划中已冻结的选择。</param>
        /// <returns>所选目录和文件的数量及部分相对路径。</returns>
        private static string DescribeRestoreSelection(RestoreSelection selection)
        {
            List<string> paths = new List<string>();
            foreach (string directory in selection.Directories)
            {
                paths.Add("目录：" + (directory == "." ? "软件根目录（整个备份范围）" : directory));
            }
            foreach (string file in selection.Files)
            {
                paths.Add("文件：" + file);
            }
            int shown = Math.Min(paths.Count, 10);
            string visible = string.Join("\n", paths.GetRange(0, shown));
            string remainder = paths.Count > shown ? $"\n其余 {paths.Count - shown} 项请在历史文件页核对。" : string.Empty;
            return $"恢复范围：整目录 {selection.Directories.Count} 个，单独文件 {selection.Files.Count} 个\n{visible}{remainder}";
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

        /// <summary>完整枚举成功后一次替换历史列表；读取失败时保留已显示列表。</summary>
        /// <param name="result">历史枚举结果。</param>
        private void ApplyHistory(SnapshotHistoryResult result)
        {
            if (!result.Success)
            {
                Message = result.Message;
                return;
            }
            _history.ReplaceAll(result.Entries);
            SelectedHistory = History.Count > 0 ? History[0] : null;
        }

        /// <summary>更换档案或库后清空不再适用的预览和历史。</summary>
        private void ClearPreviewAndHistory()
        {
            _preview = null;
            HistoryManagementMessage = string.Empty;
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
            _ProtectHistoryCommand?.RaiseCanExecuteChanged();
            _UnprotectHistoryCommand?.RaiseCanExecuteChanged();
            _DeleteHistoryCommand?.RaiseCanExecuteChanged();
            _CancelCommand?.RaiseCanExecuteChanged();
            _PreviewRestoreCommand?.RaiseCanExecuteChanged();
            _RestoreCommand?.RaiseCanExecuteChanged();
            _RollbackPendingCommand?.RaiseCanExecuteChanged();
            _UndoRestoreCommand?.RaiseCanExecuteChanged();
            _RefreshPendingCommand?.RaiseCanExecuteChanged();
            _OpenHistoryFilesCommand?.RaiseCanExecuteChanged();
            _SelectAllRestoreItemsCommand?.RaiseCanExecuteChanged();
            _ClearRestoreSelectionCommand?.RaiseCanExecuteChanged();
        }
    }
}
