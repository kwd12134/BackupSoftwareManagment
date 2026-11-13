using System;
using System.Collections.Generic;
using System.IO;
using BackupSoftwareManagment.Core.Models;

namespace BackupSoftwareManagment.Core.Services
{
    /// <summary>
    /// 校验软件档案、手工选择范围及相对路径边界，不递归扫描范围，不创建目录或读写配置。
    /// 实体校验只反映当前选择时刻，后续备份仍需重新检查目录内文件、链接和 exe 边界。
    /// </summary>
    public sealed class ProfileValidator
    {
        private readonly string _dataDirectory;

        /// <summary>
        /// 保存工具数据目录，用于拒绝与软件根目录重叠的档案；不访问受管软件目录。
        /// </summary>
        /// <param name="dataDirectory">由应用启动入口提供的工具数据目录绝对路径。</param>
        public ProfileValidator(string dataDirectory)
        {
            _dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        }

        /// <summary>
        /// 校验新建或编辑草稿及所选现有实体；成功后规范化草稿名称、路径和范围，失败时不修改草稿。
        /// 技术访问异常向负责本次编辑操作的界面层传播；相同 ID 的现有档案视为被编辑对象。
        /// </summary>
        /// <param name="profile">待保存的草稿。</param>
        /// <param name="existingProfiles">当前已加载的档案集合。</param>
        /// <returns>校验结果；空范围允许保存，直接包含 exe 文件不允许保存。</returns>
        public ValidationResult Validate(SoftwareProfile profile, IReadOnlyList<SoftwareProfile> existingProfiles)
        {
            return ValidateProfile(profile, existingProfiles, resolveScopeEntries: true);
        }

        /// <summary>
        /// 为扫描校验档案结构、根目录和关联程序，将范围实体的排除与阻断判断留给扫描器逐项展示。
        /// </summary>
        /// <param name="profile">扫描器持有的独立草稿，成功后规范化。</param>
        /// <param name="existingProfiles">当前已加载的档案集合。</param>
        /// <returns>档案基础校验结果；技术访问异常向操作边界传播。</returns>
        internal ValidationResult ValidateForScan(SoftwareProfile profile, IReadOnlyList<SoftwareProfile> existingProfiles)
        {
            return ValidateProfile(profile, existingProfiles, resolveScopeEntries: false);
        }

