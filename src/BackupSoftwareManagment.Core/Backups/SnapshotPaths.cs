using System;
using System.Collections.Generic;
using System.IO;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>检查快照库内的相对路径和实体边界；读取方法不创建目录。</summary>
    internal sealed class SnapshotPaths
    {
        private readonly ProfileValidator _validator;

        /// <summary>复用现有 Windows 路径校验，不建立另一套链接解析机制。</summary>
        /// <param name="validator">档案实体路径校验器。</param>
        internal SnapshotPaths(ProfileValidator validator)
        {
            _validator = validator;
        }

        /// <summary>验证相对路径的 Windows 文件名语义，拒绝绝对路径、上级段、流名称及特殊设备名称。</summary>
        /// <param name="path">清单或内部组合使用的相对路径。</param>
        /// <param name="allowRoot">是否允许点号表示当前根目录。</param>
        /// <param name="normalized">成功时为反斜杠分段路径。</param>
        /// <returns>路径是否能在指定根目录内安全表达。</returns>
        internal static bool TryNormalizeRelative(string path, bool allowRoot, out string normalized)
        {
            normalized = string.Empty;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            if (allowRoot && path == ".")
            {
                normalized = ".";
                return true;
            }

            if (Path.IsPathRooted(path))
            {
                return false;
            }

            string[] segments = path.Replace('/', '\\').Split('\\');
            foreach (string segment in segments)
            {
                if (segment.Length == 0 || segment == "." || segment == ".." || segment.EndsWith(' ') || segment.EndsWith('.') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    return false;
                }

                string stem = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
                if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" || stem == "CONIN$" || stem == "CONOUT$")
                {
                    return false;
                }

                if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && (stem[3] >= '1' && stem[3] <= '9' || stem[3] == '¹' || stem[3] == '²' || stem[3] == '³'))
                {
                    return false;
                }
            }

            normalized = string.Join("\\", segments);
            return true;
        }

        /// <summary>只读解析指定根目录内的现有实体，拒绝其任一祖先的链接及实际位置越界。</summary>
        /// <param name="root">已规范化的根目录。</param>
        /// <param name="relative">待读取的相对路径。</param>
        /// <param name="directory">目标是否为目录。</param>
        /// <param name="resolved">成功时为实际路径。</param>
        /// <returns>实体路径结果，不创建缺失目标。</returns>
        internal ValidationResult Resolve(string root, string relative, bool directory, out string resolved)
        {
            resolved = string.Empty;
            if (!TryNormalizeRelative(relative, directory, out string normalized))
            {
                return ValidationResult.Invalid($"快照路径无效：{relative}");
            }

            string candidate = normalized == "." ? root : Path.Combine(root, normalized);
            ValidationResult result = directory ? _validator.ResolveLocalDirectory(candidate, out resolved) : _validator.ResolveLocalFile(candidate, out resolved);
            if (!result.IsValid)
            {
                return result;
            }

            if (!Within(resolved, root))
            {
                resolved = string.Empty;
                return ValidationResult.Invalid($"快照路径实际位置越界：{relative}");
            }

            return ValidationResult.Valid();
        }

        /// <summary>在库内逐段创建本次需要的目录，每一段均重新检查现有实体，不穿过链接。</summary>
        /// <param name="root">已确认的库内根目录。</param>
        /// <param name="relative">需要建立的相对目录。</param>
        /// <param name="resolved">成功时为创建后的实际目录。</param>
        /// <returns>安全边界失败结果；创建权限等技术异常向上传播。</returns>
        internal ValidationResult CreateDirectory(string root, string relative, out string resolved)
        {
            resolved = string.Empty;
            if (!TryNormalizeRelative(relative, true, out string normalized))
            {
                return ValidationResult.Invalid($"需要创建的快照目录无效：{relative}");
            }

            ValidationResult rootResult = Resolve(root, ".", true, out string current);
            if (!rootResult.IsValid)
            {
                return rootResult;
            }

            if (normalized != ".")
            {
                foreach (string segment in normalized.Split('\\'))
                {
                    string next = Path.Combine(current, segment);
                    if (!Exists(next))
                    {
                        Directory.CreateDirectory(next);
                    }

                    ValidationResult result = Resolve(root, Path.GetRelativePath(root, next), true, out current);
                    if (!result.IsValid)
                    {
                        return result;
                    }
                }
            }

            resolved = current;
            return ValidationResult.Valid();
        }

        /// <summary>复用档案校验器的存在性判定，只将明确缺失表达为 false，不隐藏权限或其他 I/O 错误。</summary>
        /// <param name="path">需要检测的完整路径。</param>
        /// <returns>存在实体时返回 true。</returns>
        internal static bool Exists(string path)
        {
            return ProfileValidator.TryReadAttributes(path, out _);
        }

        /// <summary>比较已经规范化的绝对路径是否相同或存在父子关系，不访问磁盘。</summary>
        /// <param name="first">第一个完整路径。</param>
        /// <param name="second">第二个完整路径。</param>
        /// <returns>两者的目录范围重叠时返回 true。</returns>
        internal static bool Overlap(string first, string second)
        {
            return Within(first, second) || Within(second, first);
        }

        /// <summary>判断已经规范化的路径是否等于根目录或位于其内部，比较包含分隔符边界。</summary>
        /// <param name="path">待比较的完整路径。</param>
        /// <param name="root">边界根目录。</param>
        /// <returns>路径位于边界内时返回 true。</returns>
        internal static bool Within(string path, string root)
        {
            string normalizedRoot = Path.TrimEndingDirectorySeparator(root);
            string prefix = Path.EndsInDirectorySeparator(normalizedRoot) ? normalizedRoot : normalizedRoot + Path.DirectorySeparatorChar;
            return string.Equals(Path.TrimEndingDirectorySeparator(path), normalizedRoot, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>加入相对路径的所有父目录，用于还原 payload 中实际需要存在的目录集合。</summary>
        /// <param name="path">已规范化的文件或目录相对路径。</param>
        /// <param name="directories">不区分大小写的目录集合。</param>
        internal static void AddParents(string path, HashSet<string> directories)
        {
            directories.Add(".");
            string? parent = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(parent))
            {
                directories.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
        }
    }
}
