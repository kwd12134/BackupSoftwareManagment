using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;

namespace BackupSoftwareManagment.Core.Backups
{
    /// <summary>只读解析快照格式、身份和相对路径，不把清单可读解释为 payload 已通过校验。</summary>
    internal sealed class SnapshotManifestReader
    {
        private readonly ProfileValidator _validator;
        private readonly SnapshotPaths _paths;

        /// <summary>绑定现有格式和路径校验能力，并建立版本 1 严格 JSON 选项。</summary>
        /// <param name="validator">档案结构校验器，不要求来源软件在线。</param>
        /// <param name="paths">快照路径边界检查。</param>
        internal SnapshotManifestReader(ProfileValidator validator, SnapshotPaths paths)
        {
            _validator = validator;
            _paths = paths;
            JsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                RespectNullableAnnotations = true,
                AllowDuplicateProperties = false
            };
        }

        /// <summary>获取创建和读取本工具版本 1 清单共同使用的严格序列化选项。</summary>
        internal JsonSerializerOptions JsonOptions { get; }

        /// <summary>读取并校验两个清单文件，检查目录身份、数据格式和所有文件路径，不写入或修复文件。</summary>
        /// <param name="snapshotDirectory">已经校验的正式快照目录。</param>
        /// <param name="profileId">目录所属的档案 ID。</param>
        /// <param name="snapshotId">目录表示的快照 ID。</param>
        /// <param name="includeRevision">为历史展示和维护操作计算这次读取的清单及元信息字节版本。</param>
        /// <param name="manifest">成功时返回完整冻结清单，失败时为 null。</param>
        /// <param name="metadata">成功时返回备注等独立元信息，失败时为 null。</param>
        /// <param name="revision">包含版本且读取成功时为清单和元信息的 SHA-256 连接值。</param>
        /// <param name="message">失败原因。</param>
        /// <returns>格式及身份有效时返回 true；技术读取异常交调用层处理。</returns>
        internal bool TryRead(string snapshotDirectory, Guid profileId, Guid snapshotId, bool includeRevision, out SnapshotManifest? manifest, out SnapshotMetadata? metadata, out string revision, out string message)
        {
            manifest = null;
            metadata = null;
            revision = string.Empty;
            ValidationResult pathResult = _paths.Resolve(snapshotDirectory, "manifest.json", false, out string manifestPath);
            if (!pathResult.IsValid)
            {
                message = pathResult.Message;
                return false;
            }

            pathResult = _paths.Resolve(snapshotDirectory, "metadata.json", false, out string metadataPath);
            if (!pathResult.IsValid)
            {
                message = pathResult.Message;
                return false;
            }

            byte[] manifestBytes;
            byte[] metadataBytes;
            try
            {
                manifestBytes = File.ReadAllBytes(manifestPath);
                manifest = JsonSerializer.Deserialize<SnapshotManifest>(manifestBytes, JsonOptions);
                metadataBytes = File.ReadAllBytes(metadataPath);
                metadata = JsonSerializer.Deserialize<SnapshotMetadata>(metadataBytes, JsonOptions);
            }
            catch (JsonException exception)
            {
                message = "快照 JSON 格式无效：" + exception.Message;
                manifest = null;
                metadata = null;
                return false;
            }

            if (!Validate(manifest, metadata, profileId, snapshotId, out message))
            {
                manifest = null;
                metadata = null;
                return false;
            }

            if (includeRevision)
            {
                revision = Convert.ToHexString(SHA256.HashData(manifestBytes)) + Convert.ToHexString(SHA256.HashData(metadataBytes));
            }

            return true;
        }

