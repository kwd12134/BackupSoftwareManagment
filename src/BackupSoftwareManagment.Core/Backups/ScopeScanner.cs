using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>
    /// 只读扫描用户指定范围，先排除再遍历，生成确定排序的实体清单与纳入文件的内容哈希。
    /// 不修改档案或源文件；扫描结果只代表本次读取，备份仍需重新核对源文件集合和内容。
    /// </summary>
    public sealed class ScopeScanner
    {
        private readonly ProfileValidator _validator;

        /// <summary>
        /// 复用档案校验器的本机路径、目录重叠和重解析点边界。
        /// </summary>
        /// <param name="validator">应用组合入口创建的档案校验器。</param>
        public ScopeScanner(ProfileValidator validator)
        {
            _validator = validator;
        }

        /// <summary>
        /// 对独立档案副本扫描实际范围并校验内容，排除优先于包含，目录链接和 exe 不进入有效清单。
        /// 取消抛出 OperationCanceledException，技术访问异常交给调用层处理；存在阻断条目时仍返回完整预览。
        /// </summary>
        /// <param name="profile">本次要预览的档案，扫描不修改该对象或其列表。</param>
        /// <param name="profiles">当前档案集合，用于重新检查名称和根目录冲突。</param>
        /// <param name="cancellationToken">取消本次枚举及文件哈希的令牌。</param>
        /// <param name="progress">可选进度接收方；文件校验开始前报告路径及确定的文件总数。</param>
        /// <returns>独立档案、排序条目及结果；基础档案无效时 Success 为 false。</returns>
        public ScopeScanResult Scan(SoftwareProfile profile, IReadOnlyList<SoftwareProfile> profiles, CancellationToken cancellationToken, IProgress<BackupProgress>? progress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScopeScanResult result = new ScopeScanResult();
            ValidationResult validation = _validator.ValidateCatalog(new[] { profile });
            if (!validation.IsValid)
            {
                result.Message = validation.Message;
                return result;
            }

            SoftwareProfile copy = CloneProfile(profile);
            result.Profile = copy;
            validation = _validator.ValidateForScan(copy, profiles);
            if (!validation.IsValid)
            {
                result.Message = validation.Message;
                return result;
            }

            NormalizeScope(copy, cancellationToken);
            ScopeMatcher matcher = new ScopeMatcher(copy.Scope);
            SortedDictionary<string, ScopeEntry> entries = new SortedDictionary<string, ScopeEntry>(StringComparer.OrdinalIgnoreCase);
            progress?.Report(new BackupProgress { Message = "正在扫描范围" });
            List<string> directories = new List<string>(copy.Scope.IncludedDirectories);
            directories.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in directories)
            {
                VisitPath(copy.RootDirectory, directory, ScopeEntryKind.Directory, matcher, entries, cancellationToken);
            }

            List<string> files = new List<string>(copy.Scope.IncludedFiles);
            files.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                VisitPath(copy.RootDirectory, file, ScopeEntryKind.File, matcher, entries, cancellationToken);
            }

            result.Entries = new List<ScopeEntry>(entries.Values);
            int totalFiles = result.FileCount;
            int completedFiles = 0;
            byte[] buffer = new byte[64 * 1024];
            foreach (ScopeEntry entry in result.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Kind != ScopeEntryKind.File || entry.Disposition != ScopeEntryDisposition.Included)
                {
                    continue;
                }

                progress?.Report(new BackupProgress { Message = "正在校验文件：" + entry.RelativePath, CompletedFiles = completedFiles, TotalFiles = totalFiles });
                HashFile(copy.RootDirectory, entry, buffer, cancellationToken);
                completedFiles++;
            }

            cancellationToken.ThrowIfCancellationRequested();
            result.Success = true;
            result.Message = result.CanBackup ? "范围扫描完成，可创建备份。" : "范围扫描完成，请检查阻断条目或补充有效范围。";
            progress?.Report(new BackupProgress { Message = "范围扫描完成", CompletedFiles = completedFiles, TotalFiles = totalFiles });
            return result;
        }

        /// <summary>
        /// 在结构校验通过后复制档案及四个可变范围列表，不共享调用方的可编辑集合。
        /// </summary>
        /// <param name="profile">已经通过结构校验的输入档案。</param>
        /// <returns>内容相同的独立对象。</returns>
        internal static SoftwareProfile CloneProfile(SoftwareProfile profile)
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

        /// <summary>
        /// 在独立副本上统一包含、排除路径及通配规则固定前缀，使可解析的短路径与实际条目一致，不改变排除优先级。
        /// </summary>
        /// <param name="profile">本次扫描的独立档案副本。</param>
        /// <param name="cancellationToken">取消规范化过程的令牌。</param>
        internal void NormalizeScope(SoftwareProfile profile, CancellationToken cancellationToken)
        {
            NormalizeScopeEntries(profile.RootDirectory, profile.Scope.ExcludedPaths, exclusionMatcher: null, cancellationToken);

            for (int index = 0; index < profile.Scope.ExcludedPatterns.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string pattern = profile.Scope.ExcludedPatterns[index];
                int firstWildcard = pattern.IndexOfAny(new[] { '*', '?' });
                int separator = firstWildcard < 0 ? pattern.LastIndexOf('\\') : pattern.LastIndexOf('\\', firstWildcard);
                if (separator < 0)
                {
                    continue;
                }

                string prefix = NormalizeScopePath(profile.RootDirectory, pattern.Substring(0, separator));
                profile.Scope.ExcludedPatterns[index] = prefix + pattern.Substring(separator);
            }

            ScopeMatcher matcher = new ScopeMatcher(profile.Scope);
            NormalizeScopeEntries(profile.RootDirectory, profile.Scope.IncludedFiles, matcher, cancellationToken);
            NormalizeScopeEntries(profile.RootDirectory, profile.Scope.IncludedDirectories, matcher, cancellationToken);
        }

        /// <summary>
        /// 规范化并保序去重扫描副本中的路径列表；只更新规则文本，后续遍历仍负责判断排除、缺失和阻断。
        /// </summary>
        /// <param name="rootDirectory">已规范化的软件根目录。</param>
        /// <param name="entries">本次扫描独立持有的包含或排除路径列表。</param>
        /// <param name="exclusionMatcher">规范化包含项时先判断排除；规范化排除规则自身时为 null。</param>
        /// <param name="cancellationToken">取消规范化过程的令牌。</param>
        private void NormalizeScopeEntries(string rootDirectory, List<string> entries, ScopeMatcher? exclusionMatcher, CancellationToken cancellationToken)
        {
            List<string> normalizedEntries = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string normalized = NormalizeScopePath(rootDirectory, entry, exclusionMatcher);
                if (seen.Add(normalized))
                {
                    normalizedEntries.Add(normalized);
                }
            }

            entries.Clear();
            entries.AddRange(normalizedEntries);
        }

        /// <summary>
        /// 从根目录逐段解析范围路径，已命中的排除项不访问；遇到排除目录、缺失目标或重解析点就保留余下名称。
        /// </summary>
        /// <param name="rootDirectory">已规范化的软件根目录。</param>
        /// <param name="relativePath">已经过文本校验的包含、排除路径或通配规则固定前缀。</param>
        /// <param name="exclusionMatcher">包含项使用已规范化的排除规则；排除规则自身不再次匹配。</param>
        /// <returns>能收敛的实际相对路径；无法安全解析的后缀保持原名，未排除链接仍由扫描阻断。</returns>
        private string NormalizeScopePath(string rootDirectory, string relativePath, ScopeMatcher? exclusionMatcher = null)
        {
            if (relativePath == "." || exclusionMatcher != null && exclusionMatcher.TryMatch(relativePath, out _, out _))
            {
                return relativePath;
            }

            string current = rootDirectory;
            string[] segments = relativePath.Split('\\');
            for (int index = 0; index < segments.Length; index++)
            {
                if (exclusionMatcher != null && exclusionMatcher.TryMatch(Path.GetRelativePath(rootDirectory, current), out _, out _))
                {
                    for (int remaining = index; remaining < segments.Length; remaining++)
                    {
                        current = Path.Combine(current, segments[remaining]);
                    }

                    return Path.GetRelativePath(rootDirectory, current);
                }

                current = Path.Combine(current, segments[index]);
                if (!ProfileValidator.TryReadAttributes(current, out FileAttributes attributes) || (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    for (int remaining = index + 1; remaining < segments.Length; remaining++)
                    {
                        current = Path.Combine(current, segments[remaining]);
                    }

                    return Path.GetRelativePath(rootDirectory, current);
                }

                bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                string resolvedPath;
                ValidationResult validation = isDirectory ? _validator.ResolveLocalDirectory(current, out resolvedPath) : _validator.ResolveLocalFile(current, out resolvedPath);
                if (!validation.IsValid || (!isDirectory && index < segments.Length - 1))
                {
                    return relativePath;
                }

                current = resolvedPath;
            }

            return Path.GetRelativePath(rootDirectory, current);
        }

        /// <summary>
        /// 先检查路径及祖先排除，再读取当前实体和递归子项；清单按实际相对路径去重，不跟随重解析点。
        /// </summary>
        /// <param name="rootDirectory">本次实际软件根目录。</param>
        /// <param name="relativePath">待处理的相对路径。</param>
        /// <param name="expectedKind">明确包含项的期望类型；枚举子项时为 null。</param>
        /// <param name="matcher">本次冻结范围的排除匹配器。</param>
        /// <param name="entries">按 Windows 路径比较排序和去重的结果集合。</param>
        /// <param name="cancellationToken">取消枚举的令牌。</param>
        private void VisitPath(string rootDirectory, string relativePath, ScopeEntryKind? expectedKind, ScopeMatcher matcher, SortedDictionary<string, ScopeEntry> entries, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (matcher.TryMatch(relativePath, out string excludedPath, out string exclusionReason))
            {
                AddExcludedEntry(rootDirectory, relativePath, excludedPath, exclusionReason, expectedKind, entries);
                return;
            }

            string fullPath = Path.GetFullPath(Path.Combine(rootDirectory, relativePath));
            string resolvedPath = fullPath;
            ScopeEntry entry = new ScopeEntry { RelativePath = relativePath, Kind = expectedKind ?? ScopeEntryKind.File };
            if (expectedKind.HasValue)
            {
                ValidationResult selectedValidation = expectedKind.Value == ScopeEntryKind.Directory ? _validator.ResolveLocalDirectory(fullPath, out resolvedPath) : _validator.ResolveLocalFile(fullPath, out resolvedPath);
                if (!selectedValidation.IsValid)
                {
                    entry.Disposition = ScopeEntryDisposition.Blocked;
                    entry.Reason = selectedValidation.Message;
                    entries[relativePath] = entry;
                    return;
                }

                fullPath = resolvedPath;
            }

            if (!ProfileValidator.TryReadAttributes(fullPath, out FileAttributes attributes))
            {
                entry.Disposition = ScopeEntryDisposition.Blocked;
                entry.Reason = "所选路径不存在或已在扫描期间移除。";
                entries[relativePath] = entry;
                return;
            }

            entry.Kind = (attributes & FileAttributes.Directory) != 0 ? ScopeEntryKind.Directory : ScopeEntryKind.File;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                entry.Disposition = ScopeEntryDisposition.Blocked;
                entry.Reason = "未排除的目录链接或重解析点不能进入备份。";
                entries[relativePath] = entry;
                return;
            }

            if (!expectedKind.HasValue)
            {
                ValidationResult validation = entry.Kind == ScopeEntryKind.Directory ? _validator.ResolveLocalDirectory(fullPath, out resolvedPath) : _validator.ResolveLocalFile(fullPath, out resolvedPath);
                if (!validation.IsValid)
                {
                    entry.Disposition = ScopeEntryDisposition.Blocked;
                    entry.Reason = validation.Message;
                    entries[relativePath] = entry;
                    return;
                }
            }

            relativePath = Path.GetRelativePath(rootDirectory, resolvedPath);
            entry.RelativePath = relativePath;
            if (Path.IsPathRooted(relativePath) || relativePath == ".." || relativePath.StartsWith("..\\", StringComparison.Ordinal))
            {
                entry.Disposition = ScopeEntryDisposition.Blocked;
                entry.Reason = "路径实际位置已越出软件根目录。";
                entries[relativePath] = entry;
                return;
            }

            if (matcher.TryMatch(relativePath, out excludedPath, out exclusionReason))
            {
                AddExcludedEntry(rootDirectory, relativePath, excludedPath, exclusionReason, entry.Kind, entries);
                return;
            }

            if (expectedKind.HasValue && entry.Kind != expectedKind.Value)
            {
                entry.Disposition = ScopeEntryDisposition.Blocked;
                entry.Reason = "所选实体类型已与包含规则不一致。";
                entries[relativePath] = entry;
                return;
            }

            if (entries.ContainsKey(relativePath))
            {
                return;
            }

            if (entry.Kind == ScopeEntryKind.File && string.Equals(Path.GetExtension(relativePath), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                entry.Disposition = ScopeEntryDisposition.Blocked;
                entry.Reason = "程序 exe 沿用原备份方式，请先调整范围或显式排除。";
                entries[relativePath] = entry;
                return;
            }

            entry.Disposition = ScopeEntryDisposition.Included;
            entries.Add(relativePath, entry);
            if (entry.Kind == ScopeEntryKind.Directory)
            {
                string[] children = Directory.GetFileSystemEntries(resolvedPath);
                Array.Sort(children, StringComparer.OrdinalIgnoreCase);
                foreach (string child in children)
                {
                    VisitPath(rootDirectory, Path.GetRelativePath(rootDirectory, child), expectedKind: null, matcher, entries, cancellationToken);
                }
            }
        }

        /// <summary>
        /// 只记录最上层命中的排除实体，不列举其子项，也不读取排除文件内容。
        /// </summary>
        /// <param name="rootDirectory">实际软件根目录。</param>
        /// <param name="candidatePath">原候选相对路径。</param>
        /// <param name="excludedPath">最上层排除路径。</param>
        /// <param name="reason">命中的用户规则。</param>
        /// <param name="expectedKind">候选项已知类型，可为空。</param>
        /// <param name="entries">需要合并的预览集合。</param>
        private static void AddExcludedEntry(string rootDirectory, string candidatePath, string excludedPath, string reason, ScopeEntryKind? expectedKind, SortedDictionary<string, ScopeEntry> entries)
        {
            if (entries.ContainsKey(excludedPath))
            {
                return;
            }

            ScopeEntryKind kind = ScopeEntryKind.Directory;
            if (string.Equals(candidatePath, excludedPath, StringComparison.OrdinalIgnoreCase))
            {
                kind = expectedKind ?? ScopeEntryKind.File;
                if (!expectedKind.HasValue && ProfileValidator.TryReadAttributes(Path.Combine(rootDirectory, excludedPath), out FileAttributes attributes))
                {
                    kind = (attributes & FileAttributes.Directory) != 0 ? ScopeEntryKind.Directory : ScopeEntryKind.File;
                }
            }

            entries.Add(excludedPath, new ScopeEntry { RelativePath = excludedPath, Kind = kind, Disposition = ScopeEntryDisposition.Excluded, Reason = reason });
        }

        /// <summary>
        /// 重新校验实体路径，以只共享读取的流计算 SHA-256，并核对读取前后大小和时间；变化时将条目标记为阻断。
        /// </summary>
        /// <param name="rootDirectory">本次实际软件根目录。</param>
        /// <param name="entry">需要补全内容版本的纳入文件条目。</param>
        /// <param name="buffer">本次扫描复用的读取缓冲区。</param>
        /// <param name="cancellationToken">取消读取和哈希的令牌。</param>
        private void HashFile(string rootDirectory, ScopeEntry entry, byte[] buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.Combine(rootDirectory, entry.RelativePath);
            ValidationResult validation = _validator.ResolveLocalFile(fullPath, out string resolvedPath);
            if (!validation.IsValid || !string.Equals(fullPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
            {
                entry.Disposition = ScopeEntryDisposition.Blocked;
                entry.Reason = validation.IsValid ? "文件实际位置已在扫描期间变化。" : validation.Message;
                return;
            }

            FileInfo information = new FileInfo(resolvedPath);
            long length = information.Length;
            DateTime lastWriteTime = information.LastWriteTimeUtc;
            using FileStream stream = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024, options: FileOptions.SequentialScan);
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long bytesRead = 0;
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, count);
                bytesRead += count;
            }

            cancellationToken.ThrowIfCancellationRequested();
            information.Refresh();
            if (bytesRead != length || stream.Length != length || information.Length != length || information.LastWriteTimeUtc != lastWriteTime)
            {
                entry.Disposition = ScopeEntryDisposition.Blocked;
                entry.Reason = "文件在读取期间发生变化，请停止修改后重新扫描。";
                return;
            }

            entry.Length = length;
            entry.LastWriteTimeUtc = lastWriteTime;
            entry.Sha256 = Convert.ToHexString(hash.GetHashAndReset());
        }
    }
}