        /// <summary>
        /// 复用档案实体校验流程；编辑时一并检查范围实体，扫描时由逐项遍历决定排除或阻断。
        /// </summary>
        /// <param name="profile">成功后接收规范化值的独立草稿。</param>
        /// <param name="existingProfiles">用于检查名称和根目录冲突的现有档案。</param>
        /// <param name="resolveScopeEntries">编辑保存时为 true，扫描准备阶段为 false。</param>
        /// <returns>校验结果，失败时不修改草稿。</returns>
        private ValidationResult ValidateProfile(SoftwareProfile profile, IReadOnlyList<SoftwareProfile> existingProfiles, bool resolveScopeEntries)
        {
            ValidationResult result = NormalizeProfile(profile, out SoftwareProfile normalized);
            if (!result.IsValid)
            {
                return result;
            }

            result = ValidateCatalog(existingProfiles);
            if (!result.IsValid)
            {
                return ValidationResult.Invalid("现有档案数据无效：" + result.Message);
            }

            result = ResolvePath(normalized.RootDirectory, isDirectory: true, mustExist: true, resolvedPath: out string rootDirectory);
            if (!result.IsValid)
            {
                return ValidationResult.Invalid("软件根目录：" + result.Message);
            }

            normalized.RootDirectory = rootDirectory;
            result = ResolvePath(_dataDirectory, isDirectory: true, mustExist: false, resolvedPath: out string dataDirectory);
            if (!result.IsValid)
            {
                return ValidationResult.Invalid("工具数据目录：" + result.Message);
            }

            if (PathsOverlap(rootDirectory, dataDirectory))
            {
                return ValidationResult.Invalid("软件根目录不能与工具数据目录相同或互为父子目录。");
            }

            foreach (SoftwareProfile existing in existingProfiles)
            {
                if (existing.Id == normalized.Id)
                {
                    continue;
                }

                if (string.Equals(existing.Name.Trim(), normalized.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return ValidationResult.Invalid("已有同名软件档案，请使用不同名称。");
                }

                string existingRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(existing.RootDirectory));
                if (TryReadAttributes(existingRoot, out _))
                {
                    result = ResolvePath(existingRoot, isDirectory: true, mustExist: true, resolvedPath: out existingRoot);
                    if (!result.IsValid)
                    {
                        return ValidationResult.Invalid($"档案“{existing.Name}”的根目录无效：{result.Message}");
                    }
                }

                if (PathsOverlap(rootDirectory, existingRoot))
                {
                    return ValidationResult.Invalid($"软件根目录与档案“{existing.Name}”相同或互为父子目录。");
                }
            }

            if (normalized.ExecutablePath != null)
            {
                result = ResolvePath(normalized.ExecutablePath, isDirectory: false, mustExist: true, resolvedPath: out string executablePath);
                if (!result.IsValid)
                {
                    return ValidationResult.Invalid("关联程序：" + result.Message);
                }

                if (!IsWithin(executablePath, rootDirectory) || !string.Equals(Path.GetExtension(executablePath), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return ValidationResult.Invalid("关联程序必须是软件根目录内现有的 .exe 文件。");
                }

                normalized.ExecutablePath = executablePath;
            }

            if (resolveScopeEntries)
            {
                result = ResolveScopeEntries(rootDirectory, normalized.Scope.IncludedFiles, isDirectory: false, mustExist: true, rejectExecutable: true);
                if (!result.IsValid)
                {
                    return ValidationResult.Invalid("包含文件：" + result.Message);
                }

                result = ResolveScopeEntries(rootDirectory, normalized.Scope.IncludedDirectories, isDirectory: true, mustExist: true, rejectExecutable: false);
                if (!result.IsValid)
                {
                    return ValidationResult.Invalid("包含目录：" + result.Message);
                }

                result = ResolveScopeEntries(rootDirectory, normalized.Scope.ExcludedPaths, isDirectory: null, mustExist: false, rejectExecutable: false);
                if (!result.IsValid)
                {
                    return ValidationResult.Invalid("排除路径：" + result.Message);
                }
            }

            profile.Name = normalized.Name;
            profile.RootDirectory = normalized.RootDirectory;
            profile.ExecutablePath = normalized.ExecutablePath;
            profile.Scope = normalized.Scope;
            return ValidationResult.Valid();
        }

        /// <summary>
        /// 校验现有本机目录并返回实际绝对路径，拒绝网络目录及目标和祖先中的重解析点。
        /// </summary>
        /// <param name="path">待校验的本机绝对目录路径。</param>
        /// <param name="resolvedPath">成功时为规范化实际路径，失败时为空。</param>
        /// <returns>实体校验结果；技术访问异常向调用层传播，不创建或持续锁定目录。</returns>
        public ValidationResult ResolveLocalDirectory(string path, out string resolvedPath)
        {
            return ResolveLocalEntity(path, isDirectory: true, resolvedPath: out resolvedPath);
        }

        /// <summary>
        /// 校验现有本机文件并返回实际绝对路径，拒绝网络路径及目标和祖先中的重解析点。
        /// </summary>
        /// <param name="path">待校验的本机绝对文件路径。</param>
        /// <param name="resolvedPath">成功时为规范化实际路径，失败时为空。</param>
        /// <returns>实体校验结果；技术访问异常向调用层传播，不读取内容或持续锁定文件。</returns>
        public ValidationResult ResolveLocalFile(string path, out string resolvedPath)
        {
            return ResolveLocalEntity(path, isDirectory: false, resolvedPath: out resolvedPath);
        }

        /// <summary>解析允许缺失的本机目标及其现有祖先，不创建文件或目录。</summary>
        /// <param name="path">经过文本校验的本机绝对路径。</param>
        /// <param name="isDirectory">目标存在时要求的实体类型。</param>
        /// <param name="resolvedPath">成功时为规范化的目标路径。</param>
        /// <returns>路径及现有祖先的校验结果。</returns>
        internal ValidationResult ResolvePotentialPath(string path, bool isDirectory, out string resolvedPath)
        {
            ValidationResult result = NormalizeAbsolutePath(path, out string normalized);
            if (!result.IsValid)
            {
                resolvedPath = string.Empty;
                return result;
            }

            return ResolvePath(normalized, isDirectory, mustExist: false, out resolvedPath);
        }

        /// <summary>
        /// 将公开实体入口的文本校验与现有路径解析顺序连接，不另建路径规则。
        /// </summary>
        /// <param name="path">待校验的绝对路径。</param>
        /// <param name="isDirectory">期望目录时为 true，期望文件时为 false。</param>
        /// <param name="resolvedPath">成功时的实际路径。</param>
        /// <returns>文本或实体校验结果。</returns>
        private static ValidationResult ResolveLocalEntity(string path, bool isDirectory, out string resolvedPath)
        {
            ValidationResult result = NormalizeAbsolutePath(path, out resolvedPath);
            if (!result.IsValid)
            {
                return result;
            }

            return ResolvePath(resolvedPath, isDirectory: isDirectory, mustExist: true, resolvedPath: out resolvedPath);
        }

        /// <summary>
        /// 校验历史冻结档案的结构及关联程序路径归属，返回独立规范化副本，不依赖当前工具数据目录、其他档案或来源在线状态。
        /// </summary>
        /// <param name="profile">从快照清单构造的冻结档案，不会被修改。</param>
        /// <param name="normalized">成功时供范围匹配使用的独立规范化副本，失败时不得使用。</param>
        /// <returns>纯文本结构校验结果，不访问任何文件系统实体。</returns>
        internal ValidationResult ValidateStoredProfile(SoftwareProfile profile, out SoftwareProfile normalized)
        {
            ValidationResult result = NormalizeProfile(profile, out normalized);
            if (!result.IsValid)
            {
                return result;
            }

            if (normalized.ExecutablePath != null && !IsWithin(normalized.ExecutablePath, normalized.RootDirectory))
            {
                return ValidationResult.Invalid("关联程序路径必须位于软件根目录内。");
            }

            return ValidationResult.Valid();
        }

        /// <summary>
        /// 检查持久化档案的结构、相对路径、ID、名称及目录文本重叠，不检查目录是否在线或解析实体别名。
        /// 不修改输入，使已离线档案仍可加载及删除；JSON null 值在此边界明确拒绝。
        /// </summary>
        /// <param name="profiles">反序列化后的档案集合。</param>
        /// <returns>结构和路径文本符合要求时通过，否则返回具体原因。</returns>
        public ValidationResult ValidateCatalog(IReadOnlyList<SoftwareProfile> profiles)
        {
            if (profiles == null)
            {
                return ValidationResult.Invalid("档案集合不能为 null。");
            }

            HashSet<Guid> ids = new HashSet<Guid>();
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> roots = new List<string>();
            foreach (SoftwareProfile profile in profiles)
            {
                ValidationResult result = NormalizeProfile(profile, out SoftwareProfile normalized);
                if (!result.IsValid)
                {
                    return result;
                }

                if (!ids.Add(normalized.Id))
                {
                    return ValidationResult.Invalid("档案 ID 重复。");
                }

                if (!names.Add(normalized.Name))
                {
                    return ValidationResult.Invalid("档案名称重复。");
                }

                if (normalized.ExecutablePath != null && !IsWithin(normalized.ExecutablePath, normalized.RootDirectory))
                {
                    return ValidationResult.Invalid("关联程序路径必须位于软件根目录内。");
                }

                if (PathsOverlap(normalized.RootDirectory, _dataDirectory))
                {
                    return ValidationResult.Invalid("软件根目录不能与工具数据目录相同或互为父子目录。");
                }

                foreach (string root in roots)
                {
                    if (PathsOverlap(normalized.RootDirectory, root))
                    {
                        return ValidationResult.Invalid("软件根目录重复或互为父子目录。");
                    }
                }

                roots.Add(normalized.RootDirectory);
            }

            return ValidationResult.Valid();
        }

        /// <summary>
        /// 将选择器返回的现有本机文件或目录转成根目录内的规范化相对路径，拒绝链接及越界路径。
        /// </summary>
        /// <param name="rootDirectory">软件根目录的绝对路径。</param>
        /// <param name="selectedPath">用户选择的文件或目录绝对路径。</param>
        /// <param name="isDirectory">选择目录时为 true，选择文件时为 false。</param>
        /// <param name="relativePath">成功时为相对路径；选中根目录本身时为“.”，失败时为空。</param>
        /// <returns>转换及实体校验结果；文件是否可包含到备份由档案校验继续判断。</returns>
        public ValidationResult TryGetRelativePath(string rootDirectory, string selectedPath, bool isDirectory, out string relativePath)
        {
            relativePath = string.Empty;
            ValidationResult result = NormalizeAbsolutePath(rootDirectory, out string normalizedRoot);
            if (!result.IsValid)
            {
                return result;
            }

            result = NormalizeAbsolutePath(selectedPath, out string normalizedSelected);
            if (!result.IsValid)
            {
                return result;
            }

            result = ResolvePath(normalizedRoot, isDirectory: true, mustExist: true, resolvedPath: out normalizedRoot);
            if (!result.IsValid)
            {
                return result;
            }

            result = ResolvePath(normalizedSelected, isDirectory: isDirectory, mustExist: true, resolvedPath: out normalizedSelected);
            if (!result.IsValid)
            {
                return result;
            }

            if (!IsWithin(normalizedSelected, normalizedRoot))
            {
                return ValidationResult.Invalid("只能选择软件根目录内的文件或目录。");
            }

            relativePath = Path.GetRelativePath(normalizedRoot, normalizedSelected);
            return ValidationResult.Valid();
        }

        /// <summary>
        /// 检查单个档案的可序列化结构并生成规范化副本，不访问文件系统或修改原档案。
        /// </summary>
        /// <param name="profile">可能含 JSON null 值的输入档案。</param>
        /// <param name="normalized">成功时可用的规范化副本。</param>
        /// <returns>结构校验结果。</returns>
        private static ValidationResult NormalizeProfile(SoftwareProfile? profile, out SoftwareProfile normalized)
        {
            normalized = new SoftwareProfile();
            if (profile == null || profile.Id == Guid.Empty)
            {
                return ValidationResult.Invalid("档案不能为空，且必须具有非空 ID。");
            }

            if (string.IsNullOrWhiteSpace(profile.Name))
            {
                return ValidationResult.Invalid("请输入软件名称。");
            }

            if (profile.Scope == null || profile.Scope.IncludedFiles == null || profile.Scope.IncludedDirectories == null || profile.Scope.ExcludedPaths == null || profile.Scope.ExcludedPatterns == null)
            {
                return ValidationResult.Invalid("备份范围及其四个列表不能为 null。");
            }

            ValidationResult result = NormalizeAbsolutePath(profile.RootDirectory, out string rootDirectory);
            if (!result.IsValid)
            {
                return ValidationResult.Invalid("软件根目录：" + result.Message);
            }

            string? executablePath = null;
            if (!string.IsNullOrWhiteSpace(profile.ExecutablePath))
            {
                result = NormalizeAbsolutePath(profile.ExecutablePath, out string normalizedExecutable);
                if (!result.IsValid)
                {
                    return ValidationResult.Invalid("关联程序：" + result.Message);
                }

                if (!string.Equals(Path.GetExtension(normalizedExecutable), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return ValidationResult.Invalid("关联程序的扩展名必须为 .exe。");
                }

                executablePath = normalizedExecutable;
            }

            BackupScope scope = new BackupScope();
            result = NormalizeEntries(profile.Scope.IncludedFiles, allowRoot: false, allowPattern: false, normalized: out List<string> includedFiles);
            if (!result.IsValid)
            {
                return ValidationResult.Invalid("包含文件：" + result.Message);
            }

            foreach (string file in includedFiles)
            {
                if (string.Equals(Path.GetExtension(file), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return ValidationResult.Invalid("包含文件不能直接选择 exe，程序 exe 沿用原有备份方式。");
                }
            }

            scope.IncludedFiles = includedFiles;
            result = NormalizeEntries(profile.Scope.IncludedDirectories, allowRoot: true, allowPattern: false, normalized: out List<string> includedDirectories);
            if (!result.IsValid)
            {
                return ValidationResult.Invalid("包含目录：" + result.Message);
            }

            scope.IncludedDirectories = includedDirectories;
            result = NormalizeEntries(profile.Scope.ExcludedPaths, allowRoot: true, allowPattern: false, normalized: out List<string> excludedPaths);
            if (!result.IsValid)
            {
                return ValidationResult.Invalid("排除路径：" + result.Message);
            }

            scope.ExcludedPaths = excludedPaths;
            result = NormalizeEntries(profile.Scope.ExcludedPatterns, allowRoot: false, allowPattern: true, normalized: out List<string> excludedPatterns);
            if (!result.IsValid)
            {
                return ValidationResult.Invalid("排除规则：" + result.Message);
            }

            scope.ExcludedPatterns = excludedPatterns;
            normalized.Id = profile.Id;
            normalized.Name = profile.Name.Trim();
            normalized.RootDirectory = rootDirectory;
            normalized.ExecutablePath = executablePath;
            normalized.Scope = scope;
            normalized.Notes = profile.Notes;
            return ValidationResult.Valid();
        }

        /// <summary>
        /// 将相对路径列表规范化并按 Windows 大小写规则去重，只保存规则文本，不执行通配匹配。
        /// </summary>
        /// <param name="entries">已确认非 null 的输入列表，元素仍可能来自 JSON null。</param>
        /// <param name="allowRoot">是否允许“.”表示整个根目录。</param>
        /// <param name="allowPattern">是否允许每个相对路径段中的 * 和 ?，不支持 ** 或正则语法。</param>
        /// <param name="normalized">规范化并去重后的列表。</param>
        /// <returns>路径文本校验结果。</returns>
        private static ValidationResult NormalizeEntries(IReadOnlyList<string> entries, bool allowRoot, bool allowPattern, out List<string> normalized)
        {
            normalized = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    return ValidationResult.Invalid("路径或规则不能为 null、空文本或空白。");
                }

                string path = entry.Replace('/', '\\');
                if (path == "." && allowRoot && !allowPattern)
                {
                    if (seen.Add(path))
                    {
                        normalized.Add(path);
                    }

                    continue;
                }

                if (Path.IsPathRooted(path) || path.Contains(':'))
                {
                    return ValidationResult.Invalid("必须使用根目录内的相对路径，不允许绝对路径或数据流语法。");
                }

                if (allowPattern && path.Contains("**", StringComparison.Ordinal))
                {
                    return ValidationResult.Invalid("排除规则只支持普通 * 和 ? 通配符，不支持 **。");
                }

                string[] segments = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0)
                {
                    return ValidationResult.Invalid("请输入有效相对路径。");
                }

                foreach (string segment in segments)
                {
                    ValidationResult result = ValidateSegment(segment, allowPattern: allowPattern);
                    if (!result.IsValid)
                    {
                        return result;
                    }
                }

                path = string.Join("\\", segments);
                if (seen.Add(path))
                {
                    normalized.Add(path);
                }
            }

            return ValidationResult.Valid();
        }

