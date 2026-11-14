using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;

namespace BackupSoftwareManagment.Core.Restores
{
    /// <summary>只读生成历史快照与当前软件目录之间的恢复计划。</summary>
    public sealed class RestorePlanner
    {
        private readonly ScopeScanner _scanner;
        private readonly SnapshotService _snapshots;
        private readonly BackupLibraryValidator _libraryValidator;
        private readonly ProfileValidator _validator;

        /// <summary>绑定现有扫描、快照与路径校验能力。</summary>
        /// <param name="scanner">只读范围扫描器。</param>
        /// <param name="snapshots">历史读取及完整性校验服务。</param>
        /// <param name="libraryValidator">备份库与目录边界校验器。</param>
        public RestorePlanner(ScopeScanner scanner, SnapshotService snapshots, BackupLibraryValidator libraryValidator)
        {
            _scanner = scanner;
            _snapshots = snapshots;
            _libraryValidator = libraryValidator;
            _validator = libraryValidator.PathValidator;
        }

        /// <summary>按旧版完整历史范围生成恢复计划，用于兼容已有事务和调用方；本方法不写入目标。</summary>
        /// <param name="libraryDirectory">已有的本地备份库。</param>
        /// <param name="profile">当前选中的软件档案。</param>
        /// <param name="profiles">完整档案集合，用于校验目录边界。</param>
        /// <param name="snapshotId">该档案下的历史快照 ID。</param>
        /// <param name="cancellationToken">取消扫描与校验的令牌。</param>
        /// <param name="progress">可选的只读扫描和校验进度。</param>
        /// <returns>成功时返回完整计划；业务校验失败时 Success 为 false，技术异常向操作边界传播。</returns>
        public RestorePlan Prepare(string libraryDirectory, SoftwareProfile profile, IReadOnlyList<SoftwareProfile> profiles, Guid snapshotId, CancellationToken cancellationToken, IProgress<BackupProgress>? progress = null)
        {
            return PrepareCore(libraryDirectory, profile, profiles, snapshotId, null, cancellationToken, progress);
        }

        /// <summary>校验完整快照并生成所选文件和目录的恢复计划，不触及未选范围。</summary>
        /// <param name="libraryDirectory">已有的本地备份库。</param>
        /// <param name="profile">当前选中的软件档案。</param>
        /// <param name="profiles">完整档案集合，用于校验目录边界。</param>
        /// <param name="snapshotId">该档案下的历史快照 ID。</param>
        /// <param name="selection">显式选择的历史文件或目录及额外文件策略，不能为空或空选。</param>
        /// <param name="cancellationToken">取消扫描与校验的令牌。</param>
        /// <param name="progress">可选的只读扫描和校验进度。</param>
        /// <returns>成功时返回独立冻结选区的计划；业务校验失败时 Success 为 false。忽略新增项时不递归扫描额外内容。</returns>
        public RestorePlan Prepare(string libraryDirectory, SoftwareProfile profile, IReadOnlyList<SoftwareProfile> profiles, Guid snapshotId, RestoreSelection selection, CancellationToken cancellationToken, IProgress<BackupProgress>? progress = null)
        {
            if (selection == null || selection.Files == null || selection.Directories == null)
            {
                return new RestorePlan { Message = "请明确选择需要恢复的文件或文件夹。" };
            }
            RestoreSelection frozen = selection.Clone();
            return PrepareCore(libraryDirectory, profile, profiles, snapshotId, frozen, cancellationToken, progress);
        }

        /// <summary>按旧版完整范围或显式选区只读计算恢复计划；不修改输入档案、历史或目标。</summary>
        /// <param name="libraryDirectory">现有备份库。</param>
        /// <param name="profile">所选软件档案。</param>
        /// <param name="profiles">完整档案集合。</param>
        /// <param name="snapshotId">历史快照 ID。</param>
        /// <param name="selection">显式选区；null 表示旧版完整范围。</param>
        /// <param name="cancellationToken">扫描和校验取消请求。</param>
        /// <param name="progress">可选进度。</param>
        /// <returns>独立恢复计划或明确的业务失败。</returns>
        private RestorePlan PrepareCore(string libraryDirectory, SoftwareProfile profile, IReadOnlyList<SoftwareProfile> profiles, Guid snapshotId, RestoreSelection? selection, CancellationToken cancellationToken, IProgress<BackupProgress>? progress)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RestorePlan plan = new RestorePlan { ProfileId = profile.Id, SnapshotId = snapshotId };
            ValidationResult validation = _libraryValidator.Validate(libraryDirectory, profiles, out string library);
            if (!validation.IsValid)
            {
                plan.Message = validation.Message;
                return plan;
            }

