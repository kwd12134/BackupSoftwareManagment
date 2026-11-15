using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Restores;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>创建、检查和维护文件快照；不恢复文件、不修改受管软件，也不维护现场验证标记。</summary>
    public sealed partial class SnapshotService
    {
        private readonly ScopeScanner _scanner;
        private readonly BackupLibraryValidator _libraryValidator;
        private readonly SnapshotPaths _paths;
        private readonly SnapshotManifestReader _reader;
        private readonly RestoreGate _restoreGate;

        /// <summary>组合范围扫描、库边界及清单检查，不读取或建立任何库目录。</summary>
        /// <param name="scanner">生成真实范围和内容版本的扫描器。</param>
        /// <param name="libraryValidator">本地库与数据目录隔离检查。</param>
        /// <param name="restoreGate">阻止未完成恢复期间启动新的文件修改任务。</param>
        public SnapshotService(ScopeScanner scanner, BackupLibraryValidator libraryValidator, RestoreGate restoreGate)
        {
            _scanner = scanner;
            _libraryValidator = libraryValidator;
            _restoreGate = restoreGate;
            _paths = new SnapshotPaths(libraryValidator.PathValidator);
            _reader = new SnapshotManifestReader(libraryValidator.PathValidator, _paths);
        }

        /// <summary>冻结预览、重新校验来源并流式复制，只在内容及清单完整刷盘后将本次暂存目录提交为正式快照。</summary>
        /// <param name="libraryDirectory">用户选择的现有本地备份库。</param>
        /// <param name="preview">用户确认的完整扫描预览；本方法立即复制，不依赖随后发生的界面修改。</param>
        /// <param name="profiles">当前完整档案集合，用于库隔离及检查所选档案是否已改变。</param>
        /// <param name="notes">本次备注，允许空字符串。</param>
        /// <param name="toolVersion">创建工具的实际版本。</param>
        /// <param name="cancellationToken">取消请求；取消抛出异常并保留已产生的未完成暂存目录。</param>
        /// <param name="progress">可选的扫描、复制及校验进度。</param>
        /// <returns>提交成功的目录或明确失败。技术 I/O 异常由调用层处理，失败暂存不进入历史。</returns>
        public BackupResult Create(string libraryDirectory, ScopeScanResult preview, IReadOnlyList<SoftwareProfile> profiles, string notes, string toolVersion, CancellationToken cancellationToken, IProgress<BackupProgress>? progress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidationResult validation = _libraryValidator.Validate(libraryDirectory, profiles, out string library);
            if (!validation.IsValid)
            {
                return new BackupResult { Message = validation.Message };
            }

            if (!TryFreezePreview(preview, profiles, out ScopeScanResult frozen, out SoftwareProfile currentProfile, out string reason) || notes == null || string.IsNullOrWhiteSpace(toolVersion))
            {
                return new BackupResult { Message = reason.Length == 0 ? "备份备注或工具版本无效。" : reason };
            }

            if (!TryAcquireLibraryLock(library, out FileStream? libraryLock, out reason))
            {
                return new BackupResult { Message = reason };
            }

            using (libraryLock)
            {
                RestoreGateResult gate = _restoreGate.Check(library);
                if (gate.IsBlocked)
                {
                    return new BackupResult { Message = gate.Message };
                }

                validation = InspectAssociatedProgram(frozen.Profile, cancellationToken, readVersionAndHash: true, out string? executableVersion, out string? executableHash);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message };
                }

                ScopeScanResult before = _scanner.Scan(currentProfile, profiles, cancellationToken, progress);
                if (!SameScan(frozen, before))
                {
                    return new BackupResult { Message = "源文件、范围或预览状态已经变化，请重新扫描确认后备份。" };
                }

                Guid snapshotId = Guid.NewGuid();
                SnapshotManifest manifest = BuildManifest(frozen, snapshotId, toolVersion, executableVersion, executableHash);
                SnapshotMetadata metadata = new SnapshotMetadata { Notes = notes, IsProtected = false, IsFieldVerified = false };
                byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, _reader.JsonOptions);
                byte[] metadataBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, _reader.JsonOptions);
                long requiredSpace = checked(frozen.TotalBytes + manifestBytes.LongLength + metadataBytes.LongLength);
                DriveInfo drive = new DriveInfo(Path.GetPathRoot(library)!);
                if (drive.AvailableFreeSpace < requiredSpace)
                {
                    return new BackupResult { Message = "备份库可用空间不足，尚未创建本次暂存。" };
                }

                validation = _paths.CreateDirectory(library, "staging", out string stagingRoot);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message };
                }

                validation = _paths.CreateDirectory(stagingRoot, snapshotId.ToString("N"), out string staging);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message };
                }

                WriteDurable(Path.Combine(staging, "incomplete.txt"), Encoding.UTF8.GetBytes("本目录属于未完成暂存，不是可用备份。"), FileMode.CreateNew);
                progress?.Report(new BackupProgress { Message = "已创建未完成暂存，准备复制。", TotalFiles = manifest.Files.Count });
                cancellationToken.ThrowIfCancellationRequested();
                validation = _paths.CreateDirectory(staging, "payload", out string payload);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message, SnapshotDirectory = staging };
                }

                foreach (string directory in manifest.Directories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    validation = _paths.CreateDirectory(payload, directory, out _);
                    if (!validation.IsValid)
                    {
                        return new BackupResult { Message = validation.Message, SnapshotDirectory = staging };
                    }
                }

                int completed = 0;
                foreach (SnapshotFile file in manifest.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    validation = CopyFile(frozen.Profile.RootDirectory, payload, file, cancellationToken);
                    if (!validation.IsValid)
                    {
                        return new BackupResult { Message = validation.Message, SnapshotDirectory = staging };
                    }

                    completed++;
                    progress?.Report(new BackupProgress { Message = "已复制并校验：" + file.RelativePath, CompletedFiles = completed, TotalFiles = manifest.Files.Count });
                }

                BackupResult payloadCheck = VerifyPayload(payload, manifest, cancellationToken, progress);
                if (!payloadCheck.Success)
                {
                    payloadCheck.SnapshotDirectory = staging;
                    return payloadCheck;
                }

                ScopeScanResult after = _scanner.Scan(currentProfile, profiles, cancellationToken, progress);
                if (!SameScan(frozen, after))
                {
                    return new BackupResult { Message = "复制期间源文件集合或内容发生变化，本次暂存保留但不会成为正式备份。", SnapshotDirectory = staging };
                }

                validation = InspectAssociatedProgram(frozen.Profile, cancellationToken, readVersionAndHash: true, out string? finalVersion, out string? finalHash);
                if (!validation.IsValid || finalVersion != executableVersion || finalHash != executableHash)
                {
                    return new BackupResult { Message = validation.IsValid ? "关联程序在备份期间发生变化，本次未提交。" : validation.Message, SnapshotDirectory = staging };
                }

                cancellationToken.ThrowIfCancellationRequested();
                validation = _paths.Resolve(library, Path.GetRelativePath(library, staging), true, out staging);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message };
                }

                WriteDurable(Path.Combine(staging, "manifest.json"), manifestBytes, FileMode.CreateNew);
                WriteDurable(Path.Combine(staging, "metadata.json"), metadataBytes, FileMode.CreateNew);
                if (!_reader.TryRead(staging, manifest.ProfileId, snapshotId, includeRevision: false, out _, out _, out _, out reason))
                {
                    return new BackupResult { Message = "暂存清单校验失败：" + reason, SnapshotDirectory = staging };
                }

                validation = _paths.CreateDirectory(library, Path.Combine("snapshots", manifest.ProfileId.ToString("N")), out string profileDirectory);
                if (!validation.IsValid)
                {
                    return new BackupResult { Message = validation.Message, SnapshotDirectory = staging };
                }

                string finalDirectory = Path.Combine(profileDirectory, snapshotId.ToString("N"));
                cancellationToken.ThrowIfCancellationRequested();
                // 标记仅辅助人工识别；即使随后移动失败，仍在 staging 的目录始终属于未完成状态。
                File.Delete(Path.Combine(staging, "incomplete.txt"));
                Directory.Move(staging, finalDirectory);
                return new BackupResult { Success = true, Message = "文件快照已创建并通过完整性校验；现场可用性尚未验证。", SnapshotDirectory = finalDirectory };
            }
        }

        /// <summary>只读枚举指定档案的正式快照，损坏目录显示为不可用条目，暂存目录不进入列表。</summary>
        /// <param name="libraryDirectory">现有本地备份库。</param>
        /// <param name="profileId">待查看的软件档案 ID。</param>
        /// <returns>历史列表或库路径失败；不创建目录、不修复或删除坏记录。</returns>
        public SnapshotHistoryResult LoadHistory(string libraryDirectory, Guid profileId)
        {
            ValidationResult validation = _libraryValidator.Validate(libraryDirectory, Array.Empty<SoftwareProfile>(), out string library);
            if (!validation.IsValid || profileId == Guid.Empty)
            {
                return new SnapshotHistoryResult { Message = validation.IsValid ? "档案 ID 无效。" : validation.Message };
            }

            SnapshotHistoryResult result = new SnapshotHistoryResult { Success = true, Message = "当前档案暂无完整备份历史。" };
            if (!SnapshotPaths.Exists(Path.Combine(library, "snapshots")))
            {
                return result;
            }

            validation = _paths.Resolve(library, "snapshots", true, out string snapshots);
            if (!validation.IsValid)
            {
                return new SnapshotHistoryResult { Message = validation.Message };
            }

            string profileName = profileId.ToString("N");
            if (!SnapshotPaths.Exists(Path.Combine(snapshots, profileName)))
            {
                return result;
            }

            validation = _paths.Resolve(snapshots, profileName, true, out string profileDirectory);
            if (!validation.IsValid)
            {
                return new SnapshotHistoryResult { Message = validation.Message };
            }

            foreach (string path in Directory.EnumerateFileSystemEntries(profileDirectory))
            {
                SnapshotHistoryEntry entry = new SnapshotHistoryEntry { ProfileId = profileId, SnapshotDirectory = path };
                result.Entries.Add(entry);
                if (!Guid.TryParseExact(Path.GetFileName(path), "N", out Guid snapshotId) || snapshotId == Guid.Empty)
                {
                    entry.Status = "损坏：快照目录名称无效。";
                    continue;
                }

                entry.SnapshotId = snapshotId;
                validation = _paths.Resolve(profileDirectory, Path.GetFileName(path), true, out string snapshotDirectory);
                if (!validation.IsValid)
                {
                    entry.Status = "损坏：" + validation.Message;
                    continue;
                }

                if (!_reader.TryRead(snapshotDirectory, profileId, snapshotId, includeRevision: true, out SnapshotManifest? manifest, out SnapshotMetadata? metadata, out string revision, out string reason))
                {
                    entry.Status = "损坏：" + reason;
                    continue;
                }

                entry.Manifest = manifest;
                entry.CreatedUtc = manifest!.CreatedUtc;
                entry.Notes = metadata!.Notes;
                entry.IsProtected = metadata.IsProtected;
                entry.Revision = revision;
                entry.FileCount = manifest.Files.Count;
                foreach (SnapshotFile file in manifest.Files)
                {
                    entry.TotalBytes = checked(entry.TotalBytes + file.Length);
                }

                entry.Status = "清单可读，文件尚未重新校验；不代表现场可用。";
            }

            result.Entries.Sort(CompareHistory);
            if (result.Entries.Count > 0)
            {
                int damagedCount = 0;
                foreach (SnapshotHistoryEntry entry in result.Entries)
                {
                    if (entry.Manifest == null)
                    {
                        damagedCount++;
                    }
                }

                result.Message = $"共 {result.Entries.Count} 条历史，其中 {damagedCount} 条清单损坏；文件内容尚未重新校验。";
            }

            return result;
        }

        /// <summary>只读读取指定历史的冻结清单及元信息，校验其身份和格式，不枚举同档案的其他历史。</summary>
        /// <param name="libraryDirectory">现有本地备份库。</param>
        /// <param name="profileId">所属档案 ID。</param>
        /// <param name="snapshotId">需要读取的快照 ID。</param>
        /// <param name="manifest">成功时为有效冻结清单，失败时为 null。</param>
        /// <returns>只读校验结果，不校验 payload，技术访问异常交由调用层处理。</returns>
        internal ValidationResult ReadHistoryManifest(string libraryDirectory, Guid profileId, Guid snapshotId, out SnapshotManifest? manifest)
        {
            manifest = null;
            ValidationResult validation = ResolveHistorySnapshot(libraryDirectory, profileId, snapshotId, out string snapshotDirectory);
            if (!validation.IsValid)
            {
                return validation;
            }

            return _reader.TryRead(snapshotDirectory, profileId, snapshotId, includeRevision: false, out manifest, out _, out _, out string reason) ? ValidationResult.Valid() : ValidationResult.Invalid("损坏：" + reason);
        }

        /// <summary>只读检查正式快照身份、清单与全部 payload 的集合、大小和哈希，不修改现场验证标记。</summary>
        /// <param name="libraryDirectory">现有本地备份库。</param>
        /// <param name="profileId">所属档案 ID。</param>
        /// <param name="snapshotId">需要校验的快照 ID。</param>
        /// <param name="cancellationToken">取消校验请求。</param>
        /// <param name="progress">可选的文件校验进度。</param>
        /// <returns>校验结果；成功时包含本次实际校验使用的清单，缺失、多余、损坏和链接路径明确失败，技术访问异常上抛。</returns>
        public BackupResult Verify(string libraryDirectory, Guid profileId, Guid snapshotId, CancellationToken cancellationToken, IProgress<BackupProgress>? progress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidationResult validation = ResolveHistorySnapshot(libraryDirectory, profileId, snapshotId, out string snapshotDirectory);
            if (!validation.IsValid)
            {
                return new BackupResult { Message = validation.Message };
            }

            if (!_reader.TryRead(snapshotDirectory, profileId, snapshotId, includeRevision: false, out SnapshotManifest? manifest, out _, out _, out string reason))
            {
                return new BackupResult { Message = reason, SnapshotDirectory = snapshotDirectory };
            }

            validation = _paths.Resolve(snapshotDirectory, "payload", true, out string payload);
            if (!validation.IsValid)
            {
                return new BackupResult { Message = validation.Message, SnapshotDirectory = snapshotDirectory };
            }

            BackupResult result = VerifyPayload(payload, manifest!, cancellationToken, progress);
            result.SnapshotDirectory = snapshotDirectory;
            if (result.Success)
            {
                result.VerifiedManifest = manifest;
            }
            return result;
        }

        /// <summary>独立冻结预览和当前档案；后续真实扫描比较规范化结果，避免把合法路径别名视为档案修改。</summary>
        /// <param name="preview">用户确认的预览。</param>
        /// <param name="profiles">当前档案集合。</param>
        /// <param name="frozen">通过检查后的独立副本。</param>
        /// <param name="currentProfile">当前集合中同一档案的独立副本，供后续重扫。</param>
        /// <param name="reason">不能使用预览的原因。</param>
        /// <returns>预览可以在后续执行期间独立使用时返回 true。</returns>
        private bool TryFreezePreview(ScopeScanResult preview, IReadOnlyList<SoftwareProfile> profiles, out ScopeScanResult frozen, out SoftwareProfile currentProfile, out string reason)
        {
            frozen = new ScopeScanResult();
            currentProfile = new SoftwareProfile();
            reason = "扫描预览无效或存在待处理条目。";
            if (preview == null || preview.Profile == null || preview.Entries == null || !preview.Success)
            {
                return false;
            }

            ValidationResult validation = _libraryValidator.PathValidator.ValidateCatalog(new[] { preview.Profile });
            if (!validation.IsValid)
            {
                reason = validation.Message;
                return false;
            }

            SoftwareProfile? current = null;
            foreach (SoftwareProfile profile in profiles)
            {
                if (profile.Id == preview.Profile.Id)
                {
                    current = profile;
                    break;
                }
            }

            if (current == null)
            {
                reason = "所选档案已删除，请重新选择并扫描。";
                return false;
            }

            currentProfile = CloneProfile(current);
            frozen.Profile = CloneProfile(preview.Profile);
            frozen.Success = true;
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ScopeEntry entry in preview.Entries)
            {
                if (entry == null || !Enum.IsDefined(entry.Kind) || !Enum.IsDefined(entry.Disposition) || !SnapshotPaths.TryNormalizeRelative(entry.RelativePath, entry.Kind == ScopeEntryKind.Directory, out string relative) || !paths.Add(relative) || entry.Disposition == ScopeEntryDisposition.Blocked)
                {
                    return false;
                }

                if (entry.Disposition == ScopeEntryDisposition.Included && entry.Kind == ScopeEntryKind.File && (entry.Length < 0 || !SnapshotManifestReader.IsHash(entry.Sha256) || string.Equals(Path.GetExtension(relative), ".exe", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                frozen.Entries.Add(new ScopeEntry { RelativePath = relative, Kind = entry.Kind, Disposition = entry.Disposition, Reason = entry.Reason, Length = entry.Length, LastWriteTimeUtc = entry.LastWriteTimeUtc, Sha256 = entry.Sha256 });
            }

            if (!frozen.CanBackup)
            {
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>比较冻结档案及实际纳入集合与文件版本；排除条目的增减不影响一致性，新阻断条目仍禁止提交。</summary>
        /// <param name="expected">用户确认的冻结结果。</param>
        /// <param name="actual">重新完成的扫描。</param>
        /// <returns>档案规则与纳入集合完全一致且实际扫描仍可备份时返回 true。</returns>
        private static bool SameScan(ScopeScanResult expected, ScopeScanResult actual)
        {
            if (!actual.Success || !actual.CanBackup || !SameProfile(expected.Profile, actual.Profile))
            {
                return false;
            }

            Dictionary<string, ScopeEntry> entries = new Dictionary<string, ScopeEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (ScopeEntry entry in actual.Entries)
            {
                if (entry.Disposition != ScopeEntryDisposition.Included)
                {
                    continue;
                }

                if (!entries.TryAdd(entry.RelativePath, entry))
                {
                    return false;
                }
            }

            int expectedIncludedCount = 0;
            foreach (ScopeEntry entry in expected.Entries)
            {
                if (entry.Disposition != ScopeEntryDisposition.Included)
                {
                    continue;
                }

                expectedIncludedCount++;
                if (!entries.TryGetValue(entry.RelativePath, out ScopeEntry? current) || current.Kind != entry.Kind)
                {
                    return false;
                }

                if (entry.Kind == ScopeEntryKind.File && (current.Length != entry.Length || current.LastWriteTimeUtc != entry.LastWriteTimeUtc || !string.Equals(current.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }

            return expectedIncludedCount == entries.Count;
        }

        /// <summary>比较档案身份及实际影响预览的全部设置，不访问文件。</summary>
        /// <param name="first">第一个有效档案。</param>
        /// <param name="second">第二个有效档案。</param>
        /// <returns>名称、目录、程序、备注和四类范围一致时返回 true。</returns>
        private static bool SameProfile(SoftwareProfile first, SoftwareProfile second)
        {
            bool identityMatches = first.Id == second.Id && first.Name == second.Name && first.Notes == second.Notes;
            bool rootMatches = string.Equals(first.RootDirectory, second.RootDirectory, StringComparison.OrdinalIgnoreCase);
            bool executableMatches = string.Equals(first.ExecutablePath, second.ExecutablePath, StringComparison.OrdinalIgnoreCase);
            bool includedFilesMatch = first.Scope.IncludedFiles.SequenceEqual(second.Scope.IncludedFiles, StringComparer.OrdinalIgnoreCase);
            bool includedDirectoriesMatch = first.Scope.IncludedDirectories.SequenceEqual(second.Scope.IncludedDirectories, StringComparer.OrdinalIgnoreCase);
            bool excludedPathsMatch = first.Scope.ExcludedPaths.SequenceEqual(second.Scope.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
            bool excludedPatternsMatch = first.Scope.ExcludedPatterns.SequenceEqual(second.Scope.ExcludedPatterns, StringComparer.OrdinalIgnoreCase);
            return identityMatches && rootMatches && executableMatches && includedFilesMatch && includedDirectoriesMatch && excludedPathsMatch && excludedPatternsMatch;
        }

        /// <summary>复制档案和四类规则集合，使调用方后续编辑不会改变本次操作。</summary>
        /// <param name="profile">已经通过结构校验的档案。</param>
        /// <returns>不共享可变范围集合的档案副本。</returns>
        private static SoftwareProfile CloneProfile(SoftwareProfile profile)
        {
            return new SoftwareProfile
            {
                Id = profile.Id,
                Name = profile.Name,
                RootDirectory = profile.RootDirectory,
                ExecutablePath = profile.ExecutablePath,
                Notes = profile.Notes,
                Scope = new BackupScope
                {
                    IncludedFiles = new List<string>(profile.Scope.IncludedFiles),
                    IncludedDirectories = new List<string>(profile.Scope.IncludedDirectories),
                    ExcludedPaths = new List<string>(profile.Scope.ExcludedPaths),
                    ExcludedPatterns = new List<string>(profile.Scope.ExcludedPatterns)
                }
            };
        }

        /// <summary>从冻结的纳入条目建立版本 1 清单，并补齐文件所需的父目录。</summary>
        /// <param name="scan">独立且可备份的扫描结果。</param>
        /// <param name="snapshotId">本次唯一快照 ID。</param>
        /// <param name="toolVersion">工具版本。</param>
        /// <param name="executableVersion">可选关联程序版本。</param>
        /// <param name="executableHash">可选关联程序哈希。</param>
        /// <returns>独立的冻结清单。</returns>
        private static SnapshotManifest BuildManifest(ScopeScanResult scan, Guid snapshotId, string toolVersion, string? executableVersion, string? executableHash)
        {
            SoftwareProfile profile = CloneProfile(scan.Profile);
            SnapshotManifest manifest = new SnapshotManifest { SnapshotId = snapshotId, ProfileId = profile.Id, ProfileName = profile.Name, SourceRoot = profile.RootDirectory, CreatedUtc = DateTime.UtcNow, ToolVersion = toolVersion, Scope = profile.Scope, ExecutablePath = profile.ExecutablePath, ExecutableVersion = executableVersion, ExecutableSha256 = executableHash };
            HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ScopeEntry entry in scan.Entries)
            {
                if (entry.Disposition != ScopeEntryDisposition.Included)
                {
                    continue;
                }

                if (entry.Kind == ScopeEntryKind.Directory)
                {
                    directories.Add(entry.RelativePath);
                }
                else
                {
                    manifest.Files.Add(new SnapshotFile { RelativePath = entry.RelativePath, Length = entry.Length, Sha256 = entry.Sha256, LastWriteTimeUtc = entry.LastWriteTimeUtc });
                }

                SnapshotPaths.AddParents(entry.RelativePath, directories);
            }

            manifest.Directories = new List<string>(directories);
            manifest.Directories.Sort(StringComparer.OrdinalIgnoreCase);
            return manifest;
        }

        /// <summary>取得备份库跨进程独占文件锁，仅将明确的共享冲突表达为业务阻断。</summary>
        /// <param name="library">已校验的库根目录。</param>
        /// <param name="stream">成功时由本次文件操作持有和释放的锁句柄。</param>
        /// <param name="message">锁定失败说明。</param>
        /// <returns>取得锁时返回 true；其他技术异常继续向上传播。</returns>
        internal bool TryAcquireLibraryLock(string library, out FileStream? stream, out string message)
        {
            stream = null;
            message = string.Empty;
            string path = Path.Combine(library, "library.lock");
            if (SnapshotPaths.Exists(path))
            {
                ValidationResult result = _paths.Resolve(library, "library.lock", false, out path);
                if (!result.IsValid)
                {
                    message = result.Message;
                    return false;
                }
            }

            try
            {
                stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException exception) when ((exception.HResult & 0xffff) == 32 || (exception.HResult & 0xffff) == 33)
            {
                message = "该备份库正在被另一个操作使用，请等待其结束。";
                return false;
            }
        }

        /// <summary>检查同名候选进程的实际路径及关联文件的读访问；备份可进一步读取文件版本和哈希。</summary>
        /// <param name="profile">冻结的软件档案。</param>
        /// <param name="cancellationToken">取消检查请求。</param>
        /// <param name="readVersionAndHash">创建备份时为 true；恢复只需确认文件可读且程序已退出。</param>
        /// <param name="version">请求读取且已关联时返回文件版本，否则为 null。</param>
        /// <param name="hash">请求读取且已关联时返回 SHA-256，否则为 null。</param>
        /// <returns>已退出或未关联时通过，候选进程无法检查时阻断。</returns>
        internal ValidationResult InspectAssociatedProgram(SoftwareProfile profile, CancellationToken cancellationToken, bool readVersionAndHash, out string? version, out string? hash)
        {
            version = null;
            hash = null;
            if (profile.ExecutablePath == null)
            {
                return ValidationResult.Valid();
            }

            ValidationResult result = _libraryValidator.PathValidator.ResolveLocalFile(profile.ExecutablePath, out string executable);
            if (!result.IsValid)
            {
                return result;
            }

            Process[] processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
            try
            {
                foreach (Process process in processes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (process.HasExited)
                        {
                            continue;
                        }

                        string? candidate = process.MainModule?.FileName;
                        if (candidate == null)
                        {
                            return ValidationResult.Invalid("无法取得同名候选进程的完整程序路径，未开始文件操作。");
                        }

                        result = _libraryValidator.PathValidator.ResolveLocalFile(candidate, out string actual);
                        if (!result.IsValid)
                        {
                            return ValidationResult.Invalid("无法核对同名候选进程的实际位置：" + result.Message);
                        }

                        if (string.Equals(actual, executable, StringComparison.OrdinalIgnoreCase))
                        {
                            return ValidationResult.Invalid("关联主程序仍在运行，请正常退出后重试文件操作。");
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        if (!process.HasExited)
                        {
                            return ValidationResult.Invalid("候选进程状态发生变化，无法确认关联程序已经退出。");
                        }
                    }
                    catch (Win32Exception exception)
                    {
                        return ValidationResult.Invalid("无法检查同名候选进程：" + exception.Message);
                    }
                }
            }
            finally
            {
                foreach (Process process in processes)
                {
                    process.Dispose();
                }
            }

            using FileStream source = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            cancellationToken.ThrowIfCancellationRequested();
            if (readVersionAndHash)
            {
                version = FileVersionInfo.GetVersionInfo(executable).FileVersion ?? "未提供文件版本";
                hash = HashStream(source, cancellationToken);
            }
            return ValidationResult.Valid();
        }

        /// <summary>以拒绝写入和删除的共享方式读取一个源文件，复制刷盘并核对源内容、时间与目标哈希。</summary>
        /// <param name="sourceRoot">已规范化的来源根目录。</param>
        /// <param name="payload">本次独立暂存内容目录。</param>
        /// <param name="file">冻结的文件版本。</param>
        /// <param name="cancellationToken">取消请求。</param>
        /// <returns>文件完整复制时通过，源变化及路径边界问题返回失败。</returns>
        private ValidationResult CopyFile(string sourceRoot, string payload, SnapshotFile file, CancellationToken cancellationToken)
        {
            ValidationResult result = _paths.Resolve(sourceRoot, file.RelativePath, false, out string sourcePath);
            if (!result.IsValid)
            {
                return result;
            }

            string parent = Path.GetDirectoryName(file.RelativePath) ?? ".";
            if (parent.Length == 0)
            {
                parent = ".";
            }

            result = _paths.CreateDirectory(payload, parent, out string destinationDirectory);
            if (!result.IsValid)
            {
                return result;
            }

            string destinationPath = Path.Combine(destinationDirectory, Path.GetFileName(file.RelativePath));
            using (FileStream source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (source.Length != file.Length || File.GetLastWriteTimeUtc(sourcePath) != file.LastWriteTimeUtc)
                {
                    return ValidationResult.Invalid("复制前源文件已变化：" + file.RelativePath);
                }

                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (FileStream destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] buffer = new byte[64 * 1024];
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        destination.Write(buffer, 0, count);
                        hash.AppendData(buffer, 0, count);
                    }

                    destination.Flush(true);
                }

                if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), file.Sha256, StringComparison.OrdinalIgnoreCase) || File.GetLastWriteTimeUtc(sourcePath) != file.LastWriteTimeUtc)
                {
                    return ValidationResult.Invalid("复制时源文件内容或修改时间变化：" + file.RelativePath);
                }
            }

            result = _paths.Resolve(payload, file.RelativePath, false, out destinationPath);
            if (!result.IsValid)
            {
                return result;
            }

            using FileStream copied = new FileStream(destinationPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (copied.Length != file.Length || !string.Equals(HashStream(copied, cancellationToken), file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return ValidationResult.Invalid("复制后的文件大小或哈希不一致：" + file.RelativePath);
            }

            return ValidationResult.Valid();
        }

        /// <summary>只读遍历 payload 的全部实体，拒绝额外或缺失文件和目录，再逐文件核对大小和哈希。</summary>
        /// <param name="payload">已经校验的内容目录。</param>
        /// <param name="manifest">已经通过结构校验的冻结清单。</param>
        /// <param name="cancellationToken">取消请求。</param>
        /// <param name="progress">可选的逐文件进度。</param>
        /// <returns>当前内容完整时成功，不表示受管软件已完成现场验收。</returns>
        private BackupResult VerifyPayload(string payload, SnapshotManifest manifest, CancellationToken cancellationToken, IProgress<BackupProgress>? progress)
        {
            Dictionary<string, SnapshotFile> expected = new Dictionary<string, SnapshotFile>(StringComparer.OrdinalIgnoreCase);
            foreach (SnapshotFile file in manifest.Files)
            {
                expected.Add(file.RelativePath.Replace('/', '\\'), file);
            }

            HashSet<string> expectedDirectories = SnapshotManifestReader.GetRequiredDirectories(manifest);
            HashSet<string> foundFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> foundDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "." };
            Queue<string> pending = new Queue<string>();
            pending.Enqueue(payload);
            while (pending.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current = pending.Dequeue();
                ValidationResult currentResult = _paths.Resolve(payload, Path.GetRelativePath(payload, current), true, out current);
                if (!currentResult.IsValid)
                {
                    return new BackupResult { Message = currentResult.Message };
                }

                foreach (string path in Directory.EnumerateFileSystemEntries(current))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relative = Path.GetRelativePath(payload, path);
                    FileAttributes attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        return new BackupResult { Message = "快照包含链接或重解析点：" + relative };
                    }

                    bool directory = (attributes & FileAttributes.Directory) != 0;
                    ValidationResult pathResult = _paths.Resolve(payload, relative, directory, out string actual);
                    if (!pathResult.IsValid)
                    {
                        return new BackupResult { Message = pathResult.Message };
                    }

                    if (directory)
                    {
                        if (!expectedDirectories.Contains(relative) || !foundDirectories.Add(relative))
                        {
                            return new BackupResult { Message = "快照出现清单之外或重复目录：" + relative };
                        }

                        pending.Enqueue(actual);
                        continue;
                    }

                    if (!expected.TryGetValue(relative, out SnapshotFile? file) || !foundFiles.Add(relative))
                    {
                        return new BackupResult { Message = "快照出现清单之外或重复文件：" + relative };
                    }

                    using FileStream stream = new FileStream(actual, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length != file.Length || !string.Equals(HashStream(stream, cancellationToken), file.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return new BackupResult { Message = "快照文件大小或哈希不一致：" + relative };
                    }

                    progress?.Report(new BackupProgress { Message = "已校验：" + relative, CompletedFiles = foundFiles.Count, TotalFiles = expected.Count });
                }
            }

            foreach (string relative in expected.Keys)
            {
                if (!foundFiles.Contains(relative))
                {
                    return new BackupResult { Message = "快照缺少文件：" + relative };
                }
            }

            foreach (string relative in expectedDirectories)
            {
                if (!foundDirectories.Contains(relative))
                {
                    return new BackupResult { Message = "快照缺少目录：" + relative };
                }
            }

            return new BackupResult { Success = true, Message = "文件集合、大小和哈希校验通过；现场可用性尚未验证。" };
        }

        /// <summary>复用缓冲区按块计算 SHA-256，在每次读取之间响应取消，不关闭调用方的流。</summary>
        /// <param name="stream">处于待校验起点的只读流。</param>
        /// <param name="cancellationToken">取消请求。</param>
        /// <returns>完整内容的大写十六进制 SHA-256。</returns>
        private static string HashStream(Stream stream, CancellationToken cancellationToken)
        {
            const int bufferLength = 64 * 1024;
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferLength);
            try
            {
                int count;
                while ((count = stream.Read(buffer, 0, bufferLength)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, count);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>写入本次库内元文件并请求刷盘，不将未完成目录加入正式历史。</summary>
        /// <param name="path">已经确认属于本次暂存目录的文件路径。</param>
        /// <param name="content">待写入的完整字节。</param>
        /// <param name="mode">创建方式，由本次操作决定是否允许既有文件。</param>
        private static void WriteDurable(string path, byte[] content, FileMode mode)
        {
            using FileStream stream = new FileStream(path, mode, FileAccess.Write, FileShare.None);
            stream.Write(content);
            stream.Flush(true);
        }

        /// <summary>按档案和快照 ID 解析正式快照目录，验证备份库及实际路径边界。</summary>
        /// <param name="libraryDirectory">现有本地备份库。</param>
        /// <param name="profileId">所属档案 ID。</param>
        /// <param name="snapshotId">正式快照 ID。</param>
        /// <param name="snapshotDirectory">成功时为实际快照目录。</param>
        /// <returns>备份库、标识及快照实体的验证结果，不创建目录。</returns>
        private ValidationResult ResolveHistorySnapshot(string libraryDirectory, Guid profileId, Guid snapshotId, out string snapshotDirectory)
        {
            snapshotDirectory = string.Empty;
            ValidationResult validation = _libraryValidator.Validate(libraryDirectory, Array.Empty<SoftwareProfile>(), out string library);
            if (!validation.IsValid || profileId == Guid.Empty || snapshotId == Guid.Empty)
            {
                return validation.IsValid ? ValidationResult.Invalid("快照或档案 ID 无效。") : validation;
            }

            return _paths.Resolve(library, Path.Combine("snapshots", profileId.ToString("N"), snapshotId.ToString("N")), true, out snapshotDirectory);
        }

        /// <summary>按创建时间倒序排列历史，时间相同时按快照 ID 保持稳定顺序。</summary>
        /// <param name="first">第一条历史。</param>
        /// <param name="second">第二条历史。</param>
        /// <returns>排序比较结果。</returns>
        private static int CompareHistory(SnapshotHistoryEntry first, SnapshotHistoryEntry second)
        {
            int comparison = second.CreatedUtc.CompareTo(first.CreatedUtc);
            return comparison != 0 ? comparison : first.SnapshotId.CompareTo(second.SnapshotId);
        }
    }
}
