using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace BackupSoftwareManagment.Core.Storage
{
    /// <summary>保存工具选定的备份库路径；不创建备份库，不修改软件档案。</summary>
    public sealed class BackupSettingsStore
    {
        private readonly string _path;
        private readonly JsonSerializerOptions _options;

        /// <summary>确定工具设置文件位置，不执行磁盘写入。</summary>
        /// <param name="dataDirectory">工具自身数据目录。</param>
        public BackupSettingsStore(string dataDirectory)
        {
            _path = Path.Combine(dataDirectory, "settings.json");
            _options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All), UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, AllowDuplicateProperties = false };
        }

        /// <summary>读取设置及原始版本；首次使用允许尚未选择库，损坏或遗留文件不得被静默覆盖。</summary>
        /// <returns>读取结果；技术访问异常由界面操作边界处理。</returns>
        public BackupSettingsResult Load()
        {
            byte[]? bytes = ReadBytes();
            if (bytes == null)
            {
                if (HasRecoveryFiles())
                {
                    return new BackupSettingsResult { Message = "设置主文件缺失但有上一版本或临时文件，请先人工保全并核对。" };
                }
                return new BackupSettingsResult { Success = true };
            }
            return Parse(bytes);
        }

        /// <summary>校验现有设置及加载版本，刷盘后替换主文件并保留上一版本；不替调用方校验库与软件范围。</summary>
        /// <param name="libraryDirectory">已经过库位置校验的规范化本地目录。</param>
        /// <param name="expectedRevision">最近读取或保存的版本，首次使用为空。</param>
        /// <returns>成功后的目录和新版本；失败不覆盖原文件，技术故障继续抛出。</returns>
        public BackupSettingsResult Save(string libraryDirectory, string expectedRevision)
        {
            BackupSettingsResult current = Load();
            if (!current.Success)
            {
                return current;
            }
            if (current.Revision != expectedRevision)
            {
                return new BackupSettingsResult { Message = "工具设置已被其他操作修改，请重新加载备份库设置。" };
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new BackupSettings { LibraryDirectory = libraryDirectory }, _options);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            byte[]? latest = ReadBytes();
            string revision = latest == null ? string.Empty : Convert.ToHexString(SHA256.HashData(latest));
            if (revision != expectedRevision)
            {
                File.Delete(temporary);
                return new BackupSettingsResult { Message = "保存期间工具设置发生变化，未覆盖原文件，请重新加载。" };
            }
            if (latest == null)
            {
                File.Move(temporary, _path);
            }
            else
            {
                File.Replace(temporary, _path, _path + ".previous");
            }
            return new BackupSettingsResult { Success = true, LibraryDirectory = libraryDirectory, Revision = Convert.ToHexString(SHA256.HashData(bytes)) };
        }

        /// <summary>解析设置结构和版本；不检查库是否在线，避免启动依赖外部目录。</summary>
        /// <param name="bytes">设置原始字节。</param>
        /// <returns>格式结果及原始字节版本。</returns>
        private BackupSettingsResult Parse(byte[] bytes)
        {
            try
            {
                BackupSettings? settings = JsonSerializer.Deserialize<BackupSettings>(bytes, _options);
                if (settings == null || settings.FormatVersion != 1 || string.IsNullOrWhiteSpace(settings.LibraryDirectory) || !Path.IsPathFullyQualified(settings.LibraryDirectory))
                {
                    return new BackupSettingsResult { Message = "备份库设置格式或版本无效，请保全 settings.json 后人工处理。" };
                }
                return new BackupSettingsResult { Success = true, LibraryDirectory = settings.LibraryDirectory, Revision = Convert.ToHexString(SHA256.HashData(bytes)) };
            }
            catch (JsonException exception)
            {
                return new BackupSettingsResult { Message = "备份库设置无法读取，原文件保留：" + exception.Message };
            }
        }

        /// <summary>只将明确缺少主文件表达为空；访问权限、占用等故障自然向上传播。</summary>
        /// <returns>设置字节；文件或其目录不存在时为空。</returns>
        private byte[]? ReadBytes()
        {
            try
            {
                return File.ReadAllBytes(_path);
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

        /// <summary>识别主文件缺失时的恢复线索，不恢复或删除这些文件。</summary>
        /// <returns>存在上一版本或未提交临时文件时为 true。</returns>
        private bool HasRecoveryFiles()
        {
            try
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(_path)!, "settings.json*"))
                {
                    string name = Path.GetFileName(path);
                    if (string.Equals(name, "settings.json.previous", StringComparison.OrdinalIgnoreCase) || name.StartsWith("settings.json.", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            return false;
        }
    }

    /// <summary>工具设置的版本 1 持久化结构。</summary>
    public sealed class BackupSettings
    {
        /// <summary>获取或设置格式版本。</summary>
        [JsonRequired]
        public int FormatVersion { get; set; } = 1;
        /// <summary>获取或设置选定的备份库目录。</summary>
        [JsonRequired]
        public string LibraryDirectory { get; set; } = string.Empty;
    }

    /// <summary>设置读取和保存结果；失败不提供可继续写入的版本。</summary>
    public sealed class BackupSettingsResult
    {
        /// <summary>获取或设置是否成功。</summary>
        public bool Success { get; set; }
        /// <summary>获取或设置错误说明。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>获取或设置选定库；首次使用为空。</summary>
        public string LibraryDirectory { get; set; } = string.Empty;
        /// <summary>获取或设置原始文件 SHA-256 版本。</summary>
        public string Revision { get; set; } = string.Empty;
    }
}
