using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackupSoftwareManagment.Core.Backups;

namespace BackupSoftwareManagment.Core.Restores
{
    /// <summary>检查恢复操作是否遗留未完成事务；不自动删除或修改任何记录。</summary>
    public sealed class RestoreGate
    {
        private readonly string _dataDirectory;

        /// <summary>绑定本工具的数据目录；构造时不访问磁盘。</summary>
        /// <param name="dataDirectory">工具数据目录的绝对路径。</param>
        public RestoreGate(string dataDirectory)
        {
            _dataDirectory = Path.GetFullPath(dataDirectory);
        }

        /// <summary>获取待处理指针所在目录，供恢复服务在持有会话锁时写入。</summary>
        internal string DataDirectory => _dataDirectory;

        /// <summary>检查本工具待处理指针和指定库的事务目录；调用方须先取得对应库独占锁。</summary>
        /// <param name="libraryDirectory">已经校验的备份库根目录。</param>
        /// <returns>有未完成、损坏或不可读取的记录时阻止新的文件修改。</returns>
        public RestoreGateResult Check(string libraryDirectory)
        {
            try
            {
                string pointer = Path.Combine(_dataDirectory, "restore-pending.json");
                if (SnapshotPaths.Exists(pointer))
                {
                    return new RestoreGateResult { IsBlocked = true, Message = "存在未完成的恢复操作，请先检查并还原。" };
                }

                string operations = Path.Combine(libraryDirectory, "restore-operations");
                if (!SnapshotPaths.Exists(operations))
                {
                    return new RestoreGateResult();
                }

                if ((File.GetAttributes(operations) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                {
                    return new RestoreGateResult { IsBlocked = true, Message = "恢复事务目录不是普通目录，请保全后人工检查。" };
                }

                foreach (string path in Directory.EnumerateFileSystemEntries(operations))
                {
                    if (!Guid.TryParseExact(Path.GetFileName(path), "N", out Guid id) || id == Guid.Empty || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                    {
                        return new RestoreGateResult { IsBlocked = true, Message = "恢复事务目录存在无法识别的记录，请保全后人工检查。" };
                    }

                    RestoreJournal? journal = RestoreJournalStorage.Read(path);
                    if (journal == null || journal.OperationId != id || (journal.Status != RestoreJournalStatus.Completed && journal.Status != RestoreJournalStatus.RolledBack && journal.Status != RestoreJournalStatus.Undone))
                    {
                        return new RestoreGateResult { IsBlocked = true, Message = "备份库存在未完成或损坏的恢复事务，请先处理：" + path };
                    }
                }
                return new RestoreGateResult();
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is JsonException)
            {
                return new RestoreGateResult { IsBlocked = true, Message = "无法检查恢复事务，已阻止文件修改：" + exception.Message };
            }
        }
    }

    /// <summary>文件修改入口的恢复事务阻断结果。</summary>
    public sealed class RestoreGateResult
    {
        /// <summary>获取或设置是否必须阻止新任务。</summary>
        public bool IsBlocked { get; set; }
        /// <summary>获取或设置阻断原因。</summary>
        public string Message { get; set; } = string.Empty;
    }
}
