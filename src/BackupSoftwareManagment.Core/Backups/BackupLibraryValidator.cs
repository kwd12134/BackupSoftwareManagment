using System;
using System.Collections.Generic;
using System.IO;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>校验本地备份库与工具数据及受管软件的物理目录边界，不创建或修改目录。</summary>
    public sealed class BackupLibraryValidator
    {
        private readonly ProfileValidator _validator;
        private readonly string _dataDirectory;

        /// <summary>绑定现有路径校验器及工具数据目录，不访问备份库。</summary>
        /// <param name="validator">用于拒绝链接并解析实际本机路径的档案校验器。</param>
        /// <param name="dataDirectory">工具自身的数据目录。</param>
        public BackupLibraryValidator(ProfileValidator validator, string dataDirectory)
        {
            _validator = validator;
            _dataDirectory = Path.GetFullPath(dataDirectory);
        }

        /// <summary>获取供快照内部共用的实体路径及档案格式校验器。</summary>
        internal ProfileValidator PathValidator => _validator;

        /// <summary>检查现有本地备份库，拒绝它与软件根目录或工具数据目录相同及互为父子。</summary>
        /// <param name="libraryDirectory">用户选择的现有库目录。</param>
        /// <param name="profiles">需要隔离的完整软件档案集合，允许其中的软件目录暂时离线。</param>
        /// <param name="normalizedDirectory">成功时为实际规范化库目录；失败时为空。</param>
        /// <returns>目录边界校验结果；访问权限等技术异常交给调用层。</returns>
        public ValidationResult Validate(string libraryDirectory, IReadOnlyList<SoftwareProfile> profiles, out string normalizedDirectory)
        {
            normalizedDirectory = string.Empty;
            ValidationResult result = _validator.ValidateCatalog(profiles);
            if (!result.IsValid)
            {
                return result;
            }

            result = _validator.ResolveLocalDirectory(libraryDirectory, out string library);
            if (!result.IsValid)
            {
                return result;
            }

            result = ResolveAvailableDirectory(_dataDirectory, out string dataDirectory);
            if (!result.IsValid)
            {
                return result;
            }

            if (SnapshotPaths.Overlap(library, dataDirectory))
            {
                return ValidationResult.Invalid("备份库不能与工具数据目录相同或互为父子目录。");
            }

            foreach (SoftwareProfile profile in profiles)
            {
                result = ResolveAvailableDirectory(profile.RootDirectory, out string source);
                if (!result.IsValid)
                {
                    return ValidationResult.Invalid($"无法核对档案“{profile.Name}”的目录：{result.Message}");
                }

                if (SnapshotPaths.Overlap(library, source))
                {
                    return ValidationResult.Invalid($"备份库不能与档案“{profile.Name}”的软件目录相同或互为父子目录。");
                }
            }

            normalizedDirectory = library;
            return ValidationResult.Valid();
        }

        /// <summary>解析现有目录或离线路径的最近现有祖先，使能够解析的短名和盘符别名参与边界比较。</summary>
        /// <param name="path">已经通过档案或启动入口格式校验的绝对目录。</param>
        /// <param name="resolved">解析现有祖先后重新组合的目录路径。</param>
        /// <returns>路径结果；不存在的卷保留绝对路径文本，不访问其子目录。</returns>
        private ValidationResult ResolveAvailableDirectory(string path, out string resolved)
        {
            resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string current = resolved;
            List<string> missing = new List<string>();
            while (true)
            {
                if (ProfileValidator.TryReadAttributes(current, out _))
                {
                    ValidationResult result = _validator.ResolveLocalDirectory(current, out string actual);
                    if (!result.IsValid)
                    {
                        return result;
                    }

                    for (int index = missing.Count - 1; index >= 0; index--)
                    {
                        actual = Path.Combine(actual, missing[index]);
                    }

                    resolved = Path.TrimEndingDirectorySeparator(actual);
                    return ValidationResult.Valid();
                }
                string? parent = Path.GetDirectoryName(current);
                if (parent == null)
                {
                    return ValidationResult.Valid();
                }

                missing.Add(Path.GetFileName(current));
                current = parent;
            }
        }
    }
}
