using System.Text;
using RLoop.Core;

namespace RLoop.Cli;

public static partial class Program
{
    private static DoctorCheck FluxNodeComparisonCheck(string? path, bool connected)
    {
        var reason = connected
            ? "A complete, current ProtoFlux node inventory for the connected session has not been established."
            : "ResoLoop is not connected to a Resonite session.";
        return new DoctorCheck("flux-node-comparison", "warning", false,
            $"Flux node comparison is undetermined. {reason} {LocalManagedDlls(path)}");
    }

    private static string LocalManagedDlls(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "The local managed DLL path is not explicitly configured.";
        string directory;
        try
        {
            directory = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "The configured local managed DLL path is invalid.";
        }

        var build = ReadLocalBuildVersion(directory);
        var version = build is null ? "Build.version unavailable." : $"Local Build.version {build}.";
        return $"Configured managed DLL directory '{directory}'. {version} " +
            $"{DescribeManagedDll(directory, "FrooxEngine.dll")} {DescribeManagedDll(directory, "ProtoFlux.Nodes.FrooxEngine.dll")}";
    }

    private static string DescribeManagedDll(string directory, string name)
    {
        try
        {
            var file = new FileInfo(Path.Combine(directory, name));
            var observed = file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file;
            return FormattableString.Invariant($"{name} ({observed.Length} bytes, modified {observed.LastWriteTimeUtc:O}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{name} unavailable.";
        }
    }

    private static Version? ReadLocalBuildVersion(string directory)
    {
        const int maximumBytes = 128;
        try
        {
            var file = new FileInfo(Path.Combine(directory, "Build.version"));
            var observed = file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file;
            if (observed.Length is <= 0 or > maximumBytes) return null;
            using var stream = observed.OpenRead();
            Span<byte> bytes = stackalloc byte[maximumBytes + 1];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            var value = Encoding.UTF8.GetString(bytes[..length]).Trim().TrimStart('\uFEFF');
            return length <= maximumBytes && Version.TryParse(value, out var version) && version.Revision >= 0
                ? version
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
