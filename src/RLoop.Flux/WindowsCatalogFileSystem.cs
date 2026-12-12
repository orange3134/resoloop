using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RLoop.Flux;

internal static class WindowsCatalogFileSystem
{
    private const uint DeleteAccess = 0x00010000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint NormalizedDosPath = 0;
    private const int FileRenameInfoEx = 22;
    private const uint ReplaceIfExists = 0x1;
    private const uint PosixSemantics = 0x2;

    public static string ResolvePath(string path)
    {
        // Opening the input lets the file system resolve links using its own rules.
        using var handle = CreateFileW(ExtendedPath(path), 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw FileSystemError("resolve managed DLL input", path);

        var resolved = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, NormalizedDosPath);
        if (length >= resolved.Capacity)
        {
            resolved.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, NormalizedDosPath);
        }
        if (length == 0) throw FileSystemError("resolve managed DLL input", path);
        if (length >= resolved.Capacity) throw new IOException($"Could not resolve managed DLL input '{path}'.");
        return resolved.ToString();
    }

    public static void Replace(string source, string destination)
    {
        // MoveFileEx cannot replace an open destination, even when its readers allow delete sharing.
        using var handle = CreateFileW(ExtendedPath(source), DeleteAccess, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) throw FileSystemError("replace Flux catalog", destination);

        var target = ExtendedPath(destination);
        // FILE_RENAME_INFO contains flags, a pointer-aligned null root handle, then the filename.
        var lengthOffset = 2 * IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var nameLength = Encoding.Unicode.GetByteCount(target);
        var buffer = new byte[nameOffset + nameLength + sizeof(char)];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, ReplaceIfExists | PosixSemantics);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(lengthOffset), (uint)nameLength);
        Encoding.Unicode.GetBytes(target.AsSpan(), buffer.AsSpan(nameOffset));

        if (!SetFileInformationByHandle(handle, FileRenameInfoEx, buffer, (uint)buffer.Length))
            throw FileSystemError("replace Flux catalog", destination);
    }

    private static IOException FileSystemError(string operation, string path)
    {
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        return new IOException($"Could not {operation} '{path}': {error.Message}", error);
    }

    private static string ExtendedPath(string path)
    {
        if (path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        byte[] information, uint size);
}
