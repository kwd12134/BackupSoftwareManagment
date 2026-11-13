using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;
using BackupSoftwareManagment.Core.Storage;

namespace BackupSoftwareManagment.Tests
{
    /// <summary>验证真实范围扫描、只读快照与故障边界；所有写入只发生于本次 GUID 测试目录。</summary>
    internal sealed class BackupRegressionTests
    {
        private readonly string _directory;
        private readonly string _dataDirectory;
        private readonly ProfileValidator _profileValidator;
        private readonly ScopeScanner _scanner;
        private readonly BackupLibraryValidator _libraryValidator;
        private readonly SnapshotService _snapshots;
        private string _progressLibrary = string.Empty;
        private SoftwareProfile? _progressProfile;
        private CancellationTokenSource? _progressCancellation;
        private bool _progressInjected;
        private int _passed;

        /// <summary>绑定独立备份测试目录并构造真实服务，不创建任何现场目录。</summary>
        /// <param name="directory">当前 GUID 验证目录内的专用子目录。</param>
        internal BackupRegressionTests(string directory)
        {
            _directory = directory;
            _dataDirectory = Path.Combine(directory, "tool-data");
            Directory.CreateDirectory(_dataDirectory);
            _profileValidator = new ProfileValidator(_dataDirectory);
            _scanner = new ScopeScanner(_profileValidator);
            _libraryValidator = new BackupLibraryValidator(_profileValidator, _dataDirectory);
            _snapshots = new SnapshotService(_scanner, _libraryValidator);
        }

        /// <summary>依次运行扫描与快照的真实文件回归，失败时保留现场并立即报告。</summary>
        /// <returns>本类实际通过的具名检查数量。</returns>
        internal int Run()
        {
            VerifyBackupSettings();
            VerifyScopeSelection();
            VerifyPatternSemantics();
            VerifyExecutableBlocking();
            VerifyScanCancellation();
            VerifySourceFileLocks();
            VerifyLibraryBoundaries();
            VerifySnapshotRoundTrip();
            VerifyStalePreview();
            VerifyCanonicalPreview();
            VerifySnapshotCorruption();
            VerifyLibraryLock();
            VerifyCancelledStaging();
            VerifySourceChangesDuringCopy();
            VerifyAssociatedProcessIdentity();
            return _passed;
        }

        /// <summary>验证备份库设置的真实重载、原始字节版本冲突、损坏保护及主文件缺失恢复线索。</summary>
        private void VerifyBackupSettings()
        {
            string directory = Path.Combine(_directory, "settings-round-trip");
            BackupSettingsStore store = new BackupSettingsStore(directory);
            BackupSettingsResult initial = store.Load();
            Check(initial.Success && initial.LibraryDirectory.Length == 0 && initial.Revision.Length == 0 && !Directory.Exists(directory), "设置首次加载为空且保持纯读");
            string firstLibrary = CreateLibrary("settings-library-one");
            string secondLibrary = CreateLibrary("settings-library-two");
            BackupSettingsResult first = store.Save(firstLibrary, initial.Revision);
            string primary = Path.Combine(directory, "settings.json");
            byte[] firstBytes = File.ReadAllBytes(primary);
            BackupSettingsResult loaded = new BackupSettingsStore(directory).Load();
            Check(first.Success && loaded.Success && loaded.LibraryDirectory == firstLibrary && loaded.Revision == Convert.ToHexString(SHA256.HashData(firstBytes)), "设置保存后可由新实例重载并校验原始字节版本");
            BackupSettingsResult second = store.Save(secondLibrary, loaded.Revision);
            string previous = primary + ".previous";
            Check(second.Success && File.ReadAllBytes(previous).SequenceEqual(firstBytes) && store.Load().LibraryDirectory == secondLibrary, "设置再次保存保留上一版本并更新库路径");

            File.AppendAllText(primary, Environment.NewLine, new UTF8Encoding(false));
            byte[] externalBytes = File.ReadAllBytes(primary);
            byte[] previousBytes = File.ReadAllBytes(previous);
            BackupSettingsResult stale = store.Save(firstLibrary, second.Revision);
            Check(!stale.Success && externalBytes.SequenceEqual(File.ReadAllBytes(primary)) && previousBytes.SequenceEqual(File.ReadAllBytes(previous)), "设置外部字节变化拒绝旧版本覆盖且保留上一版本");

            File.WriteAllText(primary, "{broken-settings", new UTF8Encoding(false));
            byte[] invalidBytes = File.ReadAllBytes(primary);
            BackupSettingsResult invalid = store.Load();
            BackupSettingsResult blockedSave = store.Save(firstLibrary, second.Revision);
            Check(!invalid.Success && !blockedSave.Success && invalidBytes.SequenceEqual(File.ReadAllBytes(primary)) && previousBytes.SequenceEqual(File.ReadAllBytes(previous)), "坏设置 JSON 加载与保存均失败且不覆盖现有字节");
            VerifySettingsRecoveryArtifact("settings-missing-previous", "settings.json.previous", firstLibrary);
            VerifySettingsRecoveryArtifact("settings-missing-previous-case", "SETTINGS.JSON.PREVIOUS", firstLibrary);
            VerifySettingsRecoveryArtifact("settings-missing-temporary", "settings.json.uncommitted.tmp", firstLibrary);
        }

        /// <summary>只保留指定恢复线索时核对设置不会被当作首次使用或覆盖建立。</summary>
        /// <param name="name">独立场景名称。</param>
        /// <param name="artifactName">上一版本或临时文件名称。</param>
        /// <param name="library">已验证的测试库目录。</param>
        private void VerifySettingsRecoveryArtifact(string name, string artifactName, string library)
        {
            string directory = Path.Combine(_directory, name);
            Directory.CreateDirectory(directory);
            string artifact = Path.Combine(directory, artifactName);
            File.WriteAllText(artifact, "需要人工核对的恢复线索", new UTF8Encoding(false));
            byte[] bytes = File.ReadAllBytes(artifact);
            BackupSettingsStore store = new BackupSettingsStore(directory);
            BackupSettingsResult loaded = store.Load();
            BackupSettingsResult saved = store.Save(library, string.Empty);
            Check(!loaded.Success && !saved.Success && !File.Exists(Path.Combine(directory, "settings.json")) && File.ReadAllBytes(artifact).SequenceEqual(bytes), artifactName + " 存在而主设置缺失时阻止初始化覆盖并保留线索");
        }

