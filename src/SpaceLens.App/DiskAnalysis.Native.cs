using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SpaceLens.App;

internal static partial class DiskAnalysis
{
    // Directory enumeration can flag a cloud placeholder even when GetFileAttributes
    // does not. Never follow reparse points or recall data to satisfy an analysis.
    private const FileAttributes Excluded = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.Device | (FileAttributes)0x00040000 | (FileAttributes)0x00400000 | (FileAttributes)0x00100000;

    private static void CheckLocal(FileAttributes attributes)
    {
        if ((attributes & Excluded) != 0) throw new IOException("跳过链接、设备或云端占位项");
    }

    private static void CheckDirectoryChain(string path)
    {
        // Check from the drive towards the leaf, including parents above the selected root.
        int start = Path.GetPathRoot(path)!.Length;
        CheckLocal(File.GetAttributes(path[..start]));
        for (int i = start; i < path.Length; i++)
            if (path[i] == Path.DirectorySeparatorChar) CheckLocal(File.GetAttributes(path[..i]));
        if (path.Length > start) CheckLocal(File.GetAttributes(path));
    }

    private static SafeFileHandle Open(string path, bool content = false, bool directory = false)
    {
        const uint readAttributes = 0x80, genericRead = 0x80000000, openExisting = 3;
        const uint openReparsePoint = 0x00200000, noRecall = 0x00100000, backupSemantics = 0x02000000;
        string native = path;
        if (path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
            native = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var share = content ? FileShare.Read : directory ? FileShare.ReadWrite : FileShare.ReadWrite | FileShare.Delete;
        var handle = CreateFileW(native, content ? genericRead : readAttributes, share, IntPtr.Zero,
            openExisting, openReparsePoint | noRecall | (directory ? backupSemantics : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }
        return handle;
    }

    private static BasicInfo ReadBasic(SafeFileHandle file)
    {
        if (!GetFileInformationByHandleEx(file, 0, out BasicInfo basic, Marshal.SizeOf<BasicInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        CheckLocal(basic.Attributes);
        return basic;
    }

    private static FileStat ReadStat(SafeFileHandle file, bool needIdentity)
    {
        var basic = ReadBasic(file);
        if (!GetFileInformationByHandleEx(file, 1, out StandardInfo info, Marshal.SizeOf<StandardInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (info.Directory != 0 || info.DeletePending != 0 || info.NumberOfLinks == 0)
            throw new IOException("文件已变化或正在删除");
        long bytes = info.AllocationSize;
        if ((basic.Attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
        {
            if (!GetFileInformationByHandleEx(file, 8, out CompressionInfo compression, Marshal.SizeOf<CompressionInfo>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            bytes = compression.CompressedFileSize;
        }
        FileIdentity identity = default;
        if ((info.NumberOfLinks > 1 || needIdentity) &&
            !GetFileInformationByHandleEx(file, 18, out identity, Marshal.SizeOf<FileIdentity>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(identity, info.EndOfFile, bytes, basic.ChangeTime, info.NumberOfLinks);
    }

    private readonly record struct FileStat(FileIdentity Identity, long Length, long Allocated, long Changed, uint Links);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Created, Accessed, Written, ChangeTime;
        public FileAttributes Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct CompressionInfo { public long CompressedFileSize; }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong Volume, Guid FileId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out StandardInfo value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out CompressionInfo value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileIdentity value, int size);
}
