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

namespace BackupSoftwareManagment.Core.Storage
{
    /// <summary>
    /// 读写工具自身的版本 1 档案文件，校验完整格式并保留上一次有效主文件。
    /// 不访问受管软件文件，不自动修复损坏档案；文件系统技术异常由调用层记录和处理。
    /// </summary>
    public sealed class ProfileCatalogStore
    {
        private const int SupportedFormatVersion = 1;
        private readonly string _profilesDirectory;
        private readonly string _catalogPath;
        private readonly string _previousPath;
        private readonly ProfileValidator _validator;
        private readonly JsonSerializerOptions _jsonOptions;

        /// <summary>
        /// 绑定本工具的档案目录和校验器，不创建目录或读取受管软件文件。
        /// </summary>
        /// <param name="profilesDirectory">工具自己的档案目录，与受管软件根目录无关。</param>
        /// <param name="validator">不要求受管软件目录在线的档案集合校验器。</param>
        public ProfileCatalogStore(string profilesDirectory, ProfileValidator validator)
        {
            _profilesDirectory = Path.GetFullPath(profilesDirectory);
            _catalogPath = Path.Combine(_profilesDirectory, "catalog.json");
            _previousPath = Path.Combine(_profilesDirectory, "catalog.previous.json");
            _validator = validator;
            _jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                RespectNullableAnnotations = true,
                AllowDuplicateProperties = false
            };
        }

        /// <summary>
        /// 读取并校验完整档案及原始字节版本，不修改主文件、上一版本或遗留临时文件。
        /// 仅在主文件和恢复线索都不存在时按首次使用返回空集合；加载失败时调用方应禁止编辑并允许重试。
        /// </summary>
        /// <returns>完整档案、主文件版本或明确的格式与状态失败；技术 I/O 异常向调用层传播。</returns>
        public ProfileLoadResult Load()
        {
            byte[]? content = ReadPrimaryBytes();
            if (content != null)
            {
                return ReadCatalog(content);
            }

            string? artifact = FindRecoveryArtifact();
            if (artifact != null)
            {
                return ProfileLoadResult.Failed($"档案主文件不存在，但发现 {Path.GetFileName(artifact)}。请先保全并核对现有文件，工具不会将其当作首次使用或自动恢复。");
            }

            return ProfileLoadResult.Succeeded(new List<SoftwareProfile>(), string.Empty);
        }

        /// <summary>
        /// 校验档案及载入版本，将完整 JSON 写入同目录临时文件并刷盘，再替换主文件并保留上一版本。
        /// 保存前再次核对主文件，版本冲突不修改主文件或上一版本；技术异常向调用层传播，未提交的临时文件保留供检查。
        /// 调用方须持有工具数据目录的实例锁，并在本方法执行期间保持输入集合不变。
        /// </summary>
        /// <param name="profiles">需要完整保存的软件档案集合。</param>
        /// <param name="expectedRevision">最近成功加载或保存取得的 SHA-256；真正首次保存时传入空字符串。</param>
        /// <returns>保存成功及新版本，或输入校验、原文件损坏、版本冲突等明确失败。</returns>
        public ProfileSaveResult Save(IReadOnlyList<SoftwareProfile> profiles, string expectedRevision)
        {
            ValidationResult validation = _validator.ValidateCatalog(profiles);
            if (!validation.IsValid)
            {
                return ProfileSaveResult.Failed(validation.Message);
            }

            byte[]? currentContent = ReadPrimaryBytes();
            string currentRevision = currentContent == null ? string.Empty : GetRevision(currentContent);
            if (!string.Equals(currentRevision, expectedRevision, StringComparison.Ordinal))
            {
                return ProfileSaveResult.Failed("档案文件已被其他操作修改或删除，本次保存未覆盖现有文件。请保留编辑内容，重新加载后再处理。");
            }

            if (currentContent == null)
            {
                string? artifact = FindRecoveryArtifact();
                if (artifact != null)
                {
                    return ProfileSaveResult.Failed($"档案主文件不存在，但发现 {Path.GetFileName(artifact)}。请先核对恢复线索，本次不会建立新的空档案覆盖现有状态。");
                }
            }
            else
            {
                ProfileLoadResult current = ReadCatalog(currentContent);
                if (!current.Success)
                {
                    return ProfileSaveResult.Failed($"当前档案文件无效，本次保存未修改原文件。{current.Message}");
                }
            }

            ProfileCatalog catalog = new ProfileCatalog { FormatVersion = SupportedFormatVersion, Profiles = new List<SoftwareProfile>(profiles) };
            byte[] content = JsonSerializer.SerializeToUtf8Bytes(catalog, _jsonOptions);
            Directory.CreateDirectory(_profilesDirectory);
            string temporaryPath = Path.Combine(_profilesDirectory, $"catalog.{Guid.NewGuid():N}.tmp");

            using (FileStream stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(true);
            }

            byte[]? latestContent = ReadPrimaryBytes();
            string latestRevision = latestContent == null ? string.Empty : GetRevision(latestContent);
            if (!string.Equals(latestRevision, expectedRevision, StringComparison.Ordinal))
            {
                File.Delete(temporaryPath);
                return ProfileSaveResult.Failed("准备保存期间档案文件发生变化，本次保存未覆盖主文件或上一版本。请保留编辑内容并重新加载。");
            }

            if (latestContent == null)
            {
                File.Move(temporaryPath, _catalogPath);
            }
            else
            {
                File.Replace(temporaryPath, _catalogPath, _previousPath);
            }

            return ProfileSaveResult.Succeeded(GetRevision(content));
        }

