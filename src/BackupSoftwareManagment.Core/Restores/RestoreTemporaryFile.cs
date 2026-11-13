using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BackupSoftwareManagment.Core.Restores
{
    /// <summary>以 Windows 文件标识核对事务临时文件，防止清理时删除被替换的其他文件。</summary>
    internal static class RestoreTemporaryFile
    {
        /// <summary>独占创建带删除权限的临时文件，使后续重命名直接作用于同一实体。</summary>
        /// <param name="path">必须不存在的临时路径。</param>
        /// <returns>调用方拥有并释放的读写流。</returns>
        internal static FileStream Create(string path)
        {
            SafeFileHandle handle = CreateFileW(path, 0xC0010000, 0, IntPtr.Zero, 1, 0x80, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            return new FileStream(handle, FileAccess.ReadWrite);
        }

        /// <summary>通过创建时独占持有的文件句柄原子替换同卷目标，不重新解析临时文件名。</summary>
        /// <param name="handle">本事务创建的、具有删除权限的文件句柄。</param>
        /// <param name="target">经过目标边界和当前状态检查的绝对路径。</param>
        internal static void Rename(SafeFileHandle handle, string target)
        {
            byte[] name = Encoding.Unicode.GetBytes(target);
            int nameOffset = IntPtr.Size == 8 ? 20 : 12;
            int size = nameOffset + name.Length + 2;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(new byte[size], 0, buffer, size);
                Marshal.WriteByte(buffer, 0, 1);
                Marshal.WriteInt32(buffer, nameOffset - 4, name.Length);
                Marshal.Copy(name, 0, IntPtr.Add(buffer, nameOffset), name.Length);
                if (!SetFileInformationByHandleBuffer(handle, 3, buffer, (uint)size))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>获取已打开临时文件的卷序列号和文件索引。</summary>
        /// <param name="handle">当前事务独占持有的文件句柄。</param>
        /// <param name="volume">卷序列号。</param>
        /// <param name="index">卷内文件索引。</param>
        internal static void GetIdentity(SafeFileHandle handle, out uint volume, out ulong index)
        {
            if (!GetFileInformationByHandle(handle, out FileInformation information))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            volume = information.VolumeSerial;
            index = ((ulong)information.IndexHigh << 32) | information.IndexLow;
        }

        /// <summary>独占打开路径，验证文件标识后通过句柄标记删除，不能删除被替换的文件。</summary>
        /// <param name="path">已验证无重解析点的文件路径。</param>
        /// <param name="volume">创建时记录的卷序列号。</param>
        /// <param name="index">创建时记录的文件索引。</param>
        internal static void DeleteOwned(string path, uint volume, ulong index)
        {
            using SafeFileHandle handle = CreateFileW(path, 0x00010080, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            GetIdentity(handle, out uint actualVolume, out ulong actualIndex);
            if (volume != actualVolume || index != actualIndex)
            {
                throw new InvalidOperationException("恢复临时文件已被替换，不能自动删除：" + path);
            }
            FileDisposition disposition = new FileDisposition { DeleteFile = true };
            if (!SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<FileDisposition>()))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime { public uint Low; public uint High; }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            public uint Attributes;
            public FileTime CreationTime;
            public FileTime LastAccessTime;
            public FileTime LastWriteTime;
            public uint VolumeSerial;
            public uint SizeHigh;
            public uint SizeLow;
            public uint NumberOfLinks;
            public uint IndexHigh;
            public uint IndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileDisposition { [MarshalAs(UnmanagedType.U1)] public bool DeleteFile; }

        /// <summary>以指定的权限和共享模式打开 Windows 文件实体。</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr attributes, uint creation, uint flags, IntPtr template);

        /// <summary>读取句柄对应的卷序列号及文件索引。</summary>
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

        /// <summary>对已验证身份的文件句柄设置删除标记。</summary>
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass, ref FileDisposition information, uint size);

        /// <summary>对持有删除权限的句柄写入变长重命名信息。</summary>
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandleBuffer(SafeFileHandle file, int fileInformationClass, IntPtr information, uint size);
    }
}