        /// <summary>验证单文件、目录递归、重复包含、空目录、后续新文件和显式排除优先。</summary>
        private void VerifyScopeSelection()
        {
            SoftwareProfile profile = CreateProfile("selection");
            WriteSource(profile, "single.cfg", "single");
            WriteSource(profile, @"Config\main.cfg", "main");
            WriteSource(profile, @"Config\Nested\child.cfg", "child");
            WriteSource(profile, @"Config\Nested\excluded.cfg", "excluded");
            Directory.CreateDirectory(Path.Combine(profile.RootDirectory, "Config", "Empty"));
            profile.Scope.IncludedFiles.AddRange(new[] { "single.cfg", @"Config\main.cfg", @"Config\Nested\excluded.cfg" });
            profile.Scope.IncludedDirectories.AddRange(new[] { "Config", @"Config\Nested" });
            profile.Scope.ExcludedPaths.Add(@"Config\Nested\excluded.cfg");

            ScopeScanResult scan = Scan(profile);
            Check(scan.Success && scan.CanBackup, "单文件与目录组合扫描成功且可备份");
            Check(IncludedFiles(scan).SequenceEqual(new[] { @"Config\main.cfg", @"Config\Nested\child.cfg", "single.cfg" }, StringComparer.OrdinalIgnoreCase), "目录递归与单文件形成准确、去重且排序的选集");
            Check(scan.Entries.Count == scan.Entries.Select(GetRelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count(), "嵌套目录和单文件重复选择不会重复生成条目");
            Check(HasEntry(scan, @"Config\Empty", ScopeEntryKind.Directory, ScopeEntryDisposition.Included), "实际空目录保留为纳入条目");
            Check(HasEntry(scan, @"Config\Nested\excluded.cfg", ScopeEntryKind.File, ScopeEntryDisposition.Excluded), "显式排除优先于重复包含");
            Check(scan.FileCount == 3 && scan.TotalBytes == IncludedBytes(profile, scan), "预览文件数和总字节对应真实纳入文件");
            Check(IncludedHashesMatch(profile, scan), "预览 SHA-256 对应真实文件字节");

            profile.Name = "界面随后修改的名称";
            profile.Scope.ExcludedPatterns.Add("*.later");
            Check(scan.Profile.Name != profile.Name && !scan.Profile.Scope.ExcludedPatterns.Contains("*.later"), "扫描结果冻结档案及范围副本");
            WriteSource(profile, @"Config\new.cfg", "new file");
            ScopeScanResult next = Scan(profile);
            Check(next.CanBackup && next.FileCount == 4 && HasEntry(next, @"Config\new.cfg", ScopeEntryKind.File, ScopeEntryDisposition.Included), "递归目录下一次扫描纳入新生成文件");
        }

        /// <summary>验证无分隔符规则按任意层文件名匹配，带分隔符规则从根锚定且星号不跨目录段。</summary>
        private void VerifyPatternSemantics()
        {
            SoftwareProfile profile = CreateProfile("patterns");
            WriteSource(profile, "root.log", "log");
            WriteSource(profile, @"Config\nested.log", "log");
            WriteSource(profile, @"Config\top.cfg", "top");
            WriteSource(profile, @"Config\Deep\inner.cfg", "deep");
            WriteSource(profile, @"Other\Config\top.cfg", "other");
            WriteSource(profile, "keep.txt", "keep");
            profile.Scope.IncludedDirectories.Add(".");
            profile.Scope.ExcludedPatterns.Add("*.log");
            ScopeScanResult basename = Scan(profile);
            Check(HasEntry(basename, "root.log", ScopeEntryKind.File, ScopeEntryDisposition.Excluded) && HasEntry(basename, @"Config\nested.log", ScopeEntryKind.File, ScopeEntryDisposition.Excluded), "无分隔符 *.log 在根和任意子目录按文件名匹配");
            Check(HasEntry(basename, "keep.txt", ScopeEntryKind.File, ScopeEntryDisposition.Included), "文件名排除规则不误排无关扩展名");

            profile.Scope.ExcludedPatterns.Add(@"Config\*.cfg");
            ScopeScanResult anchored = Scan(profile);
            Check(HasEntry(anchored, @"Config\top.cfg", ScopeEntryKind.File, ScopeEntryDisposition.Excluded), "含分隔符规则匹配根目录指定位置");
            Check(HasEntry(anchored, @"Other\Config\top.cfg", ScopeEntryKind.File, ScopeEntryDisposition.Included), "含分隔符规则不会从任意中间目录开始匹配");
            Check(HasEntry(anchored, @"Config\Deep\inner.cfg", ScopeEntryKind.File, ScopeEntryDisposition.Included), "通配星号不跨目录分隔符匹配深层文件");
        }

        /// <summary>目录扫描遇到未排除的程序必须阻断；用户显式排除后才允许备份其他内容。</summary>
        private void VerifyExecutableBlocking()
        {
            SoftwareProfile profile = CreateProfile("executables");
            WriteSource(profile, "settings.cfg", "settings");
            WriteSource(profile, "fixture.exe", "仅为文本夹具，从不启动");
            WriteSource(profile, @"Sub\helper.EXE", "也不启动");
            profile.Scope.IncludedDirectories.Add(".");
            ScopeScanResult blocked = Scan(profile);
            Check(!blocked.CanBackup && HasEntry(blocked, "fixture.exe", ScopeEntryKind.File, ScopeEntryDisposition.Blocked), "目录包含未排除 exe 时预览明确阻断");
            profile.Scope.ExcludedPatterns.Add("*.exe");
            ScopeScanResult excluded = Scan(profile);
            Check(excluded.Success && excluded.CanBackup && excluded.FileCount == 1, "显式 *.exe 排除后可以备份其余配置");
            Check(HasEntry(excluded, @"Sub\helper.EXE", ScopeEntryKind.File, ScopeEntryDisposition.Excluded), "exe 排除按大小写不敏感规则作用于子目录");
        }

        /// <summary>验证扫描响应预取消令牌，不返回可备份的半份结果。</summary>
        private void VerifyScanCancellation()
        {
            SoftwareProfile profile = CreateProfile("scan-cancel");
            WriteSource(profile, "data.cfg", "cancel fixture");
            profile.Scope.IncludedDirectories.Add(".");
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            bool cancelled = false;
            try
            {
                _scanner.Scan(profile, new[] { profile }, cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Check(cancelled, "扫描预取消令牌抛出取消而不返回成功半份范围");

            using CancellationTokenSource duringScan = new CancellationTokenSource();
            _progressCancellation = duringScan;
            _progressInjected = false;
            cancelled = false;
            try
            {
                _scanner.Scan(profile, new[] { profile }, duringScan.Token, new InlineProgress(CancelDuringFileHash));
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Check(_progressInjected && cancelled, "扫描进入真实文件哈希进度后响应取消");
            _progressCancellation = null;
        }

        /// <summary>以真实独占文件句柄验证排除内容不被读取，未排除占用文件的技术失败向上传播。</summary>
        private void VerifySourceFileLocks()
        {
            SoftwareProfile profile = CreateProfile("source-file-locks");
            WriteSource(profile, "settings.cfg", "visible");
            WriteSource(profile, @"Logs\busy.log", "excluded and locked");
            profile.Scope.IncludedDirectories.Add(".");
            profile.Scope.ExcludedPaths.Add("Logs");
            using (FileStream excludedLock = new FileStream(Path.Combine(profile.RootDirectory, "Logs", "busy.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ScopeScanResult scan = Scan(profile);
                Check(scan.CanBackup && scan.FileCount == 1 && HasEntry(scan, "Logs", ScopeEntryKind.Directory, ScopeEntryDisposition.Excluded), "排除目录不读取其内部被独占的文件");
            }

            using FileStream includedLock = new FileStream(Path.Combine(profile.RootDirectory, "settings.cfg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            bool propagated = false;
            try
            {
                Scan(profile);
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) == 32 || (exception.HResult & 0xFFFF) == 33)
            {
                propagated = true;
            }

            Check(propagated, "未排除文件被独占时技术读取失败不伪报成功");
        }

        /// <summary>验证库路径与软件和工具数据不重叠，单纯校验不会创建不存在的备份库。</summary>
        private void VerifyLibraryBoundaries()
        {
            SoftwareProfile profile = CreateProfile("library-boundary");
            IReadOnlyList<SoftwareProfile> profiles = new[] { profile };
            Directory.CreateDirectory(Path.Combine(profile.RootDirectory, "backups"));
            Directory.CreateDirectory(Path.Combine(_dataDirectory, "backups"));
            Check(!_libraryValidator.Validate(profile.RootDirectory, profiles, out _).IsValid, "备份库不能等于软件源目录");
            Check(!_libraryValidator.Validate(Path.Combine(profile.RootDirectory, "backups"), profiles, out _).IsValid, "备份库不能位于软件源目录内");
            Check(!_libraryValidator.Validate(Path.GetDirectoryName(profile.RootDirectory)!, profiles, out _).IsValid, "备份库不能是软件源目录的祖先");
            Check(!_libraryValidator.Validate(_dataDirectory, profiles, out _).IsValid, "备份库不能等于工具数据目录");
            Check(!_libraryValidator.Validate(Path.Combine(_dataDirectory, "backups"), profiles, out _).IsValid, "备份库不能位于工具数据目录内");
            string library = Path.Combine(_directory, "library-not-created");
            ValidationResult valid = _libraryValidator.Validate(library, profiles, out string normalized);
            Check(!valid.IsValid && !Directory.Exists(library), "不存在的备份库校验失败且不创建目录");
            SnapshotHistoryResult empty = _snapshots.LoadHistory(library, profile.Id);
            Check(!empty.Success && !Directory.Exists(library), "读取不存在库的历史明确失败且不创建目录");
            Directory.CreateDirectory(library);
            valid = _libraryValidator.Validate(library, profiles, out normalized);
            Check(valid.IsValid && normalized == library, "现有独立本地库校验成功并返回规范化路径");
            empty = _snapshots.LoadHistory(library, profile.Id);
            Check(empty.Success && empty.Entries.Count == 0 && !Directory.EnumerateFileSystemEntries(library).Any(), "现有空库读取历史返回空集合且不生成锁或目录");
        }

        /// <summary>验证真实复制与哈希往返，源字节不变，并确认历史不依赖后续源文件与档案变更。</summary>
        private void VerifySnapshotRoundTrip()
        {
            SnapshotFixture fixture = CreateSnapshot("round-trip");
            SnapshotManifest manifest = fixture.Entry.Manifest!;
            Check(manifest.ProfileId == fixture.Profile.Id && manifest.SourceRoot == fixture.Profile.RootDirectory && manifest.ProfileName == fixture.Profile.Name, "成功清单冻结档案 ID、名称和源目录");
            Check(fixture.Entry.FileCount == 2 && fixture.Entry.TotalBytes == fixture.SourceBytes.Sum(GetByteLength), "历史文件数和总大小与真实源文件对应");
            bool filesMatch = true;
            foreach (SnapshotFile file in manifest.Files)
            {
                byte[] payload = File.ReadAllBytes(Path.Combine(fixture.SnapshotDirectory, "payload", file.RelativePath));
                filesMatch = filesMatch && payload.SequenceEqual(fixture.SourceBytes[file.RelativePath]) && Convert.ToHexString(SHA256.HashData(payload)) == file.Sha256 && payload.LongLength == file.Length;
            }

            Check(filesMatch, "payload 文件字节、清单大小和 SHA-256 完整往返");
            Check(Directory.Exists(Path.Combine(fixture.SnapshotDirectory, "payload", "Empty")) && manifest.Directories.Contains("Empty", StringComparer.OrdinalIgnoreCase), "成功快照保留实际空目录");
            Check(SourceBytesMatch(fixture), "成功备份不改变任何源文件字节");
            Check(_snapshots.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, "完整快照通过只读 Verify");

            byte[] frozenManifest = File.ReadAllBytes(fixture.ManifestPath);
            byte[] frozenMetadata = File.ReadAllBytes(Path.Combine(fixture.SnapshotDirectory, "metadata.json"));
            fixture.Profile.Name = "备份完成后改名";
            fixture.Profile.Scope.ExcludedPatterns.Add("*.cfg");
            WriteSource(fixture.Profile, "settings.cfg", "源数据随后更新，不属于旧快照");
            Directory.Move(fixture.Profile.RootDirectory, fixture.Profile.RootDirectory + "-moved");
            SnapshotHistoryResult history = _snapshots.LoadHistory(fixture.Library, fixture.Profile.Id);
            Check(history.Success && history.Entries.Count == 1 && history.Entries[0].Manifest!.ProfileName != fixture.Profile.Name, "源目录离线及当前档案改名后仍读取冻结历史");
            Check(_snapshots.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, "Verify 只检查快照，不依赖当前源目录在线或内容相同");
            Check(frozenManifest.SequenceEqual(File.ReadAllBytes(fixture.ManifestPath)) && frozenMetadata.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.SnapshotDirectory, "metadata.json"))), "历史读取和 Verify 不改写清单、备注或人工验证状态");
            string relocatedData = Path.Combine(fixture.Profile.RootDirectory, "new-tool-data");
            ProfileValidator relocatedValidator = new ProfileValidator(relocatedData);
            SnapshotService relocatedService = new SnapshotService(new ScopeScanner(relocatedValidator), new BackupLibraryValidator(relocatedValidator, relocatedData));
            SnapshotHistoryResult relocatedHistory = relocatedService.LoadHistory(fixture.Library, fixture.Profile.Id);
            Check(relocatedHistory.Success && relocatedHistory.Entries.Count == 1 && relocatedHistory.Entries[0].Manifest != null && relocatedService.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, "当前工具数据目录位于历史源路径下也不使冻结历史失效");
        }

        /// <summary>用相同长度和时间戳的内容变化及目录新增文件验证预览失效判断。</summary>
        private void VerifyStalePreview()
        {
            SoftwareProfile profile = CreateProfile("stale-preview");
            WriteSource(profile, "settings.cfg", "before");
            profile.Scope.IncludedDirectories.Add(".");
            ScopeScanResult preview = Scan(profile);
            string file = Path.Combine(profile.RootDirectory, "settings.cfg");
            DateTime time = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "AFTER!", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(file, time);
            string library = CreateLibrary("stale-library");
            BackupResult changed = _snapshots.Create(library, preview, new[] { profile }, "", "test", CancellationToken.None);
            Check(!changed.Success, "源文件长度和时间戳不变但内容已变时拒绝旧预览");
            Check(_snapshots.LoadHistory(library, profile.Id).Entries.Count == 0, "旧预览失败不生成成功历史");

            preview = Scan(profile);
            WriteSource(profile, "appeared.cfg", "new");
            BackupResult added = _snapshots.Create(library, preview, new[] { profile }, "", "test", CancellationToken.None);
            Check(!added.Success, "扫描后范围目录新增文件使预览失效");

            using CancellationTokenSource cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            bool cancelled = false;
            try
            {
                _snapshots.Create(library, Scan(profile), new[] { profile }, "", "test", cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Check(cancelled, "备份响应预取消令牌且不返回成功");
        }

        /// <summary>验证合法非规范写法按规范化值比较，同时真正修改包含范围仍使预览过期。</summary>
        private void VerifyCanonicalPreview()
        {
            SoftwareProfile profile = CreateProfile("canonical-preview");
            WriteSource(profile, @"Config\recipe.cfg", "canonical");
            WriteSource(profile, @"Config\another.cfg", "not initially included");
            profile.RootDirectory += Path.DirectorySeparatorChar;
            profile.Scope.IncludedFiles.Add("Config/recipe.cfg");
            string library = CreateLibrary("canonical-library");
            ScopeScanResult preview = Scan(profile);
            BackupResult saved = _snapshots.Create(library, preview, new[] { profile }, "", "test", CancellationToken.None);
            Check(saved.Success, "尾分隔符根目录及正斜杠包含文件按规范化语义创建成功");
            preview = Scan(profile);
            profile.Scope.IncludedFiles.Add("Config/another.cfg");
            BackupResult changed = _snapshots.Create(library, preview, new[] { profile }, "", "test", CancellationToken.None);
            Check(!changed.Success && _snapshots.LoadHistory(library, profile.Id).Entries.Count == 1, "当前档案真实扩大范围后拒绝旧预览而不追加历史");
        }

        /// <summary>分别损坏、移走和增加 payload，并伪造清单身份、路径、字段及 JSON，检验只读拒绝。</summary>
        private void VerifySnapshotCorruption()
        {
            SnapshotFixture fixture = CreateSnapshot("corruption");
            string payloadPath = Path.Combine(fixture.SnapshotDirectory, "payload", "settings.cfg");
            byte[] original = File.ReadAllBytes(payloadPath);
            byte[] corrupted = (byte[])original.Clone();
            corrupted[0] ^= 0x01;
            File.WriteAllBytes(payloadPath, corrupted);
            Check(!_snapshots.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, "payload 等长内容损坏被哈希校验识别");
            File.WriteAllBytes(payloadPath, original);

            string removedPath = Path.Combine(_directory, "removed-payload-evidence.cfg");
            File.Move(payloadPath, removedPath);
            Check(!_snapshots.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, "payload 缺失文件不能通过完整性检查");
            File.Move(removedPath, payloadPath);

            string extraPath = Path.Combine(fixture.SnapshotDirectory, "payload", "unexpected.cfg");
            File.WriteAllText(extraPath, "unexpected", new UTF8Encoding(false));
            Check(!_snapshots.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, "payload 中清单未声明的额外文件使 Verify 失败");
            File.Delete(extraPath);

            byte[] manifestBytes = File.ReadAllBytes(fixture.ManifestPath);
            JsonObject wrongIdentity = ParseManifest(manifestBytes);
            wrongIdentity["SnapshotId"] = Guid.NewGuid().ToString();
            AssertRejectedManifest(fixture, wrongIdentity.ToJsonString(), "manifest 快照 ID 与实际目录不一致", manifestBytes);
            JsonObject wrongProfile = ParseManifest(manifestBytes);
            wrongProfile["ProfileId"] = Guid.NewGuid().ToString();
            AssertRejectedManifest(fixture, wrongProfile.ToJsonString(), "manifest 档案 ID 与父目录不一致", manifestBytes);
            JsonObject escaped = ParseManifest(manifestBytes);
            escaped["Files"]!.AsArray()[0]!["RelativePath"] = @"..\outside.cfg";
            AssertRejectedManifest(fixture, escaped.ToJsonString(), "manifest 文件路径越界", manifestBytes);
            JsonObject duplicate = ParseManifest(manifestBytes);
            duplicate["Files"]!.AsArray().Add(duplicate["Files"]!.AsArray()[0]!.DeepClone());
            AssertRejectedManifest(fixture, duplicate.ToJsonString(), "manifest 文件重复", manifestBytes);
            JsonObject badHash = ParseManifest(manifestBytes);
            badHash["Files"]!.AsArray()[0]!["Sha256"] = "invalid";
            AssertRejectedManifest(fixture, badHash.ToJsonString(), "manifest 非法哈希", manifestBytes);
            JsonObject negativeLength = ParseManifest(manifestBytes);
            negativeLength["Files"]!.AsArray()[0]!["Length"] = -1;
            AssertRejectedManifest(fixture, negativeLength.ToJsonString(), "manifest 负文件长度", manifestBytes);
            JsonObject missingVersion = ParseManifest(manifestBytes);
            missingVersion.Remove("FormatVersion");
            AssertRejectedManifest(fixture, missingVersion.ToJsonString(), "manifest 缺少必要字段", manifestBytes);
            JsonObject unknownField = ParseManifest(manifestBytes);
            unknownField["UnknownField"] = true;
            AssertRejectedManifest(fixture, unknownField.ToJsonString(), "manifest 未知字段", manifestBytes);
            JsonObject nullFile = ParseManifest(manifestBytes);
            nullFile["Files"]!.AsArray()[0] = null;
            AssertRejectedManifest(fixture, nullFile.ToJsonString(), "manifest 文件条目为 null", manifestBytes);
            JsonObject collision = ParseManifest(manifestBytes);
            collision["Directories"]!.AsArray().Add("settings.cfg");
            AssertRejectedManifest(fixture, collision.ToJsonString(), "manifest 文件和目录路径冲突", manifestBytes);
            JsonObject overflow = ParseManifest(manifestBytes);
            overflow["Files"]!.AsArray()[0]!["Length"] = long.MaxValue;
            overflow["Files"]!.AsArray()[1]!["Length"] = 1;
            AssertRejectedManifest(fixture, overflow.ToJsonString(), "manifest 总字节数溢出", manifestBytes);
            JsonObject excludedByPath = ParseManifest(manifestBytes);
            excludedByPath["Scope"]!["ExcludedPaths"]!.AsArray().Add("Config/recipe.cfg");
            AssertRejectedManifest(fixture, excludedByPath.ToJsonString(), "manifest 使用正斜杠排除路径却仍声明对应文件", manifestBytes);
            JsonObject excludedByPattern = ParseManifest(manifestBytes);
            excludedByPattern["Scope"]!["ExcludedPatterns"]!.AsArray().Add("Config/*.cfg");
            AssertRejectedManifest(fixture, excludedByPattern.ToJsonString(), "manifest 使用正斜杠排除规则却仍声明对应文件", manifestBytes);
            JsonObject missingExplicitFile = ParseManifest(manifestBytes);
            missingExplicitFile["Scope"]!["IncludedFiles"]!.AsArray().Add("missing-explicit.cfg");
            AssertRejectedManifest(fixture, missingExplicitFile.ToJsonString(), "manifest 遗漏未排除的显式包含文件", manifestBytes);
            JsonObject missingExplicitDirectory = ParseManifest(manifestBytes);
            missingExplicitDirectory["Scope"]!["IncludedDirectories"]!.AsArray().Add("MissingDirectory");
            AssertRejectedManifest(fixture, missingExplicitDirectory.ToJsonString(), "manifest 遗漏未排除的显式包含目录", manifestBytes);
            string duplicateProperty = Encoding.UTF8.GetString(manifestBytes).TrimStart().Insert(1, "\"FormatVersion\":1,");
            AssertRejectedManifest(fixture, duplicateProperty, "manifest 重复 JSON 属性", manifestBytes);
            AssertRejectedManifest(fixture, "{broken-json", "manifest 坏 JSON", manifestBytes);
            Check(_snapshots.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, "还原原始测试证据后快照重新通过 Verify");
        }

        /// <summary>验证库级写锁被占用时阻止备份，而历史和校验不争用写锁。</summary>
        private void VerifyLibraryLock()
        {
            SnapshotFixture fixture = CreateSnapshot("library-lock");
            using FileStream libraryLock = new FileStream(Path.Combine(fixture.Library, "library.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            ScopeScanResult preview = Scan(fixture.Profile);
            bool prevented = false;
            try
            {
                BackupResult result = _snapshots.Create(fixture.Library, preview, new[] { fixture.Profile }, "", "test", CancellationToken.None);
                prevented = !result.Success;
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) == 32 || (exception.HResult & 0xFFFF) == 33)
            {
                prevented = true;
            }

            Check(prevented, "其他写入持有 library.lock 时不能创建快照");
            SnapshotHistoryResult history = _snapshots.LoadHistory(fixture.Library, fixture.Profile.Id);
            Check(history.Success && history.Entries.Count == 1, "历史读取不获取或重写库写锁");
            Check(_snapshots.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, "只读 Verify 不获取库写锁");
        }

        /// <summary>在真实 staging 已建立后通过正常进度回调请求取消，确保残留不混入成功历史。</summary>
        private void VerifyCancelledStaging()
        {
            SoftwareProfile profile = CreateProfile("cancelled-staging");
            WriteSource(profile, "settings.cfg", "cancel after staging");
            profile.Scope.IncludedDirectories.Add(".");
            string library = CreateLibrary("cancelled-staging-library");
            ScopeScanResult preview = Scan(profile);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            _progressLibrary = library;
            _progressProfile = profile;
            _progressCancellation = cancellation;
            _progressInjected = false;
            bool cancelled = false;
            try
            {
                _snapshots.Create(library, preview, new[] { profile }, "", "test", cancellation.Token, new InlineProgress(CancelAfterStagingCreated));
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Check(_progressInjected && cancelled, "真实 staging 建立后取消会终止备份而不报告成功");
            Check(Directory.EnumerateDirectories(Path.Combine(library, "staging")).Any(), "取消后保留本轮 staging 以供检查");
            SnapshotHistoryResult history = _snapshots.LoadHistory(library, profile.Id);
            Check(history.Success && history.Entries.Count == 0, "失败暂存不会进入成功历史");
            _progressCancellation = null;
        }

        /// <summary>在复制进度期间新增源文件，核验提交前的真实重扫会拒绝不完整范围。</summary>
        private void VerifySourceChangesDuringCopy()
        {
            SoftwareProfile profile = CreateProfile("source-change-during-copy");
            WriteSource(profile, "settings.cfg", "stable initial file");
            profile.Scope.IncludedDirectories.Add(".");
            string library = CreateLibrary("source-change-library");
            ScopeScanResult preview = Scan(profile);
            _progressLibrary = library;
            _progressProfile = profile;
            _progressInjected = false;
            BackupResult result = _snapshots.Create(library, preview, new[] { profile }, "", "test", CancellationToken.None, new InlineProgress(AddSourceAfterStagingCreated));
            Check(_progressInjected && !result.Success, "复制期间新增范围文件使提交失败而不遗漏后报告成功");
            Check(_snapshots.LoadHistory(library, profile.Id).Entries.Count == 0, "复制期间源变化产生的暂存不作为成功历史");
        }

        /// <summary>只启动本套测试复制的隐藏 worker，验证关联程序按完整路径检查且不复制 exe。</summary>
        private void VerifyAssociatedProcessIdentity()
        {
            SoftwareProfile profile = CreateProfile("process-identity");
            WriteSource(profile, "settings.cfg", "associated process fixture");
            profile.ExecutablePath = CopyTestWorker(profile.RootDirectory);
            profile.Scope.IncludedFiles.Add("settings.cfg");
            string library = CreateLibrary("process-identity-library");
            ScopeScanResult preview = Scan(profile);
            using (Process sameWorker = StartTestWorker(profile.ExecutablePath))
            {
                try
                {
                    BackupResult running = _snapshots.Create(library, preview, new[] { profile }, "", "test", CancellationToken.None);
                    Check(!running.Success && _snapshots.LoadHistory(library, profile.Id).Entries.Count == 0, "相同完整路径的关联测试 exe 正在运行时阻止备份");
                }
                finally
                {
                    StopTestWorker(sameWorker);
                }
            }

            string otherDirectory = Path.Combine(_directory, "other-process-location");
            Directory.CreateDirectory(otherDirectory);
            string otherExecutable = CopyTestWorker(otherDirectory);
            using Process otherWorker = StartTestWorker(otherExecutable);
            try
            {
                BackupResult allowed = _snapshots.Create(library, Scan(profile), new[] { profile }, "", "test", CancellationToken.None);
                Check(allowed.Success, "同 basename 但不同完整路径的测试进程不误阻挡备份");
                SnapshotHistoryResult history = _snapshots.LoadHistory(library, profile.Id);
                SnapshotManifest manifest = history.Entries[0].Manifest!;
                Check(manifest.ExecutablePath == profile.ExecutablePath && manifest.ExecutableSha256 == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(profile.ExecutablePath))) && manifest.ExecutableVersion != null, "清单记录准确关联程序路径、版本和 SHA-256");
                Check(manifest.Files.Count == 1 && manifest.Files[0].RelativePath == "settings.cfg" && Directory.GetFiles(Path.Combine(allowed.SnapshotDirectory!, "payload"), "*.exe", SearchOption.AllDirectories).Length == 0, "关联程序只记录版本信息且不进入 payload");
            }
            finally
            {
                StopTestWorker(otherWorker);
            }
        }

        /// <summary>复制本次编译的测试 apphost 及运行依赖到指定临时夹具，不复制或启动设备程序。</summary>
        /// <param name="directory">本次 GUID 内已存在的 worker 目录。</param>
        /// <returns>临时测试 apphost 的完整路径。</returns>
        private static string CopyTestWorker(string directory)
        {
            foreach (string source in Directory.GetFiles(AppContext.BaseDirectory))
            {
                string extension = Path.GetExtension(source);
                if (extension == ".exe" || extension == ".dll" || extension == ".json")
                {
                    File.Copy(source, Path.Combine(directory, Path.GetFileName(source)), false);
                }
            }
            return Path.Combine(directory, "BackupSoftwareManagment.Tests.exe");
        }

        /// <summary>隐藏启动本套测试 worker，收到具名就绪信号后才继续；失败时只清理本方法创建的进程。</summary>
        /// <param name="executable">刚复制的测试 apphost 完整路径。</param>
        /// <returns>处于等待状态的本测试子进程。</returns>
        private static Process StartTestWorker(string executable)
        {
            ProcessStartInfo start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(executable)!
            };
            start.ArgumentList.Add("--hold-process");
            Process process = Process.Start(start)!;
            try
            {
                Task<string?> ready = process.StandardOutput.ReadLineAsync();
                if (!ready.Wait(5000) || ready.Result != "TEST-WORKER-READY")
                {
                    throw new InvalidOperationException("测试 worker 未按时报告已启动。");
                }
                return process;
            }
            catch
            {
                StopTestWorker(process);
                process.Dispose();
                throw;
            }
        }

        /// <summary>通知本测试保存的专属 worker 正常退出；超时仅终止这个已知测试进程，不查找或结束其他程序。</summary>
        /// <param name="process">由 StartTestWorker 返回并仍由本测试拥有的子进程。</param>
        private static void StopTestWorker(Process process)
        {
            if (process.HasExited)
            {
                return;
            }
            process.StandardInput.WriteLine("exit");
            process.StandardInput.Flush();
            if (!process.WaitForExit(5000))
            {
                process.Kill(true);
                process.WaitForExit(5000);
            }
        }

        /// <summary>创建真实小型快照夹具并保留独立源字节用于后续只读及损坏验证。</summary>
        /// <param name="name">场景唯一名称。</param>
        /// <returns>成功快照的路径、档案、历史项及源字节。</returns>
        private SnapshotFixture CreateSnapshot(string name)
        {
            SoftwareProfile profile = CreateProfile(name);
            WriteSource(profile, "settings.cfg", "完整源设置");
            WriteSource(profile, @"Config\recipe.cfg", "完整配方");
            Directory.CreateDirectory(Path.Combine(profile.RootDirectory, "Empty"));
            profile.Scope.IncludedDirectories.Add(".");
            string library = CreateLibrary(name + "-library");
            Dictionary<string, byte[]> sourceBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            sourceBytes.Add("settings.cfg", File.ReadAllBytes(Path.Combine(profile.RootDirectory, "settings.cfg")));
            sourceBytes.Add(@"Config\recipe.cfg", File.ReadAllBytes(Path.Combine(profile.RootDirectory, "Config", "recipe.cfg")));
            BackupResult created = _snapshots.Create(library, Scan(profile), new[] { profile }, "测试备注", "regression-test", CancellationToken.None);
            Check(created.Success && created.SnapshotDirectory != null, name + "：真实备份完整成功");
            SnapshotHistoryResult history = _snapshots.LoadHistory(library, profile.Id);
            Check(history.Success && history.Entries.Count == 1 && history.Entries[0].Manifest != null && history.Entries[0].Notes == "测试备注", name + "：成功快照及备注可重新读取");
            return new SnapshotFixture
            {
                Profile = profile,
                Library = library,
                SnapshotDirectory = created.SnapshotDirectory!,
                ManifestPath = Path.Combine(created.SnapshotDirectory!, "manifest.json"),
                Entry = history.Entries[0],
                SourceBytes = sourceBytes
            };
        }

        /// <summary>将独立伪造清单写入测试快照，确认历史标记不可用与 Verify 拒绝后恢复原证据。</summary>
        /// <param name="fixture">当前测试快照。</param>
        /// <param name="json">本轮故障清单。</param>
        /// <param name="description">预期识别的问题。</param>
        /// <param name="original">原始清单字节，只用于清理本轮测试故障。</param>
        private void AssertRejectedManifest(SnapshotFixture fixture, string json, string description, byte[] original)
        {
            try
            {
                File.WriteAllText(fixture.ManifestPath, json, new UTF8Encoding(false));
                SnapshotHistoryResult history = _snapshots.LoadHistory(fixture.Library, fixture.Profile.Id);
                Check(history.Success && history.Entries.Count == 1 && history.Entries[0].Manifest == null && history.Entries[0].Status.Length > 0, description + "：历史明确标记不可用");
                Check(!_snapshots.Verify(fixture.Library, fixture.Profile.Id, fixture.Entry.SnapshotId, CancellationToken.None).Success, description + "：Verify 拒绝");
                Check(File.ReadAllText(fixture.ManifestPath, Encoding.UTF8) == json, description + "：只读操作不修复或改写坏文件");
            }
            finally
            {
                File.WriteAllBytes(fixture.ManifestPath, original);
            }
        }

        /// <summary>读取已知有效测试清单的独立 JSON 树，用于定点故障注入。</summary>
        /// <param name="bytes">有效清单原始字节。</param>
        /// <returns>独立的 JSON 对象。</returns>
        private static JsonObject ParseManifest(byte[] bytes)
        {
            return JsonNode.Parse(bytes)!.AsObject();
        }

        /// <summary>返回字典内一份源字节的长度，供独立汇总真实文件大小。</summary>
        /// <param name="file">相对路径与原始字节。</param>
        /// <returns>原始字节长度。</returns>
        private static long GetByteLength(KeyValuePair<string, byte[]> file)
        {
            return file.Value.LongLength;
        }

        /// <summary>比较夹具全部源文件，确保创建快照没有写回或删除源数据。</summary>
        /// <param name="fixture">包含操作前源字节的快照夹具。</param>
        /// <returns>全部源文件仍存在且字节相同时为 true。</returns>
        private static bool SourceBytesMatch(SnapshotFixture fixture)
        {
            foreach (KeyValuePair<string, byte[]> file in fixture.SourceBytes)
            {
                if (!File.ReadAllBytes(Path.Combine(fixture.Profile.RootDirectory, file.Key)).SequenceEqual(file.Value))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>在真实暂存建立后取消，不抛出人为异常，让服务自行响应令牌。</summary>
        /// <param name="progress">服务正常发送的进度。</param>
        private void CancelAfterStagingCreated(BackupProgress progress)
        {
            string staging = Path.Combine(_progressLibrary, "staging");
            if (!_progressInjected && Directory.Exists(staging) && Directory.EnumerateDirectories(staging).Any())
            {
                _progressInjected = true;
                _progressCancellation!.Cancel();
            }
        }

        /// <summary>收到文件哈希前的真实进度后请求取消，由扫描器自身检查令牌结束。</summary>
        /// <param name="progress">扫描器报告的正常进度。</param>
        private void CancelDuringFileHash(BackupProgress progress)
        {
            if (!_progressInjected && progress.Message.StartsWith("正在校验文件：", StringComparison.Ordinal))
            {
                _progressInjected = true;
                _progressCancellation!.Cancel();
            }
        }

        /// <summary>在真实暂存建立后加入源目录新文件，使后续真实范围重扫观察到变更。</summary>
        /// <param name="progress">服务正常发送的进度。</param>
        private void AddSourceAfterStagingCreated(BackupProgress progress)
        {
            string staging = Path.Combine(_progressLibrary, "staging");
            if (!_progressInjected && Directory.Exists(staging) && Directory.EnumerateDirectories(staging).Any())
            {
                _progressInjected = true;
                WriteSource(_progressProfile!, "created-during-copy.cfg", "new data");
            }
        }

        /// <summary>保存一次已创建快照及操作前字节，供各故障场景独立复核。</summary>
        private sealed class SnapshotFixture
        {
            internal SoftwareProfile Profile { get; init; } = null!;
            internal string Library { get; init; } = string.Empty;
            internal string SnapshotDirectory { get; init; } = string.Empty;
            internal string ManifestPath { get; init; } = string.Empty;
            internal SnapshotHistoryEntry Entry { get; init; } = null!;
            internal Dictionary<string, byte[]> SourceBytes { get; init; } = new Dictionary<string, byte[]>();
        }

        /// <summary>同步触发具名进度回调，避免 SynchronizationContext 排队造成故障注入时序不确定。</summary>
        private sealed class InlineProgress : IProgress<BackupProgress>
        {
            private readonly Action<BackupProgress> _report;

            /// <summary>保存具名回调，不另起线程或改变服务执行时序。</summary>
            /// <param name="report">接收正常进度并执行测试操作的具名方法。</param>
            internal InlineProgress(Action<BackupProgress> report)
            {
                _report = report;
            }

            /// <summary>在服务调用线程中同步转交进度。</summary>
            /// <param name="value">服务提供的真实进度。</param>
            public void Report(BackupProgress value)
            {
                _report(value);
            }
        }

        /// <summary>为一个场景创建独立软件根目录，软件名与其他场景不冲突。</summary>
        /// <param name="name">场景唯一名称。</param>
        /// <returns>尚未指定范围的新档案。</returns>
        private SoftwareProfile CreateProfile(string name)
        {
            string source = Path.Combine(_directory, "sources", name);
            Directory.CreateDirectory(source);
            return new SoftwareProfile { Name = name, RootDirectory = source };
        }

        /// <summary>建立用户目录选择器可选择的独立现有库，服务本身不负责创建库根。</summary>
        /// <param name="name">本测试内唯一库名称。</param>
        /// <returns>已存在的临时备份库绝对路径。</returns>
        private string CreateLibrary(string name)
        {
            string library = Path.Combine(_directory, name);
            Directory.CreateDirectory(library);
            return library;
        }

        /// <summary>只在当前场景的软件根目录内写入文本夹具，自动创建其父目录。</summary>
        /// <param name="profile">场景档案。</param>
        /// <param name="relativePath">测试代码固定的相对路径。</param>
        /// <param name="content">测试文本。</param>
        private static void WriteSource(SoftwareProfile profile, string relativePath, string content)
        {
            string path = Path.Combine(profile.RootDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        /// <summary>用当前档案作为已登记集合执行真实扫描。</summary>
        /// <param name="profile">待扫描档案。</param>
        /// <returns>实际扫描结果。</returns>
        private ScopeScanResult Scan(SoftwareProfile profile)
        {
            return _scanner.Scan(profile, new[] { profile }, CancellationToken.None);
        }

        /// <summary>按与平台一致的大小写比较，返回纳入文件路径排序列表。</summary>
        /// <param name="scan">实际扫描结果。</param>
        /// <returns>已排序的唯一预览文件路径。</returns>
        private static string[] IncludedFiles(ScopeScanResult scan)
        {
            List<string> paths = new List<string>();
            foreach (ScopeEntry entry in scan.Entries)
            {
                if (entry.Kind == ScopeEntryKind.File && entry.Disposition == ScopeEntryDisposition.Included)
                {
                    paths.Add(entry.RelativePath);
                }
            }

            paths.Sort(StringComparer.OrdinalIgnoreCase);
            return paths.ToArray();
        }

        /// <summary>提取预览路径供集合去重检查，不修改条目。</summary>
        /// <param name="entry">预览条目。</param>
        /// <returns>原始相对路径。</returns>
        private static string GetRelativePath(ScopeEntry entry)
        {
            return entry.RelativePath;
        }

        /// <summary>检查预览内是否存在指定路径、类型及处理结果。</summary>
        /// <param name="scan">扫描结果。</param>
        /// <param name="path">相对路径。</param>
        /// <param name="kind">实体类型。</param>
        /// <param name="disposition">预期处理结果。</param>
        /// <returns>三项均匹配时为 true。</returns>
        private static bool HasEntry(ScopeScanResult scan, string path, ScopeEntryKind kind, ScopeEntryDisposition disposition)
        {
            foreach (ScopeEntry entry in scan.Entries)
            {
                if (string.Equals(entry.RelativePath, path, StringComparison.OrdinalIgnoreCase) && entry.Kind == kind && entry.Disposition == disposition)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>独立读取纳入源文件长度，核验服务汇总而不复用预览 Length 字段。</summary>
        /// <param name="profile">源目录档案。</param>
        /// <param name="scan">实际选集。</param>
        /// <returns>真实文件总字节数。</returns>
        private static long IncludedBytes(SoftwareProfile profile, ScopeScanResult scan)
        {
            long total = 0;
            foreach (string path in IncludedFiles(scan))
            {
                total = checked(total + new FileInfo(Path.Combine(profile.RootDirectory, path)).Length);
            }

            return total;
        }

        /// <summary>独立计算纳入源文件哈希，检查扫描内容指纹是否准确。</summary>
        /// <param name="profile">源目录档案。</param>
        /// <param name="scan">实际选集。</param>
        /// <returns>全部纳入文件指纹匹配时为 true。</returns>
        private static bool IncludedHashesMatch(SoftwareProfile profile, ScopeScanResult scan)
        {
            foreach (ScopeEntry entry in scan.Entries)
            {
                if (entry.Kind == ScopeEntryKind.File && entry.Disposition == ScopeEntryDisposition.Included)
                {
                    string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(profile.RootDirectory, entry.RelativePath))));
                    if (!string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>条件不满足立即停止回归；成功时输出并统计可复核检查项。</summary>
        /// <param name="condition">真实行为断言。</param>
        /// <param name="description">场景说明。</param>
        private void Check(bool condition, string description)
        {
            if (!condition)
            {
                throw new InvalidOperationException("备份回归失败：" + description);
            }

            _passed++;
            Console.WriteLine("通过：" + description);
        }
    }
}
