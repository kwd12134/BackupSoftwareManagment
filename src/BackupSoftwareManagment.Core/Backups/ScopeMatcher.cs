using System;
using BackupSoftwareManagment.Core.Models;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>
    /// 按已校验的相对路径规则查找最上层排除项；不访问磁盘，不使用正则表达式。
    /// </summary>
    internal sealed class ScopeMatcher
    {
        private readonly BackupScope _scope;

        /// <summary>
        /// 保存扫描器持有的独立范围副本，调用期间该副本不再改变。
        /// </summary>
        /// <param name="scope">已经过档案校验和分隔符规范化的范围。</param>
        internal ScopeMatcher(BackupScope scope)
        {
            _scope = scope;
        }

        /// <summary>
        /// 从根到当前实体匹配排除项，目录一旦命中，其后代直接归入同一排除条目。
        /// </summary>
        /// <param name="relativePath">规范化相对路径，根目录表示为点号。</param>
        /// <param name="excludedPath">命中的最上层相对路径。</param>
        /// <param name="reason">实际命中的路径或通配规则。</param>
        /// <returns>当前实体或其祖先被排除时返回 true。</returns>
        internal bool TryMatch(string relativePath, out string excludedPath, out string reason)
        {
            excludedPath = string.Empty;
            reason = string.Empty;
            if (_scope.ExcludedPaths.Contains("."))
            {
                excludedPath = ".";
                reason = "命中排除路径：.";
                return true;
            }

            if (relativePath == ".")
            {
                return false;
            }

            string[] segments = relativePath.Split('\\');
            for (int index = 0; index < segments.Length; index++)
            {
                string prefix = string.Join("\\", segments, 0, index + 1);
                foreach (string path in _scope.ExcludedPaths)
                {
                    if (string.Equals(prefix, path, StringComparison.OrdinalIgnoreCase))
                    {
                        excludedPath = prefix;
                        reason = "命中排除路径：" + path;
                        return true;
                    }
                }

                foreach (string pattern in _scope.ExcludedPatterns)
                {
                    if (MatchesPattern(pattern, segments, index + 1))
                    {
                        excludedPath = prefix;
                        reason = "命中排除规则：" + pattern;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 无分隔符规则只匹配当前名称；带分隔符规则从软件根目录锚定，按段匹配且不跨分隔符。
        /// </summary>
        /// <param name="pattern">只包含普通星号和问号语义的规则。</param>
        /// <param name="segments">候选路径段。</param>
        /// <param name="count">当前需要匹配的路径前缀段数。</param>
        /// <returns>规则是否匹配当前实体名称或完整路径前缀。</returns>
        private static bool MatchesPattern(string pattern, string[] segments, int count)
        {
            if (!pattern.Contains('\\'))
            {
                return MatchesSegment(pattern, segments[count - 1]);
            }

            string[] patternSegments = pattern.Split('\\');
            if (patternSegments.Length != count)
            {
                return false;
            }

            for (int index = 0; index < count; index++)
            {
                if (!MatchesSegment(patternSegments[index], segments[index]))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 使用星号回溯匹配单个路径段，问号匹配一个字符，比较遵循 Windows 常用的不区分大小写规则。
        /// </summary>
        /// <param name="pattern">单段通配文本。</param>
        /// <param name="name">不包含路径分隔符的名称。</param>
        /// <returns>整个名称是否匹配。</returns>
        private static bool MatchesSegment(string pattern, string name)
        {
            int patternIndex = 0;
            int nameIndex = 0;
            int starIndex = -1;
            int starNameIndex = 0;
            while (nameIndex < name.Length)
            {
                if (patternIndex < pattern.Length && (pattern[patternIndex] == '?' || char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(name[nameIndex])))
                {
                    patternIndex++;
                    nameIndex++;
                }
                else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
                {
                    starIndex = patternIndex++;
                    starNameIndex = nameIndex;
                }
                else if (starIndex >= 0)
                {
                    patternIndex = starIndex + 1;
                    nameIndex = ++starNameIndex;
                }
                else
                {
                    return false;
                }
            }

            while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                patternIndex++;
            }

            return patternIndex == pattern.Length;
        }
    }
}