        /// <summary>
        /// 校验普通本机盘符绝对路径的语法，统一分隔符并移除非根目录的结尾分隔符，不访问磁盘。
        /// </summary>
        /// <param name="path">用户输入或持久化输入。</param>
        /// <param name="normalized">成功时的普通 DOS 绝对路径。</param>
        /// <returns>格式校验结果；UNC、设备路径、父级跳转及 ADS 均拒绝。</returns>
        private static ValidationResult NormalizeAbsolutePath(string? path, out string normalized)
        {
            normalized = string.Empty;
            if (string.IsNullOrWhiteSpace(path))
            {
                return ValidationResult.Invalid("请输入本机绝对路径。");
            }

            string value = path.Replace('/', '\\');
            if (value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\')
            {
                return ValidationResult.Invalid("只接受本机盘符绝对路径，不支持 UNC、设备路径或相对路径。");
            }

            string[] segments = value.Substring(3).Split('\\', StringSplitOptions.RemoveEmptyEntries);
            foreach (string segment in segments)
            {
                ValidationResult result = ValidateSegment(segment, allowPattern: false);
                if (!result.IsValid)
                {
                    return result;
                }
            }

            normalized = char.ToUpperInvariant(value[0]) + ":\\" + string.Join("\\", segments);
            return ValidationResult.Valid();
        }

        /// <summary>
        /// 拒绝 Windows 路径段中的跳转、尾随点空格、保留设备名和非法字符，不查询文件系统。
        /// </summary>
        /// <param name="segment">单个路径段。</param>
        /// <param name="allowPattern">是否允许 * 和 ? 作为待保存的通配文本。</param>
        /// <returns>单段格式校验结果。</returns>
        private static ValidationResult ValidateSegment(string segment, bool allowPattern)
        {
            if (segment == "." || segment == ".." || segment.EndsWith('.') || segment.EndsWith(' '))
            {
                return ValidationResult.Invalid("路径不允许 .、.. 跳转或以点、空格结尾的名称。");
            }

            foreach (char character in segment)
            {
                if (char.IsControl(character) || "<>:\"|".Contains(character) || (!allowPattern && (character == '*' || character == '?')))
                {
                    return ValidationResult.Invalid("路径包含不支持的字符、数据流或通配语法。");
                }
            }

            string baseName = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            bool reserved = baseName == "CON" || baseName == "PRN" || baseName == "AUX" || baseName == "NUL" || baseName == "CONIN$" || baseName == "CONOUT$";
            if (baseName.Length == 4 && (baseName.StartsWith("COM", StringComparison.Ordinal) || baseName.StartsWith("LPT", StringComparison.Ordinal)))
            {
                reserved = "123456789¹²³".Contains(baseName[3]);
            }

            if (reserved)
            {
                return ValidationResult.Invalid("路径不能使用 Windows 保留设备名称。");
            }

            return ValidationResult.Valid();
        }

        /// <summary>
        /// 检查实体及其已存在祖先，拒绝网络盘和重解析点，并通过句柄规范化实际路径。
        /// 允许不存在目标时仅规范化最近存在的祖先并拼接剩余名称，不创建目标或递归扫描子项。
        /// </summary>
        /// <param name="path">已经过文本校验的本机绝对路径。</param>
        /// <param name="isDirectory">期望的类型；null 表示文件或目录均可。</param>
        /// <param name="mustExist">目标必须存在时为 true。</param>
        /// <param name="resolvedPath">成功时的规范化绝对路径。</param>
        /// <returns>实体校验结果，权限、设备及其他技术故障自然向上层传播。</returns>
        private static ValidationResult ResolvePath(string path, bool? isDirectory, bool mustExist, out string resolvedPath)
        {
            resolvedPath = string.Empty;
            string driveRoot = Path.GetPathRoot(path)!;
            if (new DriveInfo(driveRoot).DriveType == DriveType.Network)
            {
                return ValidationResult.Invalid("不支持映射网络盘或网络目录。");
            }

            string current = driveRoot;
            string existingParent = string.Empty;
            string[] segments = path.Substring(driveRoot.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries);
            for (int index = 0; index <= segments.Length; index++)
            {
                if (!TryReadAttributes(current, out FileAttributes attributes))
                {
                    if (mustExist || existingParent.Length == 0)
                    {
                        return ValidationResult.Invalid($"路径不存在：{current}");
                    }

                    string resolvedParent = WindowsPathResolver.ResolveExistingPath(existingParent);
                    string remainder = Path.GetRelativePath(existingParent, path);
                    return NormalizeAbsolutePath(Path.Combine(resolvedParent, remainder), out resolvedPath);
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return ValidationResult.Invalid($"不支持目录链接或重解析点：{current}");
                }

                bool currentIsDirectory = (attributes & FileAttributes.Directory) != 0;
                if (index < segments.Length && !currentIsDirectory)
                {
                    return ValidationResult.Invalid($"路径祖先不是目录：{current}");
                }

                if (index == segments.Length)
                {
                    if (isDirectory.HasValue && currentIsDirectory != isDirectory.Value)
                    {
                        return ValidationResult.Invalid(isDirectory.Value ? "所选路径不是目录。" : "所选路径不是文件。");
                    }

                    string actualPath = WindowsPathResolver.ResolveExistingPath(current);
                    return NormalizeAbsolutePath(actualPath, out resolvedPath);
                }

                existingParent = current;
                current = Path.Combine(current, segments[index]);
            }

            return ValidationResult.Invalid("无法解析所选路径。");
        }

        /// <summary>
        /// 校验并规范化已经通过语法检查的范围路径，只访问所选实体和祖先，不扫描目录内容。
        /// </summary>
        /// <param name="rootDirectory">已经规范化的软件根目录。</param>
        /// <param name="entries">待规范化的相对路径副本列表。</param>
        /// <param name="isDirectory">路径要求的实体类型，null 表示不限制文件或目录。</param>
        /// <param name="mustExist">所选实体是否必须已经存在。</param>
        /// <param name="rejectExecutable">是否拒绝解析后的 exe 文件。</param>
        /// <returns>校验结果；成功前仅修改草稿副本。</returns>
        private static ValidationResult ResolveScopeEntries(string rootDirectory, List<string> entries, bool? isDirectory, bool mustExist, bool rejectExecutable)
        {
            List<string> resolvedEntries = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in entries)
            {
                string fullPath = Path.GetFullPath(Path.Combine(rootDirectory, entry));
                ValidationResult result = ResolvePath(fullPath, isDirectory: isDirectory, mustExist: mustExist, resolvedPath: out string resolvedPath);
                if (!result.IsValid)
                {
                    return result;
                }

                if (!IsWithin(resolvedPath, rootDirectory))
                {
                    return ValidationResult.Invalid("所选路径的实际位置不在软件根目录内。");
                }

                if (rejectExecutable && string.Equals(Path.GetExtension(resolvedPath), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return ValidationResult.Invalid("不能直接包含 exe 文件，程序 exe 沿用原有备份方式。");
                }

                string relativePath = Path.GetRelativePath(rootDirectory, resolvedPath);
                if (seen.Add(relativePath))
                {
                    resolvedEntries.Add(relativePath);
                }
            }

            entries.Clear();
            entries.AddRange(resolvedEntries);
            return ValidationResult.Valid();
        }

        /// <summary>
        /// 读取单个路径属性，只将明确不存在视为预期结果，不吞掉权限或其他文件系统故障。
        /// </summary>
        /// <param name="path">需要查询的路径。</param>
        /// <param name="attributes">存在时的文件系统属性。</param>
        /// <returns>实体存在时返回 true，文件或目录不存在时返回 false。</returns>
        internal static bool TryReadAttributes(string path, out FileAttributes attributes)
        {
            try
            {
                attributes = File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException)
            {
                attributes = default;
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                attributes = default;
                return false;
            }
        }

        /// <summary>
        /// 按大小写不敏感及目录分隔边界判断两条规范化路径是否相同或互为父子路径。
        /// </summary>
        /// <param name="first">第一条规范化绝对路径。</param>
        /// <param name="second">第二条规范化绝对路径。</param>
        /// <returns>任一方包含另一方时返回 true。</returns>
        private static bool PathsOverlap(string first, string second)
        {
            return IsWithin(first, second) || IsWithin(second, first);
        }

        /// <summary>
        /// 按 Windows 大小写规则及完整路径段检查包含关系，不进行文件系统访问。
        /// </summary>
        /// <param name="path">规范化后的目标路径。</param>
        /// <param name="rootDirectory">规范化后的根目录。</param>
        /// <returns>目标等于根目录或位于其子目录内时返回 true。</returns>
        private static bool IsWithin(string path, string rootDirectory)
        {
            if (string.Equals(path, rootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string prefix = Path.EndsInDirectorySeparator(rootDirectory) ? rootDirectory : rootDirectory + Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }
}
