using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace RLoop.Flux;

internal static class FluxCatalogInputs
{
    public static string? TryGetKey(string version, string libraryPath, CancellationToken cancellationToken)
    {
        try
        {
            var directory = ResolvePath(libraryPath);
            var files = new List<DllInput>();
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!file.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                var observed = file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    ? new FileInfo(ResolvePath(file.FullName))
                    : file;
                files.Add(new DllInput(file.Name, observed.FullName, observed.Length, observed.LastWriteTimeUtc));
            }
            if (files.Count == 0) return null;
            var inputs = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version, libraryPath, directory, files = files.OrderBy(file => file.Name, StringComparer.Ordinal)
            });
            return Convert.ToHexString(SHA256.HashData(inputs));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ResolvePath(string path) => OperatingSystem.IsWindows()
        ? WindowsCatalogFileSystem.ResolvePath(path)
        : ResolveUnixPath(path);

    private static string ResolveUnixPath(string path)
    {
        // The OS follows a directory link before applying a subsequent ".." in a link target.
        var resolved = RealPath(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero) throw new IOException($"Could not resolve managed DLL input '{path}'.");
        try
        {
            var fullPath = Marshal.PtrToStringUTF8(resolved);
            return fullPath is not null && !fullPath.Contains('\uFFFD')
                ? fullPath
                : throw new IOException($"Could not decode the resolved managed DLL input '{path}'.");
        }
        finally
        {
            Free(resolved);
        }
    }

    [DllImport("libc", EntryPoint = "realpath")]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr address);

    private sealed record DllInput(string Name, string Path, long Size, DateTime LastWriteTimeUtc);
}
