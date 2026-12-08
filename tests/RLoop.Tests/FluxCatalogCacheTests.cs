using System.Security.Cryptography;
using System.Text;
using RLoop.Core;
using RLoop.Flux;

namespace RLoop.Tests;

public sealed class FluxCatalogCacheTests(CommandProbeFixture probe) : IDisposable, IClassFixture<CommandProbeFixture>
{
    private readonly string _root = Directory.CreateTempSubdirectory("resoloop-catalog-").FullName;

    private string Cache => Path.Combine(_root, "cache");
    private string Library => Path.Combine(_root, "管理 DLL");

    [Fact]
    public async Task ReusesUntilTopLevelDllInputsChange()
    {
        var dll = CreateLibrary();
        var initial = await Generate(Library);
        Assert.Equal(Library, initial.LibraryIdentity);
        Assert.Equal(Node(initial), Node(await Generate(Library)));

        File.SetLastWriteTimeUtc(dll, File.GetLastWriteTimeUtc(dll).AddMinutes(5));
        var touched = await Generate(Library);
        Assert.NotEqual(Node(initial), Node(touched));

        File.WriteAllText(dll, "replacement with a new length");
        var replaced = await Generate(Library);
        Assert.NotEqual(Node(touched), Node(replaced));

        var addedPath = Path.Combine(Library, "Added.dll");
        File.WriteAllText(addedPath, "added");
        var added = await Generate(Library);
        Assert.NotEqual(Node(replaced), Node(added));
        File.Delete(addedPath);

        Assert.Equal(Node(replaced), Node(await Generate(Library)));
        var refreshed = await Generate(Library, refresh: true);
        Assert.NotEqual(Node(replaced), Node(refreshed));
        Assert.Equal(Node(refreshed), Node(await Generate(Library)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("empty")]
    [InlineData("missing")]
    [InlineData("unknown-version")]
    public async Task DoesNotPersistWhenInputsCannotBeIdentified(string? mode)
    {
        var library = mode is null ? null : Library;
        if (mode == "empty") Directory.CreateDirectory(Library);
        if (mode == "unknown-version") CreateLibrary();
        var executable = mode == "unknown-version" ? RenameProbe("UnknownVersion") : null;
        var first = await Generate(library, executable: executable);
        var second = await Generate(library, executable: executable);

        Assert.Equal(library ?? "auto", first.LibraryIdentity);
        Assert.Null(first.CachePath);
        Assert.Null(second.CachePath);
        Assert.NotEqual(Node(first), Node(second));
        Assert.False(Directory.Exists(Cache));
    }

    [Theory]
    [InlineData("replace", "FLUX_NODE_CATALOG_INPUTS_CHANGED")]
    [InlineData("remove", "FLUX_NODE_CATALOG_INPUTS_CHANGED")]
    [InlineData("fail", "FLUX_NODE_CATALOG_FAILED")]
    public async Task FailedGenerationLeavesThePreviousCatalogIntact(string marker, string code)
    {
        var dll = CreateLibrary();
        var previous = await Generate(Library);
        var previousPath = Assert.IsType<string>(previous.CachePath);
        var previousBytes = File.ReadAllBytes(previousPath);

        var markerPath = Path.Combine(Library, marker);
        File.WriteAllText(markerPath, "");
        var failure = await Assert.ThrowsAsync<RLoopException>(() => Generate(Library, refresh: true));
        Assert.Equal(code, failure.Code);
        Assert.Equal(previousPath, Assert.Single(Directory.GetFileSystemEntries(Cache)));
        Assert.Equal(previousBytes, File.ReadAllBytes(previousPath));

        File.Delete(markerPath);
        if (marker == "remove") File.WriteAllText(dll, "restored with a different length");
        Assert.NotEqual(Node(previous), Node(await Generate(Library, refresh: true)));
    }

    [Fact]
    public async Task CancellingAfterTheSdkWritesDoesNotPublishOrLeaveTemporaryOutput()
    {
        CreateLibrary();
        File.WriteAllText(Path.Combine(Library, "wait"), "");
        var marker = Path.Combine(Library, "started");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var generation = Generate(Library, cancellationToken: cancellation.Token);
        try
        {
            while (!File.Exists(marker) && !generation.IsCompleted)
                await Task.Delay(20, cancellation.Token);
            Assert.True(File.Exists(marker), "The fixture must write output before the cancellation.");
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await generation);
        }
        Assert.Empty(Directory.GetFileSystemEntries(Cache));
    }

    [Fact]
    public async Task ParallelRequestsPublishACompleteCatalogAndAllowRefreshDuringARead()
    {
        CreateLibrary();
        var parallel = await Task.WhenAll(Generate(Library), Generate(Library));
        var cached = await Generate(Library);
        Assert.Contains(Node(cached), parallel.Select(Node));
        var path = Assert.IsType<string>(cached.CachePath);
        using var oldFile = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var oldReader = new StreamReader(oldFile);

        var refresh = Generate(Library, refresh: true);
        var read = Generate(Library);
        await Task.WhenAll(refresh, read);
        Assert.Contains(Node(cached), await oldReader.ReadToEndAsync());
        Assert.Equal(Node(await refresh), Node(await Generate(Library)));
        Assert.Contains(Node(await read), new[] { Node(cached), Node(await refresh) });
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(Cache)));
    }

    [Fact]
    public async Task LegacyPathOnlyCatalogIsLeftInPlaceAndNeverLoaded()
    {
        CreateLibrary();
        Directory.CreateDirectory(Cache);
        var oldKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("1.9.0\n" + Library)))[..16];
        var legacy = Path.Combine(Cache, $"nodes-1-9-0-{oldKey}.json");
        File.WriteAllText(legacy, "This represents stale content, which must not be opened.");

        var generated = await Generate(Library);
        Assert.NotEqual(legacy, generated.CachePath);
        Assert.True(File.Exists(legacy));
        Assert.Single(generated.Nodes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetargetingALinkInvalidatesEvenWhenDllAttributesMatch(bool parentLink)
    {
        var first = Path.Combine(_root, "first");
        var second = Path.Combine(_root, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        var firstDll = Path.Combine(first, "Engine.DLL");
        var secondDll = Path.Combine(second, "Engine.DLL");
        File.WriteAllText(firstDll, "same");
        File.WriteAllText(secondDll, "size");
        File.SetLastWriteTimeUtc(secondDll, File.GetLastWriteTimeUtc(firstDll));

        string link;
        string library;
        if (parentLink)
        {
            link = Path.Combine(_root, "latest");
            library = Path.Combine(link, "managed");
            Directory.CreateDirectory(Path.Combine(first, "managed"));
            Directory.CreateDirectory(Path.Combine(second, "managed"));
            File.Move(firstDll, Path.Combine(first, "managed", "Engine.DLL"));
            File.Move(secondDll, Path.Combine(second, "managed", "Engine.DLL"));
        }
        else
        {
            Directory.CreateDirectory(Library);
            link = Path.Combine(Library, "Engine.DLL");
            library = Library;
        }

        if (!TryCreateLink(link, parentLink ? first : firstDll, parentLink)) return;
        var original = await Generate(library);
        if (parentLink) Directory.Delete(link);
        else File.Delete(link);
        Assert.True(TryCreateLink(link, parentLink ? second : secondDll, parentLink));
        Assert.NotEqual(Node(original), Node(await Generate(library)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TracksTheActualDllWhenASymlinkTargetContainsAParentSegment(bool directoryLink)
    {
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(other, "managed")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(other, "child")).FullName;
        var lexicalTarget = Directory.CreateDirectory(Path.Combine(_root, "managed")).FullName;
        if (!TryCreateLink(Path.Combine(_root, "route"), child, directory: true)) return;
        var dll = Path.Combine(target, "Engine.dll");
        var decoy = Path.Combine(lexicalTarget, "Engine.dll");
        File.WriteAllText(dll, "actual");
        File.WriteAllText(decoy, "different path");

        Directory.CreateDirectory(Library);
        var relativeTarget = Path.Combine("route", "..", "managed");
        var library = Library;
        if (directoryLink)
        {
            library = Path.Combine(_root, "latest");
            if (!TryCreateLink(library, relativeTarget, directory: true)) return;
        }
        else
        {
            if (!TryCreateLink(Path.Combine(library, "Engine.dll"),
                Path.Combine("..", relativeTarget, "Engine.dll"), directory: false)) return;
        }

        // Ask the OS which DLL this path opens, since link traversal differs across platforms.
        var observed = File.ReadAllText(Path.Combine(library, "Engine.dll"));
        Assert.Contains(observed, new[] { "actual", "different path" });
        var trackedDll = observed == "actual" ? dll : decoy;
        var untrackedDll = observed == "actual" ? decoy : dll;
        var initial = await Generate(library);
        File.WriteAllText(untrackedDll, "updated file outside the resolved library");
        Assert.Equal(Node(initial), Node(await Generate(library)));

        File.WriteAllText(trackedDll, "updated input with a new length");
        var updated = await Generate(library);
        Assert.NotEqual(Node(initial), Node(updated));
        Assert.NotEqual(initial.CachePath, updated.CachePath);
    }

    private static bool TryCreateLink(string path, string target, bool directory)
    {
        try
        {
            if (directory) Directory.CreateSymbolicLink(path, target);
            else File.CreateSymbolicLink(path, target);
            return true;
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314 &&
            !string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    private string CreateLibrary()
    {
        Directory.CreateDirectory(Library);
        var dll = Path.Combine(Library, "Engine.DLL");
        File.WriteAllText(dll, "initial");
        return dll;
    }

    private string RenameProbe(string name)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        foreach (var file in Directory.EnumerateFiles(probe.OutputDirectory))
        {
            var fileName = Path.GetFileName(file);
            var destination = fileName == ProbeName() ? name + (OperatingSystem.IsWindows() ? ".exe" : "") : fileName;
            File.Copy(file, Path.Combine(directory, destination));
        }
        return Path.Combine(directory, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
    }

    private static string ProbeName() => OperatingSystem.IsWindows() ? "CommandProbe.exe" : "CommandProbe";

    private Task<FluxNodeCatalogDocument> Generate(string? library, bool refresh = false, string? executable = null,
        CancellationToken cancellationToken = default)
    {
        var tool = new FluxProcessTool(executable ?? Path.Combine(probe.OutputDirectory, ProbeName()), new UnusedDeployer());
        return FluxNodeCatalog.GetOrCreateAsync(tool, library, Cache, refresh, cancellationToken);
    }

    private static string Node(FluxNodeCatalogDocument document) => Assert.Single(document.Nodes).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class UnusedDeployer : IFluxDeployer
    {
        public Task<FluxResult> DeployAsync(FluxDeployRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