            SoftwareProfile? catalogProfile = null;
            foreach (SoftwareProfile existing in profiles)
            {
                if (existing.Id == profile.Id)
                {
                    catalogProfile = existing;
                    break;
                }
            }

            if (catalogProfile == null || profile.Id == Guid.Empty || snapshotId == Guid.Empty)
            {
                plan.Message = "当前软件档案或快照身份无效。";
                return plan;
            }

            SnapshotHistoryResult history = _snapshots.LoadHistory(library, profile.Id);
            if (!history.Success)
            {
                plan.Message = history.Message;
                return plan;
            }

            SnapshotHistoryEntry? selected = null;
            foreach (SnapshotHistoryEntry entry in history.Entries)
            {
                if (entry.SnapshotId == snapshotId)
                {
                    selected = entry;
                    break;
                }
            }

            if (selected?.Manifest == null)
            {
                plan.Message = selected == null ? "未找到所选备份历史。" : selected.Status;
                return plan;
            }

            BackupResult verify = _snapshots.Verify(library, profile.Id, snapshotId, cancellationToken, progress);
            if (!verify.Success)
            {
                plan.Message = "备份完整性检查未通过：" + verify.Message;
                return plan;
            }

            SnapshotManifest manifest = verify.VerifiedManifest!;
            if (!string.Equals(JsonSerializer.Serialize(selected.Manifest), JsonSerializer.Serialize(manifest), StringComparison.Ordinal))
            {
                plan.Message = "备份清单在预览期间发生变化，请重新加载历史后再试。";
                return plan;
            }

            RestoreSelection? selectedScope = null;
            if (selection != null)
            {
                validation = ValidateSelection(selection, manifest, out RestoreSelection normalizedSelection);
                if (!validation.IsValid)
                {
                    plan.Message = validation.Message;
                    return plan;
                }
                selectedScope = normalizedSelection;
                plan.Selection = normalizedSelection.Clone();
            }

            validation = _validator.ValidateCatalog(new[] { profile });
            if (!validation.IsValid)
            {
                plan.Message = validation.Message;
                return plan;
            }

            SoftwareProfile current = ScopeScanner.CloneProfile(profile);
            validation = _validator.ValidateForScan(current, profiles);
            if (!validation.IsValid)
            {
                plan.Message = validation.Message;
                return plan;
            }