        /// <summary>检查清单业务结构，包括时间、身份、文件哈希、数量溢出和文件目录冲突，不访问来源目录。</summary>
        /// <param name="manifest">反序列化后的清单。</param>
        /// <param name="metadata">反序列化后的元信息。</param>
        /// <param name="profileId">预期档案 ID。</param>
        /// <param name="snapshotId">预期快照 ID。</param>
        /// <param name="message">失败原因。</param>
        /// <returns>清单结构和冻结范围有效时返回 true。</returns>
        private bool Validate(SnapshotManifest? manifest, SnapshotMetadata? metadata, Guid profileId, Guid snapshotId, out string message)
        {
            message = string.Empty;
            if (manifest == null || metadata == null || manifest.FormatVersion != 1 || metadata.FormatVersion != 1)
            {
                message = "快照清单或元信息为空，或格式版本不受支持。";
                return false;
            }

            if (profileId == Guid.Empty || snapshotId == Guid.Empty || manifest.ProfileId != profileId || manifest.SnapshotId != snapshotId)
            {
                message = "快照清单身份与所在目录不一致。";
                return false;
            }

            if (manifest.CreatedUtc == default || manifest.CreatedUtc.Kind != DateTimeKind.Utc || string.IsNullOrWhiteSpace(manifest.ToolVersion) || metadata.Notes == null)
            {
                message = "快照创建时间、工具版本或备注字段无效。";
                return false;
            }

            SoftwareProfile profile = new SoftwareProfile { Id = manifest.ProfileId, Name = manifest.ProfileName, RootDirectory = manifest.SourceRoot, ExecutablePath = manifest.ExecutablePath, Scope = manifest.Scope };
            ValidationResult profileResult = _validator.ValidateStoredProfile(profile, out SoftwareProfile normalized);
            if (!profileResult.IsValid)
            {
                message = "快照来源或冻结范围无效：" + profileResult.Message;
                return false;
            }

            if (manifest.ExecutablePath == null ? manifest.ExecutableVersion != null || manifest.ExecutableSha256 != null : manifest.ExecutableVersion == null || !IsHash(manifest.ExecutableSha256))
            {
                message = "关联程序路径、版本及哈希字段不成套。";
                return false;
            }

            if (manifest.Files == null || manifest.Directories == null || manifest.Files.Count == 0 && manifest.Directories.Count == 0)
            {
                message = "快照没有有效的文件或目录集合。";
                return false;
            }

            ScopeMatcher matcher = new ScopeMatcher(normalized.Scope);
            HashSet<string> files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (SnapshotFile file in manifest.Files)
            {
                if (file == null || !SnapshotPaths.TryNormalizeRelative(file.RelativePath, false, out string relative) || !files.Add(relative) || file.Length < 0 || !IsHash(file.Sha256) || file.LastWriteTimeUtc == default || file.LastWriteTimeUtc.Kind != DateTimeKind.Utc)
                {
                    message = "快照文件路径、大小、哈希或 UTC 时间无效，或存在重复文件。";
                    return false;
                }

                if (string.Equals(Path.GetExtension(relative), ".exe", StringComparison.OrdinalIgnoreCase) || !IsCovered(relative, false, normalized.Scope) || matcher.TryMatch(relative, out _, out _))
                {
                    message = $"快照文件不属于冻结范围或属于禁止备份的 exe：{relative}";
                    return false;
                }

                try
                {
                    totalBytes = checked(totalBytes + file.Length);
                }
                catch (OverflowException)
                {
                    message = "快照文件总大小超过可表示范围。";
                    return false;
                }
            }

            foreach (string directory in manifest.Directories)
            {
                if (!SnapshotPaths.TryNormalizeRelative(directory, true, out string relative) || !directories.Add(relative) || !IsCovered(relative, true, normalized.Scope) || matcher.TryMatch(relative, out _, out _))
                {
                    message = "快照目录路径无效、重复或不属于冻结范围。";
                    return false;
                }
            }

            foreach (string includedFile in normalized.Scope.IncludedFiles)
            {
                if (!matcher.TryMatch(includedFile, out _, out _) && !files.Contains(includedFile))
                {
                    message = $"快照清单缺少显式包含的文件：{includedFile}";
                    return false;
                }
            }

            foreach (string includedDirectory in normalized.Scope.IncludedDirectories)
            {
                if (!matcher.TryMatch(includedDirectory, out _, out _) && !directories.Contains(includedDirectory))
                {
                    message = $"快照清单缺少显式包含的目录：{includedDirectory}";
                    return false;
                }
            }

            HashSet<string> requiredDirectories = GetRequiredDirectories(manifest);
            foreach (string file in files)
            {
                if (requiredDirectories.Contains(file))
                {
                    message = $"快照文件与目录路径发生冲突：{file}";
                    return false;
                }
            }

            return true;
        }

        /// <summary>检查 SHA-256 文本格式，不把文本合法等同于文件内容已校验。</summary>
        /// <param name="value">待检查的十六进制哈希。</param>
        /// <returns>恰好为 64 个十六进制字符时返回 true。</returns>
        internal static bool IsHash(string? value)
        {
            if (value == null || value.Length != 64)
            {
                return false;
            }

            foreach (char character in value)
            {
                if (!Uri.IsHexDigit(character))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>计算 payload 必须具有的目录集合，包括声明的空目录及文件的父目录。</summary>
        /// <param name="manifest">已经通过路径格式检查的快照清单。</param>
        /// <returns>以点号表示 payload 根目录的规范化集合。</returns>
        internal static HashSet<string> GetRequiredDirectories(SnapshotManifest manifest)
        {
            HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "." };
            foreach (string directory in manifest.Directories)
            {
                string normalized = directory.Replace('/', '\\');
                directories.Add(normalized);
                SnapshotPaths.AddParents(normalized, directories);
            }

            foreach (SnapshotFile file in manifest.Files)
            {
                SnapshotPaths.AddParents(file.RelativePath.Replace('/', '\\'), directories);
            }

            return directories;
        }

        /// <summary>检查实际内容是否被冻结的文件或目录包含；目录也允许为包含项必需的父目录。</summary>
        /// <param name="path">已经规范化的相对路径。</param>
        /// <param name="directory">当前项是否为目录。</param>
        /// <param name="scope">冻结的手动范围。</param>
        /// <returns>该实体或其目录结构属于包含范围时返回 true。</returns>
        private static bool IsCovered(string path, bool directory, BackupScope scope)
        {
            foreach (string included in scope.IncludedDirectories)
            {
                string normalized = included.Replace('/', '\\');
                if (normalized == "." || string.Equals(path, normalized, StringComparison.OrdinalIgnoreCase) || path.StartsWith(normalized + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (directory && (path == "." || normalized.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            foreach (string included in scope.IncludedFiles)
            {
                string normalized = included.Replace('/', '\\');
                if (!directory && string.Equals(path, normalized, StringComparison.OrdinalIgnoreCase) || directory && (path == "." || normalized.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
