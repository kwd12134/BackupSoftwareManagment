using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BackupSoftwareManagment.Core.Services
{
    /// <summary>
    /// 通过现有文件或目录的 Windows 句柄取得规范化 DOS 路径，收敛短文件名和 SUBST 路径别名。
    /// 调用前由档案校验器检查路径格式及重解析点；本类不创建、修改或持续锁定目标。
    /// </summary>
    internal static class WindowsPathResolver
    {
        private const uint QueryMetadataAccess = 0;
        private const uint ShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
        private const uint OpenExisting = 3;
        private const uint DirectoryHandleFlag = 0x02000000;
        private const uint NormalizedDosPath = 0;

        /// <summary>
        /// 只读打开现有实体取得实际路径，关闭句柄后返回；技术访问失败保留 Win32 错误交给调用方。
        /// </summary>
        /// <param name="path">已确认格式正确、存在且不含重解析点祖先的本机绝对路径。</param>
        /// <returns>去除设备前缀后的实际路径；网络目标以 UNC 形式返回，由调用方拒绝。</returns>
        internal static string ResolveExistingPath(string path)
        {
            using SafeFileHandle handle = CreateFileW(@"\\?\" + path, QueryMetadataAccess, ShareReadWriteDelete, IntPtr.Zero, OpenExisting, DirectoryHandleFlag, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法读取路径的实际位置：{path}");
            }

            StringBuilder buffer = new StringBuilder(512);
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, NormalizedDosPath);
            if (length == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法解析路径的实际位置：{path}");
            }

            while (length >= buffer.Capacity)
            {
                buffer.Capacity = checked((int)length + 1);
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, NormalizedDosPath);
                if (length == 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法解析路径的实际位置：{path}");
                }
            }

            string resolvedPath = buffer.ToString();
            if (resolvedPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + resolvedPath.Substring(8);
            }

            if (resolvedPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return resolvedPath.Substring(4);
            }

            return resolvedPath;
        }

        /// <summary>
        /// 打开用于查询路径的 Windows 文件或目录句柄，不创建目标。
        /// </summary>
        /// <param name="fileName">目标完整路径。</param>
        /// <param name="desiredAccess">访问权限；本类使用零访问权限查询元数据。</param>
        /// <param name="shareMode">允许其他进程读取、写入和删除。</param>
        /// <param name="securityAttributes">安全属性，本类不指定。</param>
        /// <param name="creationDisposition">打开方式，本类仅打开现有实体。</param>
        /// <param name="flagsAndAttributes">支持目录句柄的标志。</param>
        /// <param name="templateFile">模板句柄，本类不使用。</param>
        /// <returns>由 SafeFileHandle 负责关闭的句柄；失败时为无效句柄。</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        /// <summary>
        /// 查询已打开实体的规范化路径，不修改目标。
        /// </summary>
        /// <param name="file">已打开的文件或目录句柄。</param>
        /// <param name="filePath">接收路径的缓冲区。</param>
        /// <param name="filePathLength">缓冲区字符容量。</param>
        /// <param name="flags">路径格式，本类使用规范化 DOS 路径。</param>
        /// <returns>成功时为路径长度或所需容量；失败时为零。</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder filePath, uint filePathLength, uint flags);
    }
}