            validation = _validator.ResolveLocalDirectory(manifest.SourceRoot, out string originalRoot);
            if (!validation.IsValid || !string.Equals(originalRoot, current.RootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                plan.Message = "备份来源根目录与当前档案不一致或无法确认，不能自动恢复到其他位置。";
                return plan;
            }

            _scanner.NormalizeScope(current, cancellationToken);
            SoftwareProfile catalogCopy = ScopeScanner.CloneProfile(catalogProfile);
            validation = _validator.ValidateForScan(catalogCopy, profiles);
            if (!validation.IsValid)
            {
                plan.Message = validation.Message;
                return plan;
            }
            _scanner.NormalizeScope(catalogCopy, cancellationToken);
            if (!SameProfile(current, catalogCopy))
            {
                plan.Message = "当前档案已发生变化，请重新选择档案和备份历史。";
                return plan;
            }

            SoftwareProfile historical = ScopeScanner.CloneProfile(current);
            historical.Scope = CopyScope(manifest.Scope);
            _scanner.NormalizeScope(historical, cancellationToken);
            ScopeMatcher historicalMatcher = new ScopeMatcher(CopyScope(historical.Scope));
            ScopeMatcher currentMatcher = new ScopeMatcher(current.Scope);
            foreach (SnapshotFile file in manifest.Files)
            {
                string relative = file.RelativePath.Replace('/', '\\');
                if (selectedScope != null && !selectedScope.IncludesFile(relative))
                {
                    continue;
                }
                if (currentMatcher.TryMatch(relative, out _, out string reason))
                {
                    plan.Message = $"当前排除规则与历史备份文件冲突：{relative}；{reason}";
                    return plan;
                }
            }

            foreach (string directory in manifest.Directories)
            {
                string relative = directory.Replace('/', '\\');
                if (selectedScope != null && !selectedScope.IncludesDirectory(relative))
                {
                    continue;
                }
                if (currentMatcher.TryMatch(relative, out _, out string reason))
                {
                    plan.Message = $"当前排除规则与历史备份目录冲突：{relative}；{reason}";
                    return plan;
                }
            }

            if (selectedScope != null)
            {
                historical.Scope = selectedScope.IgnoreExtraItems ? RestrictToSnapshotFiles(historical.Scope, selectedScope, manifest) : RestrictToSelection(historical.Scope, selectedScope);
            }
            historical.Scope.ExcludedPaths.AddRange(current.Scope.ExcludedPaths);
            historical.Scope.ExcludedPatterns.AddRange(current.Scope.ExcludedPatterns);
            ScopeMatcher combinedMatcher = new ScopeMatcher(historical.Scope);
            validation = RemoveMissingSelections(historical, historical.Scope.IncludedFiles, false, combinedMatcher);
            if (validation.IsValid)
            {
                validation = RemoveMissingSelections(historical, historical.Scope.IncludedDirectories, true, combinedMatcher);
            }
            if (!validation.IsValid)
            {
                plan.Message = validation.Message;
                return plan;
            }

            ScopeScanResult scan = _scanner.Scan(historical, profiles, cancellationToken, progress);
            if (!scan.Success)
            {
                plan.Message = scan.Message;
                return plan;
            }

            Dictionary<string, ScopeEntry> currentEntries = new Dictionary<string, ScopeEntry>(StringComparer.OrdinalIgnoreCase);
            List<string> excludedEntries = new List<string>(historical.Scope.ExcludedPaths);
            foreach (ScopeEntry entry in scan.Entries)
            {
                if (entry.Disposition == ScopeEntryDisposition.Blocked)
                {
                    plan.Message = $"恢复范围存在阻断项：{entry.RelativePath}；{entry.Reason}";
                    return plan;
                }

                if (entry.Disposition == ScopeEntryDisposition.Excluded)
                {
                    if (!historicalMatcher.TryMatch(entry.RelativePath, out _, out _))
                    {
                        plan.Message = $"当前新增排除项与历史恢复范围冲突：{entry.RelativePath}；{entry.Reason}";
                        return plan;
                    }
                    excludedEntries.Add(entry.RelativePath);
                    continue;
                }
                currentEntries.Add(entry.RelativePath, entry);
            }

            SortedDictionary<string, RestorePlanEntry> result = new SortedDictionary<string, RestorePlanEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (ScopeEntry entry in currentEntries.Values)
            {
                if (entry.Kind == ScopeEntryKind.Directory)
                {
                    result.Add(entry.RelativePath, new RestorePlanEntry { RelativePath = entry.RelativePath, Kind = RestoreEntryKind.Directory, Action = RestoreAction.Keep });
                    continue;
                }

                RestorePlanEntry file = new RestorePlanEntry { RelativePath = entry.RelativePath, Kind = RestoreEntryKind.File, Action = RestoreAction.Remove, BeforeLength = entry.Length, BeforeSha256 = entry.Sha256, BeforeLastWriteTimeUtc = entry.LastWriteTimeUtc };
                if (selectedScope != null && !selectedScope.RemoveExtras)
                {
                    file.Action = RestoreAction.Keep;
                    file.AfterLength = entry.Length;
                    file.AfterSha256 = entry.Sha256;
                    file.AfterLastWriteTimeUtc = entry.LastWriteTimeUtc;
                }
                result.Add(entry.RelativePath, file);
            }

            HashSet<string> directories = SnapshotManifestReader.GetRequiredDirectories(manifest);
            foreach (string directory in directories)
            {
                if (selectedScope != null && !selectedScope.IncludesDirectory(directory))
                {
                    continue;
                }
                validation = ResolveTarget(current.RootDirectory, directory, true, out string target);
                if (!validation.IsValid)
                {
                    plan.Message = validation.Message;
                    return plan;
                }

                if (currentMatcher.TryMatch(Path.GetRelativePath(current.RootDirectory, target), out _, out string reason))
                {
                    plan.Message = $"当前排除规则与恢复目录冲突：{directory}；{reason}";
                    return plan;
                }

                bool exists = ProfileValidator.TryReadAttributes(target, out _);
                if (!result.ContainsKey(directory))
                {
                    result.Add(directory, new RestorePlanEntry { RelativePath = directory, Kind = RestoreEntryKind.Directory, Action = exists ? RestoreAction.Keep : RestoreAction.CreateDirectory });
                }
            }

            foreach (SnapshotFile file in manifest.Files)
            {
                if (selectedScope != null && !selectedScope.IncludesFile(file.RelativePath))
                {
                    continue;
                }
                validation = ResolveTarget(current.RootDirectory, file.RelativePath, false, out string target);
                if (!validation.IsValid)
                {
                    plan.Message = validation.Message;
                    return plan;
                }

                string actualRelative = Path.GetRelativePath(current.RootDirectory, target);
                if (currentMatcher.TryMatch(actualRelative, out _, out string reason))
                {
                    plan.Message = $"当前排除规则与恢复文件冲突：{file.RelativePath}；{reason}";
                    return plan;
                }

                if (result.TryGetValue(actualRelative, out RestorePlanEntry? existing))
                {
                    if (existing.Kind != RestoreEntryKind.File)
                    {
                        plan.Message = "恢复文件与现有目录冲突：" + actualRelative;
                        return plan;
                    }

                    existing.AfterLength = file.Length;
                    existing.AfterSha256 = file.Sha256;
                    existing.AfterLastWriteTimeUtc = file.LastWriteTimeUtc;
                    existing.Action = existing.BeforeLength == file.Length && string.Equals(existing.BeforeSha256, file.Sha256, StringComparison.OrdinalIgnoreCase) ? RestoreAction.Keep : RestoreAction.Replace;
                }
                else if (ProfileValidator.TryReadAttributes(target, out _))
                {
                    plan.Message = "恢复文件与当前扫描范围不一致：" + actualRelative;
                    return plan;
                }
                else
                {
                    result.Add(actualRelative, new RestorePlanEntry { RelativePath = actualRelative, Kind = RestoreEntryKind.File, Action = RestoreAction.Add, AfterLength = file.Length, AfterSha256 = file.Sha256, AfterLastWriteTimeUtc = file.LastWriteTimeUtc });
                }
            }

            List<RestorePlanEntry> removedDirectories = new List<RestorePlanEntry>();
            foreach (ScopeEntry entry in currentEntries.Values)
            {
                if (entry.Kind != ScopeEntryKind.Directory || entry.RelativePath == "." || directories.Contains(entry.RelativePath) || selectedScope != null && !selectedScope.RemoveExtras || HasExcludedDescendant(entry.RelativePath, excludedEntries))
                {
                    continue;
                }

                RestorePlanEntry directory = result[entry.RelativePath];
                directory.Action = RestoreAction.RemoveDirectory;
                result.Remove(entry.RelativePath);
                removedDirectories.Add(directory);
            }
            removedDirectories.Sort(CompareRemovedDirectories);

            plan.RootDirectory = current.RootDirectory;
            plan.SnapshotDirectory = verify.SnapshotDirectory!;
            plan.ProfileFingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(current)));
            plan.SnapshotFingerprint = RestorePlan.ComputeSnapshotFingerprint(manifest);
            plan.Entries = new List<RestorePlanEntry>(result.Values);
            plan.Entries.AddRange(removedDirectories);
            plan.Success = true;
            plan.Message = "恢复预览已生成；执行前仍需确认范围、停止软件并重新校验。";
            return plan;
        }

        /// <summary>只依据已校验的历史清单规范化选区，不读取目标或允许选取清单之外的路径。</summary>
        /// <param name="selection">需要核对的显式文件及目录选择。</param>
        /// <param name="manifest">已通过快照结构校验的历史清单。</param>
        /// <param name="normalized">成功时包含独立排序路径及原额外文件策略。</param>
        /// <returns>选区非空、策略互不矛盾且路径及类型属于历史清单时通过。</returns>
        internal static ValidationResult ValidateSelection(RestoreSelection selection, SnapshotManifest manifest, out RestoreSelection normalized)
        {
            normalized = new RestoreSelection { RemoveExtras = selection.RemoveExtras, IgnoreExtraItems = selection.IgnoreExtraItems };
            if (selection.Files == null || selection.Directories == null)
            {
                return ValidationResult.Invalid("恢复文件和目录选择不能为空。");
            }
            if (selection.IgnoreExtraItems && selection.RemoveExtras)
            {
                return ValidationResult.Invalid("保留新增项目的恢复策略不能同时移出新增文件。");
            }

            Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (SnapshotFile file in manifest.Files)
            {
                string path = file.RelativePath.Replace('/', '\\');
                files.Add(path, path);
            }
            HashSet<string> directories = SnapshotManifestReader.GetRequiredDirectories(manifest);
            HashSet<string> selectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in selection.Files)
            {
                if (!SnapshotPaths.TryNormalizeRelative(file, false, out string path) || !files.TryGetValue(path, out string? actual))
                {
                    return ValidationResult.Invalid("选择的文件不属于该备份：" + file);
                }
                if (selectedFiles.Add(actual))
                {
                    normalized.Files.Add(actual);
                }
            }

            HashSet<string> selectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in selection.Directories)
            {
                if (!SnapshotPaths.TryNormalizeRelative(directory, true, out string path) || !directories.TryGetValue(path, out string? actual))
                {
                    return ValidationResult.Invalid("选择的文件夹不属于该备份：" + directory);
                }
                if (selectedDirectories.Add(actual))
                {
                    normalized.Directories.Add(actual);
                }
            }
            if (normalized.Files.Count == 0 && normalized.Directories.Count == 0)
            {
                return ValidationResult.Invalid("请至少选择一个历史文件或文件夹。");
            }
            normalized.Files.Sort(StringComparer.OrdinalIgnoreCase);
            normalized.Directories.Sort(StringComparer.OrdinalIgnoreCase);
            return ValidationResult.Valid();
        }

        /// <summary>构造历史包含范围与本次选择的交集，保留历史排除规则，不扩大为父目录范围。</summary>
        /// <param name="historical">历史快照的规范化范围。</param>
        /// <param name="selection">已根据历史清单校验的独立选择。</param>
        /// <returns>仅包含选中且原本属于历史范围的扫描规则。</returns>
        private static BackupScope RestrictToSelection(BackupScope historical, RestoreSelection selection)
        {
            BackupScope scope = new BackupScope { ExcludedPaths = new List<string>(historical.ExcludedPaths), ExcludedPatterns = new List<string>(historical.ExcludedPatterns) };
            foreach (string included in historical.IncludedFiles)
            {
                if (selection.IncludesFile(included))
                {
                    scope.IncludedFiles.Add(included);
                }
            }

            foreach (string included in historical.IncludedDirectories)
            {
                foreach (string directory in selection.Directories)
                {
                    if (RestoreSelection.IsWithin(directory, included))
                    {
                        scope.IncludedDirectories.Add(directory);
                    }
                    else if (RestoreSelection.IsWithin(included, directory))
                    {
                        scope.IncludedDirectories.Add(included);
                    }
                }
                foreach (string file in selection.Files)
                {
                    if (RestoreSelection.IsWithin(file, included))
                    {
                        scope.IncludedFiles.Add(file);
                    }
                }
            }
            return scope;
        }

        /// <summary>只将选中历史文件加入扫描，避免递归枚举或读取备份后新增内容。</summary>
        /// <param name="historical">历史快照的规范化范围，提供已经冻结的排除规则。</param>
        /// <param name="selection">已校验的恢复选区。</param>
        /// <param name="manifest">已经验证的完整历史清单。</param>
        /// <returns>仅包含历史文件的扫描范围；目录状态由恢复计划单独校验。</returns>
        private static BackupScope RestrictToSnapshotFiles(BackupScope historical, RestoreSelection selection, SnapshotManifest manifest)
        {
            BackupScope scope = new BackupScope { ExcludedPaths = new List<string>(historical.ExcludedPaths), ExcludedPatterns = new List<string>(historical.ExcludedPatterns) };
            foreach (SnapshotFile file in manifest.Files)
            {
                string relative = file.RelativePath.Replace('/', '\\');
                if (selection.IncludesFile(relative))
                {
                    scope.IncludedFiles.Add(relative);
                }
            }
            return scope;
        }

        /// <summary>独立复制冻结范围，防止预览过程修改历史清单。</summary>
        /// <param name="scope">已通过快照校验的范围。</param>
        /// <returns>独立的范围对象。</returns>
        private static BackupScope CopyScope(BackupScope scope)
        {
            return new BackupScope { IncludedFiles = new List<string>(scope.IncludedFiles), IncludedDirectories = new List<string>(scope.IncludedDirectories), ExcludedPaths = new List<string>(scope.ExcludedPaths), ExcludedPatterns = new List<string>(scope.ExcludedPatterns) };
        }

        /// <summary>比较规范化档案中影响目标身份、关联程序和保护规则的内容。</summary>
        /// <param name="first">本次选中的独立档案。</param>
        /// <param name="second">当前档案集合中的独立档案。</param>
        /// <returns>身份、根目录、程序和规则一致时返回 true。</returns>
        private static bool SameProfile(SoftwareProfile first, SoftwareProfile second)
        {
            return first.Id == second.Id && string.Equals(first.Name, second.Name, StringComparison.Ordinal) && string.Equals(first.RootDirectory, second.RootDirectory, StringComparison.OrdinalIgnoreCase) && string.Equals(first.ExecutablePath, second.ExecutablePath, StringComparison.OrdinalIgnoreCase) && SameEntries(first.Scope.IncludedFiles, second.Scope.IncludedFiles) && SameEntries(first.Scope.IncludedDirectories, second.Scope.IncludedDirectories) && SameEntries(first.Scope.ExcludedPaths, second.Scope.ExcludedPaths) && SameEntries(first.Scope.ExcludedPatterns, second.Scope.ExcludedPatterns);
        }

        /// <summary>按 Windows 路径比较规则比较两个规范化规则集合，忽略顺序。</summary>
        /// <param name="first">第一组规则。</param>
        /// <param name="second">第二组规则。</param>
        /// <returns>集合内容相同时返回 true。</returns>
        private static bool SameEntries(List<string> first, List<string> second)
        {
            return new HashSet<string>(first, StringComparer.OrdinalIgnoreCase).SetEquals(second);
        }

        /// <summary>判断额外目录是否包含显式或实际遇到的排除项，避免清理其父目录。</summary>
        /// <param name="directory">当前存在且位于历史范围中的相对目录。</param>
        /// <param name="excludedEntries">已规范化的排除路径及扫描中实际遇到的排除项。</param>
        /// <returns>目录包含排除项时返回 true。</returns>
        private static bool HasExcludedDescendant(string directory, List<string> excludedEntries)
        {
            string prefix = directory + "\\";
            foreach (string excluded in excludedEntries)
            {
                if (string.Equals(directory, excluded, StringComparison.OrdinalIgnoreCase) || excluded.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>令额外目录的后代先于祖先执行删除，同层使用稳定路径顺序。</summary>
        /// <param name="first">第一条目录操作。</param>
        /// <param name="second">第二条目录操作。</param>
        /// <returns>排序比较结果。</returns>
        private static int CompareRemovedDirectories(RestorePlanEntry first, RestorePlanEntry second)
        {
            int comparison = second.RelativePath.Length.CompareTo(first.RelativePath.Length);
            return comparison != 0 ? comparison : StringComparer.OrdinalIgnoreCase.Compare(first.RelativePath, second.RelativePath);
        }

        /// <summary>从扫描副本中移除已经缺失的显式包含项，恢复阶段稍后仍会从清单补回它们。</summary>
        /// <param name="profile">待扫描的历史范围副本。</param>
        /// <param name="selections">文件或目录包含列表。</param>
        /// <param name="directory">列表是否为目录。</param>
        /// <param name="matcher">当前与历史合并的排除规则。</param>
        /// <returns>目标和祖先的校验结果，不创建缺失实体。</returns>
        private ValidationResult RemoveMissingSelections(SoftwareProfile profile, List<string> selections, bool directory, ScopeMatcher matcher)
        {
            for (int index = selections.Count - 1; index >= 0; index--)
            {
                string relative = selections[index];
                if (matcher.TryMatch(relative, out _, out _))
                {
                    continue;
                }

                ValidationResult result = ResolveTarget(profile.RootDirectory, relative, directory, out string target);
                if (!result.IsValid)
                {
                    return result;
                }

                if (!ProfileValidator.TryReadAttributes(target, out _))
                {
                    selections.RemoveAt(index);
                }
            }
            return ValidationResult.Valid();
        }

        /// <summary>解析可能缺失的恢复目标，校验祖先和根目录边界，不创建实体。</summary>
        /// <param name="root">实际软件根目录。</param>
        /// <param name="relative">已校验的相对路径。</param>
        /// <param name="directory">目标要求的实体类型。</param>
        /// <param name="target">成功时的实际或预期路径。</param>
        /// <returns>路径安全检查结果。</returns>
        private ValidationResult ResolveTarget(string root, string relative, bool directory, out string target)
        {
            target = string.Empty;
            if (!SnapshotPaths.TryNormalizeRelative(relative, directory, out string normalized))
            {
                return ValidationResult.Invalid("恢复路径无效：" + relative);
            }

            string candidate = normalized == "." ? root : Path.Combine(root, normalized);
            ValidationResult result = _validator.ResolvePotentialPath(candidate, directory, out target);
            if (!result.IsValid)
            {
                return result;
            }

            if (!SnapshotPaths.Within(target, root))
            {
                return ValidationResult.Invalid("恢复路径超出软件根目录：" + relative);
            }
            return ValidationResult.Valid();
        }
    }
}
