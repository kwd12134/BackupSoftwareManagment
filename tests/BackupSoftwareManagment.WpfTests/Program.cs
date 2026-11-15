using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Restores;
using BackupSoftwareManagment.Core.Services;
using BackupSoftwareManagment.Core.Storage;
using BackupSoftwareManagment.Infrastructure;
using BackupSoftwareManagment.Infrastructure.Dialogs;
using BackupSoftwareManagment.ViewModels;
using BackupSoftwareManagment.Views;

namespace BackupSoftwareManagment.WpfTests
{
    /// <summary>使用真实 Dispatcher 和隐藏窗口验证异步命令，不打开原生选择器。</summary>
    internal static class Program
    {
        /// <summary>解析独立测试目录，在 STA 中建立实际异步回调调度环境。</summary>
        /// <param name="args">必须指定 --test-root 及测试根目录绝对路径。</param>
        /// <returns>全部检查通过返回零；测试失败返回一，参数错误返回二。</returns>
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 2 || args[0] != "--test-root" || !Path.IsPathFullyQualified(args[1]))
            {
                Console.Error.WriteLine("参数应为：--test-root 测试根目录的绝对路径。");
                return 2;
            }

            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                Application application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                application.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/TeamAAS-BackupManagement;component/Resources/Styles.xaml", UriKind.Absolute) });
                WorkspaceSuite suite = new WorkspaceSuite(args[1]);
                suite.Run();
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                return 1;
            }
        }
    }

    /// <summary>用真实文件服务、临时 catalog/settings 和 fake 对话框验证主窗口与备份区域组合。</summary>
    internal sealed class WorkspaceSuite
    {
        private readonly string _directory;
        private readonly string _library;
        private readonly SoftwareProfile _profile;
        private readonly ApplicationPaths _paths;
        private readonly ProfileCatalogStore _catalog;
        private readonly ScopeScanner _scanner;
        private readonly BackupLibraryValidator _libraryValidator;
        private readonly SnapshotService _snapshots;
        private readonly BackupSettingsStore _settings;
        private readonly RestorePlanner _restorePlanner;
        private readonly RestoreService _restoreService;
        private readonly FakeDialogs _dialogs = new FakeDialogs();
        private readonly MemoryLogger _logger = new MemoryLogger();
        private readonly List<string> _checks = new List<string>();
        private BackupWorkspaceViewModel _workspace = null!;
        private MainWindowViewModel _main = null!;
        private BackupWorkspaceView _view = null!;
        private DispatcherFrame? _waitFrame;
        private BackupWorkspaceViewModel? _waitWorkspace;
        private bool _timedOut;

        /// <summary>只在指定的测试根目录下建立 GUID 夹具及服务实例，32 MiB 文件用于观察真实异步任务。</summary>
        /// <param name="testRoot">由调用者指定的独立测试根目录。</param>
        internal WorkspaceSuite(string testRoot)
        {
            _directory = Path.Combine(Path.GetFullPath(testRoot), Guid.NewGuid().ToString("N"));
            _paths = new ApplicationPaths(Path.Combine(_directory, "tool-data"));
            _library = Path.Combine(_directory, "library");
            string source = Path.Combine(_directory, "source");
            Directory.CreateDirectory(_paths.DataDirectory);
            Directory.CreateDirectory(_library);
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(Path.Combine(source, "Config", "Nested"));
            Directory.CreateDirectory(Path.Combine(source, "Config", "SkipDir"));
            Directory.CreateDirectory(Path.Combine(source, "Config", "Empty"));
            Directory.CreateDirectory(Path.Combine(source, "Config2"));
            File.WriteAllBytes(Path.Combine(source, "settings.cfg"), new byte[32 * 1024 * 1024]);
            File.WriteAllText(Path.Combine(source, "fixture.exe"), "测试文本，绝不运行", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(source, "Config", "Nested", "keep.cfg"), "历史保留配置", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(source, "Config", "Nested", "skip.cfg"), "历史排除配置", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(source, "Config", "SkipDir", "production.log"), "历史生产记录", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(source, "Config2", "sibling.cfg"), "历史相似路径配置", new UTF8Encoding(false));
            _profile = new SoftwareProfile { Name = "异步测试软件", RootDirectory = source, Scope = new BackupScope { IncludedDirectories = new List<string> { "." } } };
            ProfileValidator validator = new ProfileValidator(_paths.DataDirectory);
            _catalog = new ProfileCatalogStore(_paths.ProfilesDirectory, validator);
            _scanner = new ScopeScanner(validator);
            _libraryValidator = new BackupLibraryValidator(validator, _paths.DataDirectory);
            RestoreGate gate = new RestoreGate(_paths.DataDirectory);
            _snapshots = new SnapshotService(_scanner, _libraryValidator, gate);
            _restorePlanner = new RestorePlanner(_scanner, _snapshots, _libraryValidator);
            _restoreService = new RestoreService(_restorePlanner, _snapshots, _libraryValidator, gate);
            _settings = new BackupSettingsStore(_paths.DataDirectory);
        }

        /// <summary>持有数据目录真实排他锁，运行选择、预览、备份、校验、取消及损坏设置恢复。</summary>
        internal void Run()
        {
            using FileStream instanceLock = new FileStream(Path.Combine(_paths.DataDirectory, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Check(_catalog.Save(new[] { _profile }, string.Empty).Success, "夹具档案已保存至真实临时 catalog");
            _workspace = CreateWorkspace();
            _main = new MainWindowViewModel(_logger, _paths, _catalog, _dialogs, _workspace);
            Check(_main.SoftwareProfiles.Count == 1 && _main.SelectedProfile != null && _main.CanManageProfiles, "Main 与 BackupWorkspace 组合可正常加载档案");
            _view = new BackupWorkspaceView { DataContext = _workspace };
            Window host = new Window { Content = _view, Width = 1400, Height = 800, Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Opacity = 0 };
            host.Show();
            _view.Measure(new Size(1400, 800));
            _view.Arrange(new Rect(0, 0, 1400, 800));
            _view.UpdateLayout();
            Check(HasTab(_view, "历史文件") && HasTab(_view, "恢复预览与处理"), "真实 WPF 视图可加载历史文件及恢复处理页");
            Check(_workspace.SelectedHistoryIdentity.Contains("尚未选择", StringComparison.Ordinal), "没有历史选择时明确显示空状态");
            SnapshotHistoryEntry damaged = new SnapshotHistoryEntry { SnapshotId = Guid.NewGuid(), Status = "清单损坏" };
            _workspace.History.Add(damaged);
            _workspace.SelectedHistory = damaged;
            Check(_workspace.SelectedHistoryIdentity.Contains("不可恢复", StringComparison.Ordinal) && _workspace.SelectedHistoryInfo.Contains("清单损坏", StringComparison.Ordinal), "损坏历史明确提示不可恢复及原因");
            _workspace.History.Clear();
            _workspace.SelectedHistory = null;
            Check(_workspace.ChooseLibraryCommand.CanExecute() && !_workspace.PreviewCommand.CanExecute(), "首次未选库只允许选择库，不能扫描");
            _dialogs.Folders.Enqueue(_library);
            _workspace.ChooseLibraryCommand.Execute();
            Check(_workspace.LibraryDirectory == _library && _settings.Load().LibraryDirectory == _library && _workspace.PreviewCommand.CanExecute(), "fake 选择的真实库通过校验并保存，可开始预览");

            _workspace.PreviewCommand.Execute();
            CheckBusyBoundary();
            WaitForIdle(_workspace);
            Check(_workspace.PreviewEntries.Any(IsBlocked) && !_workspace.CreateBackupCommand.CanExecute(), "真实异步扫描发现 exe 阻断后禁止创建备份");
            _dialogs.EditAction = ExcludeExecutables;
            _main.EditProfileCommand.Execute();
            Check(_workspace.PreviewEntries.Count == 0 && !_workspace.CreateBackupCommand.CanExecute(), "主窗口保存新范围后清除过期预览");
            _workspace.PreviewCommand.Execute();
            WaitForIdle(_workspace);
            Check(!_workspace.PreviewEntries.Any(IsBlocked) && _workspace.CreateBackupCommand.CanExecute(), "显式排除 exe 后预览有效并允许创建备份");

            _workspace.Notes = "真实异步快照备注";
            _dialogs.Confirmations.Enqueue(true);
            _workspace.CreateBackupCommand.Execute();
            CheckBusyBoundary();
            WaitForIdle(_workspace);
            Check(_workspace.History.Count == 1 && _workspace.History[0].Notes == "真实异步快照备注" && _workspace.History[0].Manifest != null, "真实异步创建完成后自动刷新可用历史及备注");
            Check(!_workspace.CreateBackupCommand.CanExecute() && _workspace.PreviewEntries.Count > 0, "创建结束使当前预览失效，不允许重复提交旧预览");
            _workspace.SelectedHistory = _workspace.History[0];
            Check(_workspace.VerifyCommand.CanExecute(), "有效历史允许执行只读完整性检查");
            string metadataPath = Path.Combine(_workspace.SelectedHistory.SnapshotDirectory, "metadata.json");
            byte[] metadataBeforeVerify = File.ReadAllBytes(metadataPath);
            _workspace.VerifyCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.Message.Contains("通过", StringComparison.Ordinal) && _logger.Errors.Count == 0, "真实异步 Verify 完成且未记录技术异常");
            Check(_workspace.SelectedHistory!.Status.Contains("本次完整性检查通过", StringComparison.Ordinal) && metadataBeforeVerify.SequenceEqual(File.ReadAllBytes(metadataPath)), "Verify 更新本次历史行状态且不改写 metadata 字节");
            Check(_workspace.SelectedHistoryInfo.Contains("本次完整性检查通过", StringComparison.Ordinal), "顶部所选备份状态与完整性检查结果同步");

            CreateAdditionalHistory();
            VerifySyntheticParents();
            VerifyMinimumWindow();
            VerifyFileSizeAndHashDisplay();
            VerifySelectionControls();
            VerifyChangedDisplayedManifest();
            VerifyRestoreCommands();
            VerifyPreserveNewFiles();
            VerifySelectAllAndExclude();
            VerifyPendingCommands();
            VerifyHistoryManagement();

            VerifyCancellation();
            VerifyDamagedSettings();
            Check(_dialogs.Folders.Count == 0 && _dialogs.Confirmations.Count == 0, "全部 fake 对话框响应已消费，无隐藏系统交互");
            string report = "# 恢复时保留新增文件的界面回归\n\n- 当前真实 WPF/Core ProjectReference。\n- 无原生对话框、无 Explorer/设备程序。\n- 临时数据：`" + _directory + "`。\n- 通过 " + _checks.Count + " 项。\n\n";
            foreach (string item in _checks)
            {
                report += "- 通过：" + item + "\n";
            }
            File.WriteAllText(Path.Combine(_directory, "结果.md"), report, new UTF8Encoding(false));
            Console.WriteLine("PASS " + _checks.Count + " checks; " + Path.Combine(_directory, "结果.md"));
            host.Close();
        }

        /// <summary>在真实备份开始后立即请求取消，检查消息、历史及命令恢复。</summary>
        private void VerifyCancellation()
        {
            string library = Path.Combine(_directory, "cancelled-library");
            Directory.CreateDirectory(library);
            _dialogs.Folders.Enqueue(library);
            _workspace.ChooseLibraryCommand.Execute();
            _workspace.PreviewCommand.Execute();
            WaitForIdle(_workspace);
            _dialogs.Confirmations.Enqueue(true);
            _workspace.CreateBackupCommand.Execute();
            Check(_workspace.IsBusy && _workspace.CancelCommand.CanExecute(), "进行中的真实备份提供取消入口");
            _workspace.CancelCommand.Execute();
            Check(!_workspace.CancelCommand.CanExecute(), "请求取消后禁用重复取消命令");
            WaitForIdle(_workspace);
            SnapshotHistoryResult history = _snapshots.LoadHistory(library, _main.SelectedProfile!.Id);
            Check(_workspace.Message.Contains("取消", StringComparison.Ordinal) && _workspace.History.Count == 0 && history.Success && history.Entries.Count == 0, "真实异步备份取消不生成成功历史");
            Check(_main.EditProfileCommand.CanExecute() && _workspace.ChooseLibraryCommand.CanExecute() && !_workspace.CreateBackupCommand.CanExecute(), "取消完成恢复档案操作并清除过期备份资格");
        }

        /// <summary>构造坏设置重新启动 VM，验证不崩启动、不覆盖文件，人工修复后可重新加载。</summary>
        private void VerifyDamagedSettings()
        {
            string settingsPath = Path.Combine(_paths.DataDirectory, "settings.json");
            byte[] good = File.ReadAllBytes(settingsPath);
            File.WriteAllText(settingsPath, "{broken-settings", new UTF8Encoding(false));
            byte[] damaged = File.ReadAllBytes(settingsPath);
            BackupWorkspaceViewModel damagedWorkspace = CreateWorkspace();
            MainWindowViewModel damagedMain = new MainWindowViewModel(_logger, _paths, _catalog, _dialogs, damagedWorkspace);
            Check(damagedMain.CanManageProfiles && damagedMain.SoftwareProfiles.Count == 1 && damagedMain.EditProfileCommand.CanExecute(), "坏设置不阻止主窗口档案加载和管理");
            Check(!damagedWorkspace.ChooseLibraryCommand.CanExecute() && !damagedWorkspace.PreviewCommand.CanExecute() && !damagedWorkspace.CreateBackupCommand.CanExecute() && damagedWorkspace.ReloadLibraryCommand.CanExecute(), "坏设置禁用新文件任务但保留手动重载入口");
            Check(damaged.SequenceEqual(File.ReadAllBytes(settingsPath)) && _logger.Warnings.Count > 0, "坏设置原字节保留且记录警告");
            File.WriteAllBytes(settingsPath, good);
            damagedWorkspace.ReloadLibraryCommand.Execute();
            Check(damagedWorkspace.ChooseLibraryCommand.CanExecute() && damagedWorkspace.PreviewCommand.CanExecute(), "人工修复设置后重新加载恢复库与扫描命令");
        }

        /// <summary>检查真实异步任务开始后全部相关命令立即受 busy 状态约束。</summary>
        private void CheckBusyBoundary()
        {
            Check(_workspace.IsBusy && !_workspace.CanChangeContext && !_workspace.PreviewCommand.CanExecute() && !_workspace.CreateBackupCommand.CanExecute() && !_workspace.ChooseLibraryCommand.CanExecute() && !_workspace.LoadHistoryCommand.CanExecute() && !_workspace.ReloadLibraryCommand.CanExecute(), "busy 状态阻止文件任务重入及库和上下文变更");
            Check(!_main.AddProfileCommand.CanExecute() && !_main.EditProfileCommand.CanExecute() && !_main.DeleteProfileCommand.CanExecute() && !_main.ReloadProfilesCommand.CanExecute(), "文件任务运行期间主窗口档案命令同步禁用");
        }

        /// <summary>等待真实异步任务把结果回送当前 Dispatcher；20 秒超时停止测试，不使用 Thread.Sleep。</summary>
        /// <param name="workspace">正在运行任务的区域。</param>
        private void WaitForIdle(BackupWorkspaceViewModel workspace)
        {
            if (!workspace.IsBusy)
            {
                return;
            }
            _waitWorkspace = workspace;
            _waitFrame = new DispatcherFrame();
            _timedOut = false;
            DispatcherTimer timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            timeout.Tick += OnWaitTimeout;
            workspace.PropertyChanged += OnWorkspaceChanged;
            timeout.Start();
            Dispatcher.PushFrame(_waitFrame);
            timeout.Stop();
            timeout.Tick -= OnWaitTimeout;
            workspace.PropertyChanged -= OnWorkspaceChanged;
            _waitWorkspace = null;
            _waitFrame = null;
            if (_timedOut)
            {
                throw new TimeoutException("异步 VM 任务超过 20 秒。");
            }
        }

        /// <summary>在真实 IsBusy 变回 false 后结束测试等待消息循环。</summary>
        /// <param name="sender">实际备份区域。</param>
        /// <param name="e">属性变化。</param>
        private void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(BackupWorkspaceViewModel.IsBusy) && !_waitWorkspace!.IsBusy)
            {
                _waitFrame!.Continue = false;
            }
        }

        /// <summary>超时只结束宿主等待，不启动、终止或修改任何现场程序。</summary>
        /// <param name="sender">测试计时器。</param>
        /// <param name="e">计时事件。</param>
        private void OnWaitTimeout(object? sender, EventArgs e)
        {
            _timedOut = true;
            _waitFrame!.Continue = false;
        }

        /// <summary>创建真实备份区域，所有界面交互由可检查队列接管。</summary>
        /// <returns>已读取真实 settings 的区域。</returns>
        private BackupWorkspaceViewModel CreateWorkspace()
        {
            return new BackupWorkspaceViewModel(_scanner, _snapshots, _libraryValidator, _settings, _restorePlanner, _restoreService, _dialogs, _logger);
        }

        /// <summary>检查容量边界、原始数值排序和真实历史文件单元格的完整哈希提示。</summary>
        private void VerifyFileSizeAndHashDisplay()
        {
            FileSizeConverter converter = new FileSizeConverter();
            System.Globalization.CultureInfo culture = System.Globalization.CultureInfo.InvariantCulture;
            Check((string)converter.Convert(0L, typeof(string), null!, culture) == "0 B" && (string)converter.Convert(1023L, typeof(string), null!, culture) == "1023 B", "容量不足 1 KB 时保留字节数");
            Check((string)converter.Convert(1024L, typeof(string), null!, culture) == "1 KB" && (string)converter.Convert(1048576L, typeof(string), null!, culture) == "1 MB", "容量按 1024 进位显示 KB 和 MB");
            Check((string)converter.Convert(null!, typeof(string), null!, culture) == string.Empty, "目录无文件长度时显示空容量");

            TabItem filesTab = FindTab(_view, "历史文件") ?? throw new InvalidOperationException("未找到历史文件页");
            filesTab.IsSelected = true;
            DataGrid grid = FindHistoryGrid(_view, _workspace.RestoreSelectionView) ?? throw new InvalidOperationException("未找到历史文件表格");
            DataGridColumn sizeColumn = grid.Columns.First(column => string.Equals(column.Header as string, "大小", StringComparison.Ordinal));
            Check(sizeColumn.SortMemberPath == "Length", "容量列按底层字节数排序");
            grid.Items.SortDescriptions.Add(new SortDescription(sizeColumn.SortMemberPath, ListSortDirection.Ascending));
            long[] sortedLengths = grid.Items.Cast<RestoreSelectionItemViewModel>().Where(item => item.Length.HasValue).Select(item => item.Length!.Value).ToArray();
            Check(sortedLengths.SequenceEqual(sortedLengths.OrderBy(length => length)), "容量列排序结果按字节数升序排列");
            grid.Items.SortDescriptions.Clear();

            RestoreSelectionItemViewModel file = _workspace.RestoreSelectionItems.First(item => !item.IsDirectory);
            grid.ScrollIntoView(file);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            DataGridColumn hashColumn = grid.Columns.First(column => string.Equals(column.Header as string, "哈希（悬停查看）", StringComparison.Ordinal));
            TextBlock hashCell = hashColumn.GetCellContent(file) as TextBlock ?? throw new InvalidOperationException("未找到历史文件哈希单元格");
            Check(file.Sha256.Length == 64 && string.Equals(hashCell.ToolTip as string, file.Sha256, StringComparison.Ordinal), "历史文件哈希单元格悬停提示显示完整 SHA-256");
        }

        /// <summary>通过真实异步命令验证历史文件、恢复确认与撤销。</summary>
        private void VerifyRestoreCommands()
        {
            string target = Path.Combine(_profile.RootDirectory, "settings.cfg");
            File.WriteAllText(target, "修改后的配置", new UTF8Encoding(false));
            Check(_workspace.SelectedHistory!.Manifest!.Files.Any(file => file.RelativePath == "settings.cfg"), "所选历史公开真实文件清单");
            Check(_workspace.OpenHistoryFilesCommand.CanExecute() && _workspace.PreviewRestoreCommand.CanExecute(), "有效历史允许查看与预览恢复");
            _workspace.PreviewRestoreCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.RestoreEntries.Any(entry => entry.RelativePath == "settings.cfg" && entry.Action == RestoreAction.Replace) && _workspace.RestoreCommand.CanExecute(), "恢复预览列出需覆盖的配置");
            SnapshotHistoryEntry first = _workspace.SelectedHistory!;
            _workspace.SelectedHistory = _workspace.History[1];
            Check(_workspace.RestoreEntries.Count == 0 && !_workspace.RestoreCommand.CanExecute() && _workspace.SelectedHistoryIdentity.Contains(_workspace.History[1].SnapshotId.ToString("N"), StringComparison.Ordinal), "切换历史时更新身份并清除旧恢复预览");
            _workspace.SelectedHistory = first;
            Check(!_workspace.PreviewRestoreCommand.CanExecute(), "切回历史后默认空选，不允许直接恢复");
            _workspace.RestoreSelectionItems.First(item => !item.IsDirectory && item.RelativePath == "settings.cfg").IsChecked = true;
            _workspace.PreviewRestoreCommand.Execute();
            WaitForIdle(_workspace);
            _dialogs.Confirmations.Enqueue(false);
            _workspace.RestoreCommand.Execute();
            Check(File.ReadAllText(target, Encoding.UTF8) == "修改后的配置" && _workspace.RestoreCommand.CanExecute(), "取消确认不修改文件且保留恢复预览");
            Check(_dialogs.LastConfirmation.Contains(first.SnapshotId.ToString("N"), StringComparison.Ordinal), "恢复确认框包含当前选中备份的唯一 ID");
            Check(_dialogs.LastConfirmation.Contains("备份时间（中国时间 UTC+8）：" + first.CreatedUtc.AddHours(8).ToString("yyyy-MM-dd HH:mm:ss"), StringComparison.Ordinal), "恢复确认显示中国时间");
            ChinaTimeConverter converter = new ChinaTimeConverter();
            DateTime originalUtc = first.CreatedUtc;
            Check((DateTime)converter.Convert(originalUtc, typeof(DateTime), null!, System.Globalization.CultureInfo.InvariantCulture) == originalUtc.AddHours(8) && first.CreatedUtc == originalUtc && first.CreatedUtc.Kind == originalUtc.Kind, "历史时间转换为 UTC+8 且不修改 UTC 源值");
            Check(ChinaTimeConverter.ToChinaTime(new DateTime(2026, 1, 1, 20, 30, 0, DateTimeKind.Utc)) == new DateTime(2026, 1, 2, 4, 30, 0), "中国时间固定加八小时并正确跨日");
            Check(_dialogs.LastConfirmation.Contains("文件：settings.cfg", StringComparison.Ordinal) && _dialogs.LastConfirmation.Contains("整目录 0 个", StringComparison.Ordinal), "确认框显示冻结的单文件范围");
            _dialogs.Confirmations.Enqueue(true);
            _workspace.RestoreCommand.Execute();
            CheckBusyBoundary();
            WaitForIdle(_workspace);
            Check(new FileInfo(target).Length == 32 * 1024 * 1024 && !_workspace.RestoreCommand.CanExecute(), "确认后恢复历史字节并清除过期预览");
            Check(_workspace.RestoreOutcome.Contains("恢复完成", StringComparison.Ordinal) && _workspace.RestoreOutcome.Contains("覆盖 1 个", StringComparison.Ordinal) && _workspace.RestoreOutcome.Contains("可尝试撤销", StringComparison.Ordinal), "固定结果显示成功、覆盖数量和撤销提示");
            Check(!_restoreService.GetPending().HasPending && _workspace.UndoRestoreCommand.CanExecute(), "成功后没有待处理事务且允许请求撤销");
            _dialogs.Confirmations.Enqueue(true);
            _workspace.UndoRestoreCommand.Execute();
            WaitForIdle(_workspace);
            Check(File.ReadAllText(target, Encoding.UTF8) == "修改后的配置", "撤销恢复找回操作前的配置");
            Check(_workspace.RestoreOutcome.Contains("已撤销", StringComparison.Ordinal), "撤销后固定结果更新为实际撤销结果");
        }

        /// <summary>通过真实界面命令验证全选目录后保留新增内容，包含被其他程序独占的文件。</summary>
        private void VerifyPreserveNewFiles()
        {
            string root = _profile.RootDirectory;
            string added = Path.Combine(root, "new-production.log");
            string addedExecutable = Path.Combine(root, "new-program.exe");
            string addedDirectory = Path.Combine(root, "new-folder");
            File.WriteAllText(added, "正在使用的新增生产记录", new UTF8Encoding(false));
            File.WriteAllText(addedExecutable, "新增程序夹具", new UTF8Encoding(false));
            Directory.CreateDirectory(addedDirectory);
            using (FileStream held = new FileStream(added, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                _workspace.SelectAllRestoreItemsCommand.Execute();
                _workspace.PreviewRestoreCommand.Execute();
                WaitForIdle(_workspace);
                Check(_workspace.RestoreCommand.CanExecute() && !_workspace.RestoreEntries.Any(entry => entry.RelativePath == "new-production.log" || entry.Action == RestoreAction.Remove || entry.Action == RestoreAction.RemoveDirectory), "全选目录预览仅列历史内容，独占新增记录不阻断");
                _dialogs.Confirmations.Enqueue(false);
                _workspace.RestoreCommand.Execute();
                Check(_dialogs.LastConfirmation.Contains("新增的文件和目录会保留", StringComparison.Ordinal) && !_dialogs.LastConfirmation.Contains("先保全再移出", StringComparison.Ordinal), "恢复确认明确说明新增内容会保留");
                _dialogs.Confirmations.Enqueue(true);
                _workspace.RestoreCommand.Execute();
                WaitForIdle(_workspace);
                Check(_workspace.Message.Contains("恢复完成", StringComparison.Ordinal), "存在独占新增文件时目录恢复成功");
                _dialogs.Confirmations.Enqueue(true);
                _workspace.UndoRestoreCommand.Execute();
                WaitForIdle(_workspace);
                Check(_workspace.Message.Contains("已撤销", StringComparison.Ordinal), "存在独占新增文件时撤销恢复成功");
            }
            Check(File.ReadAllText(added, Encoding.UTF8) == "正在使用的新增生产记录" && File.ReadAllText(addedExecutable, Encoding.UTF8) == "新增程序夹具" && Directory.Exists(addedDirectory), "新增生产记录、程序文件和目录在恢复及撤销后保持原样");
        }

        /// <summary>全选后通过界面排除深层文件和目录，校验预览、实际恢复和撤销的文件范围。</summary>
        private void VerifySelectAllAndExclude()
        {
            string root = _profile.RootDirectory;
            string keepPath = Path.Combine(root, "Config", "Nested", "keep.cfg");
            string skipPath = Path.Combine(root, "Config", "Nested", "skip.cfg");
            string productionPath = Path.Combine(root, "Config", "SkipDir", "production.log");
            string siblingPath = Path.Combine(root, "Config2", "sibling.cfg");
            string emptyPath = Path.Combine(root, "Config", "Empty");
            File.WriteAllText(keepPath, "当前保留配置", new UTF8Encoding(false));
            File.WriteAllText(skipPath, "当前排除配置", new UTF8Encoding(false));
            File.WriteAllText(productionPath, "当前生产记录", new UTF8Encoding(false));
            File.WriteAllText(siblingPath, "当前相似路径配置", new UTF8Encoding(false));
            Directory.Delete(emptyPath);

            _workspace.SelectAllRestoreItemsCommand.Execute();
            _workspace.PreviewRestoreCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.RestoreCommand.CanExecute(), "全选后生成可执行预览");
            _workspace.RestorePathSearch = " config/nested/KEEP.CFG ";
            Check(_workspace.RestoreSelectionView.Cast<RestoreSelectionItemViewModel>().Count() == 1 && _workspace.RestoreSelectionView.Cast<RestoreSelectionItemViewModel>().First().RelativePath == @"Config\Nested\keep.cfg", "路径搜索去掉前后空格、忽略大小写并支持正斜杠");
            Check(_workspace.RestoreSelectionItems.All(item => item.IsChecked) && _workspace.RestoreCommand.CanExecute(), "搜索只改变显示，隐藏的已选条目和恢复预览保持有效");
            _workspace.RestorePathSearch = "没有此路径";
            Check(!_workspace.RestoreSelectionView.Cast<RestoreSelectionItemViewModel>().Any() && _workspace.RestoreSelectionItems.All(item => item.IsChecked) && _workspace.RestoreCommand.CanExecute(), "无匹配搜索不改变全量选区和预览");
            _workspace.VerifyCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.RestorePathSearch == "没有此路径" && _workspace.RestoreSelectionItems.All(item => item.IsChecked), "校验同一历史后保留搜索和全部勾选");
            _workspace.ClearRestoreSelectionCommand.Execute();
            Check(_workspace.RestoreSelectionItems.All(item => !item.IsChecked) && !_workspace.RestoreCommand.CanExecute(), "搜索无结果时清空仍影响全部历史选区");
            _workspace.SelectAllRestoreItemsCommand.Execute();
            Check(_workspace.RestoreSelectionItems.All(item => item.IsChecked) && !_workspace.RestoreSelectionView.Cast<RestoreSelectionItemViewModel>().Any(), "搜索无结果时全选仍覆盖全部历史内容");
            _workspace.RestorePathSearch = string.Empty;
            Check(_workspace.RestoreSelectionView.Cast<RestoreSelectionItemViewModel>().Count() == _workspace.RestoreSelectionItems.Count && _workspace.RestoreSelectionItems.All(item => item.IsChecked), "清除搜索恢复全部显示并保留勾选");
            RestoreSelectionItemViewModel skip = _workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config\Nested\skip.cfg");
            RestoreSelectionItemViewModel keep = _workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config\Nested\keep.cfg");
            RestoreSelectionItemViewModel skippedDirectory = _workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config\SkipDir");
            RestoreSelectionItemViewModel sibling = _workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config2\sibling.cfg");
            RestoreSelectionItemViewModel empty = _workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config\Empty");
            ToggleSelectionItem(skip);
            Check(!skip.IsChecked && keep.IsChecked && sibling.IsChecked && empty.IsChecked, "排除深层文件后保留同级、相似前缀和空目录选择");
            Check(_workspace.RestoreEntries.Count == 0 && !_workspace.RestoreCommand.CanExecute(), "修改勾选后旧预览立即失效");
            RestoreSelectionItemViewModel config = _workspace.RestoreSelectionItems.First(item => item.RelativePath == "Config");
            DataGrid selectionGrid = FindHistoryGrid(_view, _workspace.RestoreSelectionView) ?? throw new InvalidOperationException("未找到历史文件表格");
            selectionGrid.ScrollIntoView(config);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            CheckBox configCheckbox = FindCheckBox(_view, config) ?? throw new InvalidOperationException("未找到父目录复选框");
            Check(config.DisplayIsChecked == null && configCheckbox.IsChecked == null && config.SelectionLabel.Contains("部分选中", StringComparison.Ordinal), "父目录复选框显示部分选中状态");
            ToggleSelectionItem(config);
            Check(config.DisplayIsChecked == true && configCheckbox.IsChecked == true && skip.IsChecked && keep.IsChecked, "点击半选父目录可恢复全部子项选择");
            ToggleSelectionItem(config);
            Check(config.DisplayIsChecked == false && configCheckbox.IsChecked == false && !skip.IsChecked && !keep.IsChecked && sibling.IsChecked, "再次点击父目录清除该目录选择并保留其他目录");
            ToggleSelectionItem(config);
            ToggleSelectionItem(skip);
            ToggleSelectionItem(skippedDirectory);
            Check(!skippedDirectory.IsChecked && !_workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config\SkipDir\production.log").IsChecked && keep.IsChecked && sibling.IsChecked && empty.IsChecked, "排除子目录保留其他目录及空目录选择");
            ToggleSelectionItem(skippedDirectory);
            Check(_workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config\SkipDir\production.log").IsChecked && !skip.IsChecked, "重新勾选子目录只恢复该目录选择");
            ToggleSelectionItem(skippedDirectory);
            _workspace.VerifyCommand.Execute();
            WaitForIdle(_workspace);
            Check(!_workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config\Nested\skip.cfg").IsChecked && !_workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config\SkipDir\production.log").IsChecked && _workspace.RestoreSelectionItems.First(item => item.RelativePath == @"Config2\sibling.cfg").IsChecked, "重新校验同一历史保留文件和目录的部分选择");

            _workspace.PreviewRestoreCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.RestoreEntries.Any(entry => entry.RelativePath == @"Config\Nested\keep.cfg") && _workspace.RestoreEntries.Any(entry => entry.RelativePath == @"Config2\sibling.cfg") && _workspace.RestoreEntries.Any(entry => entry.RelativePath == @"Config\Empty") && !_workspace.RestoreEntries.Any(entry => entry.RelativePath == @"Config\Nested\skip.cfg" || entry.RelativePath == @"Config\SkipDir\production.log"), "重新预览包含所选文件和空目录，不含排除文件及生产记录");
            _workspace.RestorePathSearch = "keep.cfg";
            Check(_workspace.RestoreCommand.CanExecute() && sibling.IsChecked && !_workspace.RestoreSelectionView.Cast<RestoreSelectionItemViewModel>().Any(item => item.RelativePath == sibling.RelativePath), "执行恢复前搜索不隐藏实际恢复范围或使预览失效");
            _dialogs.Confirmations.Enqueue(true);
            _workspace.RestoreCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.Message.Contains("恢复完成", StringComparison.Ordinal) && File.ReadAllText(keepPath, Encoding.UTF8) == "历史保留配置" && File.ReadAllText(siblingPath, Encoding.UTF8) == "历史相似路径配置" && Directory.Exists(emptyPath), "真实恢复所选及搜索隐藏的历史文件和空目录");
            Check(File.ReadAllText(skipPath, Encoding.UTF8) == "当前排除配置" && File.ReadAllText(productionPath, Encoding.UTF8) == "当前生产记录", "真实恢复保留排除文件和生产记录");
            _dialogs.Confirmations.Enqueue(true);
            _workspace.UndoRestoreCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.Message.Contains("已撤销", StringComparison.Ordinal) && File.ReadAllText(keepPath, Encoding.UTF8) == "当前保留配置" && File.ReadAllText(skipPath, Encoding.UTF8) == "当前排除配置" && File.ReadAllText(productionPath, Encoding.UTF8) == "当前生产记录" && !Directory.Exists(emptyPath), "撤销恢复保留排除内容并还原所选范围");
            _workspace.RestorePathSearch = string.Empty;
        }

        /// <summary>滚动到历史条目并触发真实复选框的自动化切换。</summary>
        /// <param name="item">需要操作的历史文件或目录。</param>
        private void ToggleSelectionItem(RestoreSelectionItemViewModel item)
        {
            TabItem filesTab = FindTab(_view, "历史文件") ?? throw new InvalidOperationException("未找到历史文件页");
            filesTab.IsSelected = true;
            DataGrid grid = FindHistoryGrid(_view, _workspace.RestoreSelectionView) ?? throw new InvalidOperationException("未找到历史文件表格");
            grid.ScrollIntoView(item);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            CheckBox checkbox = FindCheckBox(_view, item) ?? throw new InvalidOperationException("未找到历史条目复选框：" + item.RelativePath);
            CheckBoxAutomationPeer peer = new CheckBoxAutomationPeer(checkbox);
            IToggleProvider toggle = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle);
            toggle.Toggle();
        }

        /// <summary>使用真实 WPF 控件和命令检查显式勾选与目录覆盖语义。</summary>
        private void VerifySelectionControls()
        {
            Check(_workspace.RestoreSelectionItems.Count > 0 && !_workspace.PreviewRestoreCommand.CanExecute() && _workspace.RestoreSelectionItems.All(item => !item.IsChecked), "选择历史后默认无勾选且禁止预览");
            TabItem filesTab = FindTab(_view, "历史文件") ?? throw new InvalidOperationException("未找到历史文件页");
            filesTab.IsSelected = true;
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            ScrollViewer normalScroller = FindScroller(_view, "WorkspaceScrollViewer") ?? throw new InvalidOperationException("未找到常规窗口滚动容器");
            DataGrid normalGrid = FindHistoryGrid(_view, _workspace.RestoreSelectionView) ?? throw new InvalidOperationException("未找到常规窗口历史文件表格");
            Console.WriteLine($"常规窗口：高度={normalScroller.ActualHeight:F1}，可视区={normalScroller.ViewportHeight:F1}，内容区={normalScroller.ExtentHeight:F1}，滚动范围={normalScroller.ScrollableHeight:F1}，表格高度={normalGrid.ActualHeight:F1}");
            Check(normalGrid.ActualHeight >= 200 && normalScroller.ScrollableHeight <= 1, "常规窗口列表填满可用空间且不产生多余纵向滚动");
            RestoreSelectionItemViewModel file = _workspace.RestoreSelectionItems.First(item => !item.IsDirectory && item.RelativePath == "settings.cfg");
            RestoreSelectionItemViewModel directory = _workspace.RestoreSelectionItems.First(item => item.IsDirectory && item.RelativePath == ".");
            normalGrid.ScrollIntoView(file);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            CheckBox checkbox = FindCheckBox(_view, file) ?? throw new InvalidOperationException("未找到文件复选框");
            Check(checkbox.IsEnabled && checkbox.IsChecked == false, "只读历史表格中的文件复选框可交互");
            CheckBoxAutomationPeer peer = new CheckBoxAutomationPeer(checkbox);
            IToggleProvider toggle = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle);
            toggle.Toggle();
            Check(file.IsChecked && _workspace.PreviewRestoreCommand.CanExecute(), "实际复选框单选文件后启用预览");
            _workspace.VerifyCommand.Execute();
            WaitForIdle(_workspace);
            file = _workspace.RestoreSelectionItems.First(item => !item.IsDirectory && item.RelativePath == "settings.cfg");
            directory = _workspace.RestoreSelectionItems.First(item => item.IsDirectory && item.RelativePath == ".");
            Check(file.IsChecked && _workspace.PreviewRestoreCommand.CanExecute(), "检查同一历史完整性后保留用户文件勾选");
            directory.IsChecked = true;
            Check(file.IsChecked && file.SelectionLabel.Contains("已包含", StringComparison.Ordinal), "显式选择目录时文件显示由目录包含");
            directory.IsChecked = false;
            Check(!file.IsChecked && !directory.IsChecked, "取消目录选择时同时取消目录内文件");
            _workspace.ClearRestoreSelectionCommand.Execute();
            Check(_workspace.RestoreSelectionItems.All(item => !item.IsChecked) && !_workspace.PreviewRestoreCommand.CanExecute(), "清空选择后禁止预览");
            _workspace.SelectAllRestoreItemsCommand.Execute();
            Check(_workspace.RestoreSelectionItems.All(item => item.IsChecked) && _workspace.RestoreSelectionSummary.Contains("整目录 1 个", StringComparison.Ordinal), "显式全选标明整个目录恢复语义");
            normalGrid.ScrollIntoView(file);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            checkbox = FindCheckBox(_view, file) ?? throw new InvalidOperationException("全选后未找到文件复选框");
            Check(checkbox.IsEnabled && checkbox.IsChecked == true, "全选后真实文件复选框仍可交互");
            peer = new CheckBoxAutomationPeer(checkbox);
            toggle = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle);
            toggle.Toggle();
            Check(!file.IsChecked && _workspace.RestoreSelectionItems.Any(item => item.IsChecked), "通过真实复选框可直接排除文件并保留其他选择");
            _workspace.ClearRestoreSelectionCommand.Execute();
            file.IsChecked = true;
        }

        /// <summary>检查仅含单独文件的历史会显示去重父目录，并统一正反斜杠供目录覆盖。</summary>
        private void VerifySyntheticParents()
        {
            SnapshotHistoryEntry previous = _workspace.SelectedHistory!;
            SnapshotHistoryEntry synthetic = new SnapshotHistoryEntry
            {
                SnapshotId = Guid.NewGuid(),
                Manifest = new SnapshotManifest
                {
                    Directories = new List<string> { @"Config\Product" },
                    Files = new List<SnapshotFile>
                    {
                        new SnapshotFile { RelativePath = "config/Product/recipe.cfg" },
                        new SnapshotFile { RelativePath = @"Config\Product\other.cfg" }
                    }
                }
            };
            _workspace.History.Add(synthetic);
            _workspace.RestorePathSearch = "原历史搜索";
            _workspace.SelectedHistory = synthetic;
            Check(_workspace.RestorePathSearch.Length == 0 && _workspace.RestoreSelectionView.Cast<RestoreSelectionItemViewModel>().Count() == _workspace.RestoreSelectionItems.Count, "切换历史自动清除搜索并显示新历史全部内容");
            Check(_workspace.RestoreSelectionItems.Count(item => item.IsDirectory && string.Equals(item.RelativePath, ".", StringComparison.OrdinalIgnoreCase)) == 1 && _workspace.RestoreSelectionItems.Count(item => item.IsDirectory && string.Equals(item.RelativePath, "Config", StringComparison.OrdinalIgnoreCase)) == 1 && _workspace.RestoreSelectionItems.Count(item => item.IsDirectory && string.Equals(item.RelativePath, @"Config\Product", StringComparison.OrdinalIgnoreCase)) == 1, "历史父目录与根目录生成并按大小写去重");
            Check(_workspace.RestoreSelectionItems.All(item => !item.RelativePath.Contains('/')), "历史正斜杠路径统一为反斜杠显示和选择");
            RestoreSelectionItemViewModel parent = _workspace.RestoreSelectionItems.First(item => item.IsDirectory && string.Equals(item.RelativePath, "Config", StringComparison.OrdinalIgnoreCase));
            parent.IsChecked = true;
            Check(_workspace.RestoreSelectionItems.Where(item => !item.IsDirectory).All(item => item.IsChecked), "合成父目录勾选覆盖相同路径下的历史文件");
            _workspace.RestorePathSearch = "recipe";
            _workspace.History.Remove(synthetic);
            _workspace.SelectedHistory = previous;
            Check(_workspace.RestorePathSearch.Length == 0, "回到其他历史时清除前一历史的搜索");
        }

        /// <summary>同 ID 清单在界面显示后变化时禁止基于旧内容确认恢复。</summary>
        private void VerifyChangedDisplayedManifest()
        {
            SnapshotHistoryEntry history = _workspace.SelectedHistory!;
            string path = Path.Combine(history.SnapshotDirectory, "manifest.json");
            byte[] original = File.ReadAllBytes(path);
            try
            {
                System.Text.Json.Nodes.JsonNode json = System.Text.Json.Nodes.JsonNode.Parse(original)!;
                json["ToolVersion"] = "test-external-change";
                File.WriteAllText(path, json.ToJsonString(), new UTF8Encoding(false));
                _workspace.PreviewRestoreCommand.Execute();
                WaitForIdle(_workspace);
                Check(_workspace.Message.Contains("清单已发生变化", StringComparison.Ordinal) && !_workspace.RestoreCommand.CanExecute() && _workspace.RestoreEntries.Count == 0, "显示后历史清单变化时要求重新加载并禁止恢复");
            }
            finally
            {
                File.WriteAllBytes(path, original);
            }
        }

        /// <summary>在最小主窗口中测量历史文件勾选入口的位置与可视范围。</summary>
        private void VerifyMinimumWindow()
        {
            MainWindow window = new MainWindow(_main) { Width = 1050, Height = 650, WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            window.Show();
            TabItem tab = FindTab(window, "历史文件") ?? throw new InvalidOperationException("最小窗口未找到历史文件页");
            tab.IsSelected = true;
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(window.UpdateLayout));
            DataGrid grid = FindHistoryGrid(window, _workspace.RestoreSelectionView) ?? throw new InvalidOperationException("最小窗口未找到勾选表格");
            Check(grid.Columns[2].MinWidth >= 220 && grid.Columns[2].ActualWidth >= 220, "最小窗口中文件路径列保持可读宽度并支持水平滚动");
            Button selectAll = FindButton(window, "全选历史内容") ?? throw new InvalidOperationException("最小窗口未找到全选按钮");
            Point buttonPosition = selectAll.TranslatePoint(new Point(0, 0), window);
            ScrollViewer scroller = FindScroller(window, "WorkspaceScrollViewer") ?? throw new InvalidOperationException("最小窗口未找到工作区滚动容器");
            scroller.ScrollToEnd();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(window.UpdateLayout));
            Point gridPosition = grid.TranslatePoint(new Point(0, 0), window);
            RestoreSelectionItemViewModel file = _workspace.RestoreSelectionItems.First(item => !item.IsDirectory && item.RelativePath == "settings.cfg");
            grid.ScrollIntoView(file);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(window.UpdateLayout));
            CheckBox checkbox = FindCheckBox(window, file) ?? throw new InvalidOperationException("最小窗口未找到文件复选框");
            Point checkboxPosition = checkbox.TranslatePoint(new Point(0, 0), window);
            Console.WriteLine($"最小窗口：滚动范围={scroller.ScrollableHeight:F1}，表格 Y={gridPosition.Y:F1} 高={grid.ActualHeight:F1}，复选框 Y={checkboxPosition.Y:F1}；全选按钮初始 Y={buttonPosition.Y:F1}");
            Check(buttonPosition.Y >= 0 && buttonPosition.Y + selectAll.ActualHeight <= window.ActualHeight && scroller.ScrollableHeight > 0 && grid.ActualHeight >= 45 && checkboxPosition.Y >= 0 && checkboxPosition.Y + checkbox.ActualHeight <= window.ActualHeight, "最小窗口可滚动到恢复文件复选框");
            RenderTargetBitmap bitmap = new RenderTargetBitmap(1050, 650, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render((Visual)window.Content);
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (FileStream screenshot = File.Create(Path.Combine(_directory, "最小窗口选择.png")))
            {
                encoder.Save(screenshot);
            }
            TabItem restore = FindTab(window, "恢复预览与处理") ?? throw new InvalidOperationException("最小窗口未找到恢复页");
            restore.IsSelected = true;
            scroller.ScrollToEnd();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(window.UpdateLayout));
            Button preview = FindButton(window, "生成恢复预览") ?? throw new InvalidOperationException("最小窗口未找到恢复预览按钮");
            Point previewPosition = preview.TranslatePoint(new Point(0, 0), window);
            Check(previewPosition.Y >= 0 && previewPosition.Y + preview.ActualHeight <= window.ActualHeight, "最小窗口可滚动到恢复预览按钮");
            window.Close();
        }

        /// <summary>生成另一条真实历史，验证批量刷新、列表单选、默认选择和当前身份提示。</summary>
        private void CreateAdditionalHistory()
        {
            SoftwareProfile profile = _main.SelectedProfile!;
            IReadOnlyList<SoftwareProfile> profiles = _main.SoftwareProfiles.ToList();
            ScopeScanResult scan = _scanner.Scan(profile, profiles, CancellationToken.None);
            BackupResult created = _snapshots.Create(_library, scan, profiles, "第二次备份", "test", CancellationToken.None);
            Check(created.Success, "创建第二条真实历史以检查切换");
            List<NotifyCollectionChangedAction> historyChanges = new List<NotifyCollectionChangedAction>();
            _workspace.History.CollectionChanged += RecordHistoryChange;
            _workspace.LoadHistoryCommand.Execute();
            WaitForIdle(_workspace);
            _workspace.History.CollectionChanged -= RecordHistoryChange;
            Check(historyChanges.Count == 1 && historyChanges[0] == NotifyCollectionChangedAction.Reset, "加载历史仅发送一次集合重置通知");
            Check(_workspace.History.Count == 2 && _workspace.SelectedHistory == _workspace.History[0], "加载历史默认选择第一条");
            SnapshotHistoryEntry selected = _workspace.SelectedHistory!;
            Check(_workspace.SelectedHistoryIdentity.Contains(selected.SnapshotId.ToString("N"), StringComparison.Ordinal) && _workspace.SelectedHistoryIdentity.Contains("中国时间 UTC+8", StringComparison.Ordinal) && _workspace.SelectedHistoryIdentity.Contains(selected.CreatedUtc.AddHours(8).ToString("yyyy-MM-dd HH:mm:ss"), StringComparison.Ordinal) && _workspace.SelectedHistoryInfo.Contains(selected.Notes, StringComparison.Ordinal), "当前提示包含所选备份的中国时间、ID 和备注");
            DataGrid grid = FindHistoryGrid(_view, _workspace.History) ?? throw new InvalidOperationException("未找到历史表格");
            Check(grid.SelectionMode == DataGridSelectionMode.Single && grid.SelectionUnit == DataGridSelectionUnit.FullRow && grid.CellStyle != null && grid.RowStyle != null, "真实历史表格使用整行单选及选中样式");
            List<NotifyCollectionChangedAction> fileChanges = new List<NotifyCollectionChangedAction>();
            _workspace.RestoreSelectionItems.CollectionChanged += RecordFileChange;
            grid.SelectedItem = _workspace.History[1];
            _workspace.RestoreSelectionItems.CollectionChanged -= RecordFileChange;
            Check(fileChanges.Count == 1 && fileChanges[0] == NotifyCollectionChangedAction.Reset, "切换历史仅发送一次历史文件集合重置通知");
            Check(_workspace.SelectedHistory == _workspace.History[1] && _workspace.SelectedHistoryIdentity.Contains(_workspace.History[1].SnapshotId.ToString("N"), StringComparison.Ordinal), "通过真实表格切换后提示同步更新");
            grid.SelectedItem = selected;
            TabItem historyTab = FindTab(_view, "备份历史") ?? throw new InvalidOperationException("未找到备份历史页");
            historyTab.IsSelected = true;
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            _view.InvalidateMeasure();
            _view.Measure(new Size(1400, 800));
            _view.Arrange(new Rect(0, 0, 1400, 800));
            _view.UpdateLayout();
            Console.WriteLine("历史表格列宽：" + string.Join(", ", grid.Columns.Select(column => column.ActualWidth.ToString("F0"))));
            RenderTargetBitmap bitmap = new RenderTargetBitmap(1400, 800, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(_view);
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using FileStream screenshot = File.Create(Path.Combine(_directory, "历史选择界面.png"));
            encoder.Save(screenshot);

            // 记录整批加载历史列表时的集合通知。
            void RecordHistoryChange(object? sender, NotifyCollectionChangedEventArgs args)
            {
                historyChanges.Add(args.Action);
            }

            // 记录切换历史时文件列表的集合通知。
            void RecordFileChange(object? sender, NotifyCollectionChangedEventArgs args)
            {
                fileChanges.Add(args.Action);
            }
        }

        /// <summary>模拟启动时遇到损坏的待处理记录，确认阻断写入且允许查看历史。</summary>
        private void VerifyPendingCommands()
        {
            string pointer = Path.Combine(_paths.DataDirectory, "restore-pending.json");
            File.WriteAllText(pointer, "{damaged", new UTF8Encoding(false));
            BackupWorkspaceViewModel pending = CreateWorkspace();
            MainWindowViewModel pendingMain = new MainWindowViewModel(_logger, _paths, _catalog, _dialogs, pending);
            Check(!pending.CanModifyProfiles && !pendingMain.EditProfileCommand.CanExecute() && !pendingMain.AddProfileCommand.CanExecute(), "启动检测到损坏事务时阻止档案修改");
            Check(!pending.PreviewRestoreCommand.CanExecute() && !pending.CreateBackupCommand.CanExecute() && pending.LoadHistoryCommand.CanExecute(), "待处理状态阻止写入，保留历史查看");
            Check(!pending.ChooseLibraryCommand.CanExecute() && !pending.ReloadLibraryCommand.CanExecute() && pending.RefreshPendingCommand.CanExecute(), "待处理状态不能切换备份库，但可以重新检查");
            Check(!pending.RollbackPendingCommand.CanExecute() && pending.PendingRestoreMessage.Length > 0, "损坏记录明确显示待处理且禁止无法确认身份的还原");
            pending.LoadHistoryCommand.Execute();
            WaitForIdle(pending);
            Check(pending.SelectedHistory?.Manifest != null && !pending.ProtectHistoryCommand.CanExecute() && !pending.UnprotectHistoryCommand.CanExecute() && !pending.DeleteHistoryCommand.CanExecute(), "未完成恢复期间可查看历史但禁用保护修改和删除");
            File.Delete(pointer);
            pending.RefreshPendingCommand.Execute();
            Check(pending.CanModifyProfiles && pendingMain.EditProfileCommand.CanExecute(), "人工处理记录后重新检查可恢复档案操作");
        }

        /// <summary>使用真实快照和界面命令检查保护、拒绝删除、确认、重载及删除边界。</summary>
        private void VerifyHistoryManagement()
        {
            SoftwareProfile profile = _main.SelectedProfile!;
            IReadOnlyList<SoftwareProfile> profiles = _main.SoftwareProfiles.ToList();
            ScopeScanResult scan = _scanner.Scan(profile, profiles, CancellationToken.None);
            BackupResult created = _snapshots.Create(_library, scan, profiles, "历史管理回归", "test", CancellationToken.None);
            Check(created.Success, "创建独立历史供保护和删除界面回归");
            _workspace.LoadHistoryCommand.Execute();
            WaitForIdle(_workspace);
            SnapshotHistoryEntry entry = _workspace.History.First(item => item.Notes == "历史管理回归");
            _workspace.SelectedHistory = entry;
            Guid snapshotId = entry.SnapshotId;
            string snapshotDirectory = entry.SnapshotDirectory;
            string metadataPath = Path.Combine(snapshotDirectory, "metadata.json");
            string sourcePath = Path.Combine(profile.RootDirectory, "Config", "Nested", "keep.cfg");
            byte[] sourceBefore = File.ReadAllBytes(sourcePath);
            Check(entry.IsProtected == false && _workspace.ProtectHistoryCommand.CanExecute() && _workspace.DeleteHistoryCommand.CanExecute() && !_workspace.UnprotectHistoryCommand.CanExecute(), "新历史未保护，可标记重要或请求删除");
            TabItem historyTab = FindTab(_view, "备份历史") ?? throw new InvalidOperationException("未找到备份历史页");
            historyTab.IsSelected = true;
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            Button protectButton = FindButton(_view, "标记重要") ?? throw new InvalidOperationException("未找到标记重要按钮");
            Button unprotectButton = FindButton(_view, "解除保护") ?? throw new InvalidOperationException("未找到解除保护按钮");
            Button deleteButton = FindButton(_view, "删除备份") ?? throw new InvalidOperationException("未找到删除备份按钮");
            Check(protectButton.IsEnabled && deleteButton.IsEnabled && !unprotectButton.IsEnabled, "真实历史页中未保护记录的按钮状态与操作一致");

            _workspace.ProtectHistoryCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.SelectedHistory?.SnapshotId == snapshotId && _workspace.SelectedHistory.IsProtected == true && !_workspace.DeleteHistoryCommand.CanExecute() && _workspace.UnprotectHistoryCommand.CanExecute(), "标记重要后保留所选历史并禁用删除");
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(_view.UpdateLayout));
            Check(!protectButton.IsEnabled && !deleteButton.IsEnabled && unprotectButton.IsEnabled, "真实历史页中受保护记录禁用删除并允许解除保护");
            Check(_logger.Entries.Any(item => item.Contains("标记重要", StringComparison.Ordinal) && item.Contains(snapshotId.ToString("N"), StringComparison.Ordinal)), "重要保护成功记录操作日志及备份身份");

            BackupWorkspaceViewModel reloaded = CreateWorkspace();
            MainWindowViewModel reloadedMain = new MainWindowViewModel(_logger, _paths, _catalog, _dialogs, reloaded);
            reloaded.LoadHistoryCommand.Execute();
            WaitForIdle(reloaded);
            reloaded.SelectedHistory = reloaded.History.First(item => item.SnapshotId == snapshotId);
            Check(reloadedMain.SelectedProfile?.Id == profile.Id && reloaded.SelectedHistory.IsProtected == true && !reloaded.DeleteHistoryCommand.CanExecute(), "重新创建工作区并加载历史后重要保护仍生效");

            _dialogs.Confirmations.Enqueue(false);
            _workspace.UnprotectHistoryCommand.Execute();
            Check(_workspace.SelectedHistory?.IsProtected == true && Directory.Exists(snapshotDirectory), "取消解除保护不修改备份和保护状态");
            _dialogs.Confirmations.Enqueue(true);
            _workspace.UnprotectHistoryCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.SelectedHistory?.IsProtected == false && _workspace.DeleteHistoryCommand.CanExecute(), "确认解除重要保护后允许请求删除");

            _workspace.SelectAllRestoreItemsCommand.Execute();
            _workspace.PreviewRestoreCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.RestoreCommand.CanExecute(), "删除前可生成选中历史的恢复预览");
            _dialogs.Confirmations.Enqueue(false);
            _workspace.DeleteHistoryCommand.Execute();
            Check(Directory.Exists(snapshotDirectory) && _workspace.RestoreCommand.CanExecute(), "取消删除保留历史和原恢复预览");
            Check(_dialogs.LastConfirmation.Contains(snapshotId.ToString("N"), StringComparison.Ordinal) && _dialogs.LastConfirmation.Contains("不可撤销", StringComparison.Ordinal) && _dialogs.LastConfirmation.Contains(_library, StringComparison.Ordinal), "删除确认展示备份身份、库及不可撤销提示");

            string metadataBeforeChange = File.ReadAllText(metadataPath, Encoding.UTF8);
            Check(metadataBeforeChange.Contains("历史管理回归", StringComparison.Ordinal), "备份元信息包含当前确认备注");
            File.WriteAllText(metadataPath, metadataBeforeChange.Replace("历史管理回归", "外部修改备注", StringComparison.Ordinal), new UTF8Encoding(false));
            _dialogs.Confirmations.Enqueue(true);
            _workspace.DeleteHistoryCommand.Execute();
            WaitForIdle(_workspace);
            Check(Directory.Exists(snapshotDirectory) && _workspace.SelectedHistory?.Notes == "外部修改备注", "选中后外部修改备注且保护状态未变时拒绝删除并重载");

            string manifestPath = Path.Combine(snapshotDirectory, "manifest.json");
            string manifestBeforeChange = File.ReadAllText(manifestPath, Encoding.UTF8);
            Check(manifestBeforeChange.Contains("\"ToolVersion\": \"test\"", StringComparison.Ordinal), "测试快照清单包含预期版本");
            File.WriteAllText(manifestPath, manifestBeforeChange.Replace("\"ToolVersion\": \"test\"", "\"ToolVersion\": \"external\"", StringComparison.Ordinal), new UTF8Encoding(false));
            _dialogs.Confirmations.Enqueue(true);
            _workspace.DeleteHistoryCommand.Execute();
            WaitForIdle(_workspace);
            Check(Directory.Exists(snapshotDirectory) && _workspace.SelectedHistory?.Manifest?.ToolVersion == "external", "同 ID 快照清单变化时拒绝删除并显示重新加载后的内容");

            string externalMetadata = File.ReadAllText(metadataPath, Encoding.UTF8);
            File.WriteAllText(metadataPath, externalMetadata.Replace("外部修改备注", "二次外部修改", StringComparison.Ordinal), new UTF8Encoding(false));
            _workspace.ProtectHistoryCommand.Execute();
            WaitForIdle(_workspace);
            Check(_workspace.SelectedHistory?.IsProtected == false && _workspace.SelectedHistory.Notes == "二次外部修改", "选中后外部修改备注时拒绝基于旧内容设置保护并刷新历史");

            BackupResult protectedElsewhere = _snapshots.SetProtection(_library, profile.Id, snapshotId, false, true, _workspace.SelectedHistory!.Revision, profiles);
            Check(protectedElsewhere.Success && _workspace.SelectedHistory?.IsProtected == false, "模拟确认前保护状态被其他操作改变");
            _dialogs.Confirmations.Enqueue(true);
            _workspace.DeleteHistoryCommand.Execute();
            WaitForIdle(_workspace);
            Check(Directory.Exists(snapshotDirectory) && _workspace.SelectedHistory?.IsProtected == true && !_workspace.DeleteHistoryCommand.CanExecute(), "删除时重查保护状态并拒绝过期操作");
            Check(_logger.Warnings.Any(item => item.Contains(snapshotId.ToString("N"), StringComparison.Ordinal)), "拒绝删除记录告警及备份身份");

            _dialogs.Confirmations.Enqueue(true);
            _workspace.UnprotectHistoryCommand.Execute();
            WaitForIdle(_workspace);
            byte[] metadata = File.ReadAllBytes(metadataPath);
            File.WriteAllText(metadataPath, "{damaged", new UTF8Encoding(false));
            _workspace.LoadHistoryCommand.Execute();
            WaitForIdle(_workspace);
            _workspace.SelectedHistory = _workspace.History.First(item => item.SnapshotId == snapshotId);
            Check(_workspace.SelectedHistory.IsProtected == null && !_workspace.DeleteHistoryCommand.CanExecute() && !_workspace.ProtectHistoryCommand.CanExecute() && !_workspace.UnprotectHistoryCommand.CanExecute(), "元信息损坏时保护状态未知，禁止删除和编辑保护");
            File.WriteAllBytes(metadataPath, metadata);
            _workspace.LoadHistoryCommand.Execute();
            WaitForIdle(_workspace);
            _workspace.SelectedHistory = _workspace.History.First(item => item.SnapshotId == snapshotId);

            _dialogs.Confirmations.Enqueue(true);
            _workspace.DeleteHistoryCommand.Execute();
            WaitForIdle(_workspace);
            Check(!Directory.Exists(snapshotDirectory) && _workspace.History.All(item => item.SnapshotId != snapshotId) && _workspace.SelectedHistory == null && !_workspace.RestoreCommand.CanExecute(), "确认删除只移除所选历史并清除选择和恢复预览");
            Check(sourceBefore.SequenceEqual(File.ReadAllBytes(sourcePath)), "手动删除历史不修改受管软件文件");
            Check(_logger.Entries.Any(item => item.Contains("删除备份", StringComparison.Ordinal) && item.Contains(snapshotId.ToString("N"), StringComparison.Ordinal)), "删除成功记录操作日志及备份身份");
        }

        /// <summary>通过主窗口编辑回调保存 exe 排除规则，保持真实保存和上下文刷新链路。</summary>
        /// <param name="draft">主窗口提供的独立草稿。</param>
        /// <param name="profiles">当前档案集合。</param>
        /// <param name="save">真实主窗口保存回调。</param>
        private void ExcludeExecutables(SoftwareProfile draft, IReadOnlyList<SoftwareProfile> profiles, Func<SoftwareProfile, ProfileSaveResult> save)
        {
            draft.Scope.ExcludedPatterns.Add("*.exe");
            Check(save(draft).Success, "通过真实主窗口编辑回调保存排除规则");
        }

        /// <summary>识别真实预览阻断条目。</summary>
        /// <param name="entry">预览项。</param>
        /// <returns>阻断时为 true。</returns>
        private static bool IsBlocked(ScopeEntry entry)
        {
            return entry.Disposition == ScopeEntryDisposition.Blocked;
        }

        /// <summary>递归查找已加载 WPF 视图中的指定标签页。</summary>
        /// <param name="element">视图中的逻辑元素。</param>
        /// <param name="header">需要检查的标签文本。</param>
        /// <returns>找到指定标签时为 true。</returns>
        private static bool HasTab(DependencyObject element, string header)
        {
            if (element is TabItem tab && string.Equals(tab.Header as string, header, StringComparison.Ordinal))
            {
                return true;
            }
            foreach (object child in LogicalTreeHelper.GetChildren(element))
            {
                if (child is DependencyObject dependencyObject && HasTab(dependencyObject, header))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>递归查找绑定到历史集合的表格。</summary>
        /// <param name="element">视图逻辑节点。</param>
        /// <param name="history">历史列表集合。</param>
        /// <returns>找到的表格，找不到时为 null。</returns>
        private static DataGrid? FindHistoryGrid(DependencyObject element, object history)
        {
            if (element is DataGrid grid && ReferenceEquals(grid.ItemsSource, history))
            {
                return grid;
            }
            foreach (object child in LogicalTreeHelper.GetChildren(element))
            {
                if (child is DependencyObject dependencyObject)
                {
                    DataGrid? found = FindHistoryGrid(dependencyObject, history);
                    if (found != null)
                    {
                        return found;
                    }
                }
            }
            return null;
        }

        /// <summary>在已加载的可视树中按条目查找可交互的复选框。</summary>
        /// <param name="element">可视节点。</param>
        /// <param name="item">目标恢复选择条目。</param>
        /// <returns>匹配复选框，找不到时为 null。</returns>
        private static CheckBox? FindCheckBox(DependencyObject element, RestoreSelectionItemViewModel item)
        {
            if (element is CheckBox checkbox && ReferenceEquals(checkbox.DataContext, item))
            {
                return checkbox;
            }
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            {
                CheckBox? found = FindCheckBox(VisualTreeHelper.GetChild(element, index), item);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        /// <summary>按标题查找用于离屏渲染的标签页。</summary>
        /// <param name="element">视图逻辑节点。</param>
        /// <param name="header">标签标题。</param>
        /// <returns>匹配标签页，找不到时为 null。</returns>
        private static TabItem? FindTab(DependencyObject element, string header)
        {
            if (element is TabItem tab && string.Equals(tab.Header as string, header, StringComparison.Ordinal))
            {
                return tab;
            }
            foreach (object child in LogicalTreeHelper.GetChildren(element))
            {
                if (child is DependencyObject dependencyObject)
                {
                    TabItem? found = FindTab(dependencyObject, header);
                    if (found != null)
                    {
                        return found;
                    }
                }
            }
            return null;
        }

        /// <summary>按内容查找主窗口中的操作按钮。</summary>
        /// <param name="element">视图逻辑节点。</param>
        /// <param name="content">按钮文本。</param>
        /// <returns>匹配按钮，找不到时为 null。</returns>
        private static Button? FindButton(DependencyObject element, string content)
        {
            if (element is Button button && string.Equals(button.Content as string, content, StringComparison.Ordinal))
            {
                return button;
            }
            foreach (object child in LogicalTreeHelper.GetChildren(element))
            {
                if (child is DependencyObject dependencyObject)
                {
                    Button? found = FindButton(dependencyObject, content);
                    if (found != null)
                    {
                        return found;
                    }
                }
            }
            return null;
        }

        /// <summary>按名称查找主窗口中的工作区滚动容器。</summary>
        /// <param name="element">视图逻辑节点。</param>
        /// <param name="name">滚动容器名称。</param>
        /// <returns>匹配容器，找不到时为 null。</returns>
        private static ScrollViewer? FindScroller(DependencyObject element, string name)
        {
            if (element is ScrollViewer scroller && string.Equals(scroller.Name, name, StringComparison.Ordinal))
            {
                return scroller;
            }
            foreach (object child in LogicalTreeHelper.GetChildren(element))
            {
                if (child is DependencyObject dependencyObject)
                {
                    ScrollViewer? found = FindScroller(dependencyObject, name);
                    if (found != null)
                    {
                        return found;
                    }
                }
            }
            return null;
        }

        /// <summary>断言失败时保留所有临时数据并终止；成功记录检查。</summary>
        /// <param name="condition">实际行为。</param>
        /// <param name="description">检查说明。</param>
        private void Check(bool condition, string description)
        {
            if (!condition)
            {
                throw new InvalidOperationException("FAIL: " + description + "; workspace=" + _workspace?.Message);
            }
            _checks.Add(description);
            Console.WriteLine("PASS: " + description);
        }
    }

    /// <summary>队列式无窗口交互，未安排的调用立即使测试失败。</summary>
    internal sealed class FakeDialogs : IUserDialogs
    {
        internal Queue<string?> Folders { get; } = new Queue<string?>();
        internal Queue<bool> Confirmations { get; } = new Queue<bool>();
        internal string LastConfirmation { get; private set; } = string.Empty;
        internal Action<SoftwareProfile, IReadOnlyList<SoftwareProfile>, Func<SoftwareProfile, ProfileSaveResult>>? EditAction { get; set; }
        /// <summary>返回安排的本地目录。</summary>
        /// <param name="title">标题。</param>
        /// <param name="initialDirectory">原初始目录。</param>
        /// <returns>测试目录或取消。</returns>
        public string? ChooseFolder(string title, string? initialDirectory)
        {
            return Folders.Dequeue();
        }
        /// <summary>拒绝本宿主未使用的文件选择。</summary>
        /// <param name="title">标题。</param>
        /// <param name="initialDirectory">初始目录。</param>
        /// <param name="multiple">是否多选。</param>
        /// <param name="executableOnly">是否只选程序。</param>
        /// <returns>本测试不调用此方法。</returns>
        public string[] ChooseFiles(string title, string? initialDirectory, bool multiple, bool executableOnly)
        {
            throw new InvalidOperationException("未安排文件选择");
        }
        /// <summary>返回安排的确认结果。</summary>
        /// <param name="message">确认内容。</param>
        /// <param name="title">标题。</param>
        /// <returns>测试确认结果。</returns>
        public bool Confirm(string message, string title)
        {
            LastConfirmation = message;
            return Confirmations.Dequeue();
        }
        /// <summary>拒绝正常流程不应出现的提示框。</summary>
        /// <param name="message">提示内容。</param>
        /// <param name="title">标题。</param>
        public void ShowMessage(string message, string title)
        {
            throw new InvalidOperationException(title + ": " + message);
        }
        /// <summary>转交具名编辑回调，保留真实主窗口保存方法。</summary>
        /// <param name="draft">草稿。</param>
        /// <param name="existingProfiles">当前档案。</param>
        /// <param name="saveProfile">保存回调。</param>
        public void EditProfile(SoftwareProfile draft, IReadOnlyList<SoftwareProfile> existingProfiles, Func<SoftwareProfile, ProfileSaveResult> saveProfile)
        {
            EditAction!(draft, existingProfiles, saveProfile);
        }
    }

    /// <summary>保留技术错误、警告及操作，不写正式日志目录。</summary>
    internal sealed class MemoryLogger : IApplicationLogger
    {
        internal List<Exception> Errors { get; } = new List<Exception>();
        internal List<string> Warnings { get; } = new List<string>();
        internal List<string> Entries { get; } = new List<string>();
        /// <summary>记录运行消息。</summary>
        /// <param name="message">消息。</param>
        public void WriteLogInfo(string message)
        {
            Entries.Add(message);
        }
        /// <summary>记录诊断消息。</summary>
        /// <param name="message">消息。</param>
        public void WriteLogDebug(string message)
        {
            Entries.Add(message);
        }
        /// <summary>记录警告。</summary>
        /// <param name="message">消息。</param>
        public void WriteLogWarn(string message)
        {
            Warnings.Add(message);
        }
        /// <summary>记录技术异常。</summary>
        /// <param name="message">消息。</param>
        /// <param name="exception">异常。</param>
        public void WriteLogError(string message, Exception exception)
        {
            Errors.Add(exception);
        }
        /// <summary>记录致命异常。</summary>
        /// <param name="message">消息。</param>
        /// <param name="exception">异常。</param>
        public void WriteLogFatal(string message, Exception exception)
        {
            Errors.Add(exception);
        }
        /// <summary>记录成功用户操作。</summary>
        /// <param name="message">消息。</param>
        public void WriteLogModify(string message)
        {
            Entries.Add(message);
        }
    }
}