        /// <summary>
        /// 将主文件原始字节反序列化并校验版本和完整集合，格式错误仅返回失败，不使用默认空档案代替。
        /// </summary>
        /// <param name="content">本次从主文件读取的完整字节。</param>
        /// <returns>通过校验的档案及原始字节版本，或不包含可编辑档案的失败结果。</returns>
        private ProfileLoadResult ReadCatalog(byte[] content)
        {
            ProfileCatalog? catalog;
            try
            {
                catalog = JsonSerializer.Deserialize<ProfileCatalog>(content, _jsonOptions);
            }
            catch (JsonException exception)
            {
                return ProfileLoadResult.Failed($"档案 JSON 格式或字段不符合版本 1 要求：{exception.Message}");
            }

            if (catalog == null)
            {
                return ProfileLoadResult.Failed("档案文件不能为 null，原文件已保留。");
            }

            if (catalog.FormatVersion != SupportedFormatVersion)
            {
                return ProfileLoadResult.Failed($"不支持档案格式版本 {catalog.FormatVersion}，当前仅支持版本 {SupportedFormatVersion}，不会自动降级或改写。");
            }

            ValidationResult validation = _validator.ValidateCatalog(catalog.Profiles);
            if (!validation.IsValid)
            {
                return ProfileLoadResult.Failed($"档案内容无效：{validation.Message}");
            }

            return ProfileLoadResult.Succeeded(catalog.Profiles, GetRevision(content));
        }

        /// <summary>
        /// 读取主文件的完整字节，仅将文件或目录不存在表达为缺失；占用和权限等技术异常继续交给调用层。
        /// </summary>
        /// <returns>主文件原始字节；主文件不存在时返回 null。</returns>
        private byte[]? ReadPrimaryBytes()
        {
            try
            {
                return File.ReadAllBytes(_catalogPath);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
        }

        /// <summary>
        /// 查找缺少主文件时仍需保留的上一版本或未提交临时文件，不删除或自动恢复任何线索。
        /// </summary>
        /// <returns>找到的恢复线索路径；目录不存在或没有恢复线索时返回 null。</returns>
        private string? FindRecoveryArtifact()
        {
            try
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(_profilesDirectory))
                {
                    string name = Path.GetFileName(path);
                    if (string.Equals(name, "catalog.previous.json", StringComparison.OrdinalIgnoreCase) || name.StartsWith("catalog.", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        return path;
                    }
                }
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }

            return null;
        }

        /// <summary>
        /// 根据主文件的完整字节计算版本标识，不对 JSON 进行规范化或忽略空白变化。
        /// </summary>
        /// <param name="content">需要比较的完整文件内容。</param>
        /// <returns>大写十六进制 SHA-256，用于阻止覆盖载入后已经变化的文件。</returns>
        private static string GetRevision(byte[] content)
        {
            return Convert.ToHexString(SHA256.HashData(content));
        }
    }
}
