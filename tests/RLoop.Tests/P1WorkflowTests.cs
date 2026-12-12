using System.Text;
using System.Text.Json;
using RLoop.Core;
using RLoop.Flux;

namespace RLoop.Tests;

public sealed partial class P1WorkflowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "resoloop-p1-" + Guid.NewGuid().ToString("N"));
    public P1WorkflowTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void CompilerExpandsIncludeParametersPrototypeAndRepeat()
    {
        var include = Path.Combine(_root, "common.json");
        File.WriteAllText(include, """
            { "prototypes": { "box": { "slot": { "key": "box-${i}", "name": "Box ${i}", "position": [0,0,0] }, "components": [] } } }
            """);
        var main = Path.Combine(_root, "world.json");
        File.WriteAllText(main, """
            {
              "include": "common.json",
              "schemaVersion": "1",
              "ownership": { "key": "compiler" },
              "parameters": { "spacing": 2 },
              "variables": { "title": "Compiled" },
              "slot": { "key": "root", "name": "${title}", "parent": "Root" },
              "children": [
                { "$prototype": "box", "$repeat": { "count": 3, "as": "i", "offset": ["${spacing}",0,0] } }
              ]
            }
            """);

        var document = ApplyDocument.Load(main);

        Assert.Equal("Compiled", document.Slot!.Name);
        Assert.Equal(3, document.Children!.Count);
        Assert.Equal([0f, 0f, 0f], document.Children[0].Slot.Position!);
        Assert.Equal([4f, 0f, 0f], document.Children[2].Slot.Position!);
        Assert.Equal(3, document.Compilation!.Instances);
        Assert.Equal(2, document.Compilation.SourceFiles);
    }

    [Fact]
    public void CompilerRejectsIncludeCyclesAndExpandedKeyConflicts()
    {
        var a = Path.Combine(_root, "a.json");
        var b = Path.Combine(_root, "b.json");
        File.WriteAllText(a, "{\"include\":\"b.json\"}");
        File.WriteAllText(b, "{\"include\":\"a.json\"}");
        Assert.Equal("APPLY_INCLUDE_CYCLE", Assert.Throws<RLoopException>(() => ApplyDocument.Load(a)).Code);

        var conflict = Path.Combine(_root, "conflict.json");
        File.WriteAllText(conflict, """
            { "schemaVersion":"1", "ownership":{"key":"x"}, "slot":{"key":"root","name":"X"},
              "children":[{"slot":{"key":"same","name":"A"}},{"slot":{"key":"same","name":"B"}}] }
            """);
        Assert.Equal("APPLY_EXPANDED_KEY_CONFLICT", Assert.Throws<RLoopException>(() => ApplyDocument.Load(conflict)).Code);
    }

    [Fact]
    public async Task CaptureProducesDeterministicSvgAndSceneSummaryArtifacts()
    {
        var source = Path.Combine(_root, "capture.json");
        File.WriteAllText(source, """
            { "schemaVersion":"1", "ownership":{"key":"capture"},
              "slot":{"key":"root","name":"ResoLoop_Test_Capture","position":[0,0,0],"scale":[2,2,2]},
              "cameras":{"main":{"position":[0,2,-6],"target":[0,0,0],"width":640,"height":360,"representative":true}},
              "children":[{"slot":{"key":"child","name":"Child","position":[1,0,0]}}] }
            """);
        var output = Path.Combine(_root, "capture.svg");

        var result = await SceneArtifactService.CaptureAsync(ApplyDocument.Load(source), "main", output);

        Assert.False(result.ScreenshotAvailable);
        Assert.True(File.Exists(output));
        Assert.True(File.Exists(result.SummaryOutput));
        Assert.Equal(2, result.Summary.Slots);
        Assert.Contains("resoloop wireframe", File.ReadAllText(output));
    }

    [Fact]
    public async Task FluxManifestBuildsAndDeploysModulesInDependencyOrderAndThenNoOps()
    {
        File.WriteAllText(Path.Combine(_root, "base.pg"), "module Base where { 1->display }");
        File.WriteAllText(Path.Combine(_root, "main.pg"), "module Main where { 2->display }");
        var manifest = Path.Combine(_root, "flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "modules":[
              {"name":"main","source":"main.pg","module":"Main","dependsOn":["base"]},
              {"name":"base","source":"base.pg","module":"Base"}
            ] }
            """);
        var fake = new FakeFluxTool();
        var orchestrator = new FluxManifestOrchestrator(fake);

        var first = await orchestrator.DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"), null, null);
        var second = await orchestrator.DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"), null, null);

        Assert.True(first.Success);
        Assert.Equal(["Base", "Main"], fake.Deployed);
        Assert.All(second.Modules, module => Assert.Equal("no-op", module.Action));
        Assert.False(first.Atomic);
    }

    [Fact]
    public async Task FluxManifestPassesResolvedInputAndOutputBindingsToDeployer()
    {
        File.WriteAllText(Path.Combine(_root, "binding.pg"), """
            module Binding
            in Source: Slot element
            out Result: bool
            where { Result = true; Source->display }
            """);
        var manifest = Path.Combine(_root, "binding-flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "modules":[{
              "name":"binding", "source":"binding.pg", "module":"Binding",
              "bindings":{
                "Source":{"target":"$slot:root","mode":"source"},
                "Result":{"target":"$member:target.Enabled","mode":"drive"}
              }
            }] }
            """);
        var fake = new FakeFluxTool();
        var orchestrator = new FluxManifestOrchestrator(fake);
        var resolved = new Dictionary<string, FluxResolvedModuleBindings>
        {
            ["binding"] = new([
                new("Source", "source", "$slot:root", "Reso_Slot", "slot", "Slot"),
                new("Result", "drive", "$member:target.Enabled", "Reso_Member", "member", "bool")
            ])
        };

        var result = await orchestrator.DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"),
            null, null, resolvedBindings: resolved);

        Assert.True(result.Success);
        var request = Assert.Single(fake.Requests);
        Assert.Equal("Reso_Slot", request.InputMap!["Source"]);
        Assert.Equal("Reso_Member", request.OutputMap!["Result"]);
        Assert.Equal(2, Assert.Single(result.Modules).Bindings!.Count);

        resolved["binding"] = new([
            new("Source", "source", "$slot:root", "Reso_RecreatedSlot", "slot", "Slot"),
            new("Result", "drive", "$member:target.Enabled", "Reso_Member", "member", "bool")
        ]);
        var rebound = await orchestrator.DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"),
            null, null, resolvedBindings: resolved);

        Assert.True(Assert.Single(rebound.Modules).Deployed);
        Assert.Equal("Reso_RecreatedSlot", fake.Requests[1].InputMap!["Source"]);
    }

    [Fact]
    public async Task FluxManifestTreatsFluxAndClrScalarAliasesAsEquivalent()
    {
        File.WriteAllText(Path.Combine(_root, "aliases.pg"), """
            module Aliases
            in Count: int
            out Playing: bool
            where { Playing = Count > 0 }
            """);
        var manifest = Path.Combine(_root, "aliases-flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "modules":[{
              "name":"aliases", "source":"aliases.pg", "module":"Aliases",
              "bindings":{
                "Count":{"target":"$member:count.Value","mode":"source"},
                "Playing":{"target":"$member:playing.Value","mode":"drive"}
              }
            }] }
            """);
        var resolved = new Dictionary<string, FluxResolvedModuleBindings>
        {
            ["aliases"] = new([
                new("Count", "source", "$member:count.Value", "M_Count", "member", "System.Int32"),
                new("Playing", "drive", "$member:playing.Value", "M_Playing", "member", "System.Boolean")
            ])
        };

        var result = await new FluxManifestOrchestrator(new FakeFluxTool()).DeployAsync(manifest,
            "Reso_Parent", new Uri("ws://localhost:12449"), null, null, resolvedBindings: resolved);

        Assert.True(result.Success);
    }

    [Fact]
    public void FluxManifestValidationIsOfflineAndChecksPortCoverage()
    {
        File.WriteAllText(Path.Combine(_root, "validated.pg"), """
            module Validated
            in Pool: Slot element
            where { Pool->display }
            """);
        var manifest = Path.Combine(_root, "validated-flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "worldState":"../state.json", "modules":[{
              "name":"validated", "source":"validated.pg", "module":"Validated",
              "bindings":{"Pool":{"target":"$slot:pool","mode":"source"}}
            }] }
            """);

        var result = FluxManifestOrchestrator.ValidateManifest(manifest);

        Assert.True(result.Valid);
        Assert.Equal(1, Assert.Single(result.Modules).Ports);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "..", "state.json")), result.WorldState);
    }

    [Fact]
    public void ExplicitFluxStateIsCurrentDirectoryRelativeButManifestStateIsManifestRelative()
    {
        var manifestDirectory = Path.Combine(_root, "flux");
        var commandDirectory = Path.Combine(_root, "command");
        Directory.CreateDirectory(manifestDirectory);
        Directory.CreateDirectory(commandDirectory);
        var manifest = Path.Combine(manifestDirectory, "modules.json");

        Assert.Equal(Path.Combine(commandDirectory, ".resoloop", "state.json"),
            FluxManifestOrchestrator.ResolveWorldStatePath(manifest, ".resoloop/state.json", "../ignored.json", commandDirectory));
        Assert.Equal(Path.Combine(_root, "manifest-state.json"),
            FluxManifestOrchestrator.ResolveWorldStatePath(manifest, null, "../manifest-state.json", commandDirectory));
    }

    [Theory]
    [InlineData("Note", "Note")]
    [InlineData("Lab/Note", "World/Note")]
    public async Task FluxManifestRejectsModulesThatWouldDeployAsTheSameChild(string first, string second)
    {
        File.WriteAllText(Path.Combine(_root, "note.pg"), "module Note where { 1->display }");
        var manifest = Path.Combine(_root, "collide-flux.json");
        File.WriteAllText(manifest, $$"""
            { "schemaVersion":"1", "modules":[
              {"name":"note-1","source":"note.pg","module":"{{first}}"},
              {"name":"note-2","source":"note.pg","module":"{{second}}"}
            ] }
            """);
        var fake = new FakeFluxTool();

        var validation = Assert.Throws<RLoopException>(() => FluxManifestOrchestrator.ValidateManifest(manifest));
        var deploy = await Assert.ThrowsAsync<RLoopException>(() => new FluxManifestOrchestrator(fake)
            .DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"), null, null));

        Assert.Equal("FLUX_MODULE_CHILD_COLLISION", validation.Code);
        Assert.Equal("FLUX_MODULE_CHILD_COLLISION", deploy.Code);
        Assert.Contains("'note-1', 'note-2'", validation.Message, StringComparison.Ordinal);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void FluxManifestArrayBindingsExplainTheObjectShape()
    {
        File.WriteAllText(Path.Combine(_root, "array.pg"), "module Array where { 1->display }");
        var manifest = Path.Combine(_root, "array-flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "modules":[{
              "name":"array", "source":"array.pg", "module":"Array", "bindings":[]
            }] }
            """);

        var error = Assert.Throws<RLoopException>(() => FluxManifestOrchestrator.ValidateManifest(manifest));

        Assert.Equal("FLUX_MANIFEST_INVALID", error.Code);
        Assert.Contains(error.Suggestions, suggestion => suggestion.Contains("JSON object keyed by module port name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FluxManifestReturnsReobservedModuleChildIdsInsteadOfSdkParentId()
    {
        File.WriteAllText(Path.Combine(_root, "ids.pg"), "module ActualModule where { 1->display }");
        var manifest = Path.Combine(_root, "ids-flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "modules":[{"name":"logical-name","source":"ids.pg","module":"ActualModule"}] }
            """);
        var observations = new Queue<string?>(["Reso_OldModule", "Reso_NewModule", "Reso_NewModule"]);
        var fake = new FakeFluxTool();
        var orchestrator = new FluxManifestOrchestrator(fake);

        var result = await orchestrator.DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"),
            null, null, resolveModuleSlot: (_, _) => Task.FromResult(observations.Dequeue()));

        var deployment = Assert.Single(result.Modules);
        Assert.Equal("Reso_OldModule", deployment.ModuleSlotIdBefore);
        Assert.Equal("Reso_NewModule", deployment.ModuleSlotIdAfter);
        Assert.NotEqual(result.ParentSlotId, deployment.ModuleSlotIdAfter);

        var reconnected = await orchestrator.DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"),
            null, null, sessionId: "connection-2",
            resolveModuleSlot: (_, _) => Task.FromResult(observations.Dequeue()));

        Assert.Equal("no-op", Assert.Single(reconnected.Modules).Action);
        Assert.Single(fake.Requests);
    }

    [Theory]
    [InlineData("unchanged", "no-op")]
    [InlineData("target-not-referenced", "update")]
    [InlineData("source-changed", "update")]
    [InlineData("module-child-missing", "update")]
    [InlineData("no-binding-verifier", "update")]
    public async Task FluxManifestKeepsModulesThatAreStillWiredAfterAWorldReload(string change, string expected)
    {
        var name = "Reload" + change.Replace("-", "");
        File.WriteAllText(Path.Combine(_root, name + ".pg"),
            $"module {name}\nin Source: Slot element\nout Result: bool\nwhere {{ Result = true; Source->display }}");
        var manifest = Path.Combine(_root, name + "-flux.json");
        File.WriteAllText(manifest, $$"""
            { "schemaVersion":"1", "modules":[{ "name":"{{name}}", "source":"{{name}}.pg", "module":"{{name}}", "bindings":{
              "Source":{"target":"$slot:root","mode":"source"}, "Result":{"target":"$member:target.Enabled","mode":"drive"} } }] }
            """);
        Dictionary<string, FluxResolvedModuleBindings> Bindings(string slotId, string memberId) => new()
        {
            [name] = new([new("Source", "source", "$slot:root", slotId, "slot", "Slot"),
                new("Result", "drive", "$member:target.Enabled", memberId, "member", "bool")])
        };
        var fake = new FakeFluxTool();
        var orchestrator = new FluxManifestOrchestrator(fake);
        var uri = new Uri("ws://localhost:12449");
        await orchestrator.DeployAsync(manifest, "Reso_OldParent", uri, null, null, "session-1", Bindings("Reso_OldSlot", "Reso_OldMember"),
            (_, _) => Task.FromResult<string?>("Reso_OldModule"));
        var statePath = Path.Combine(_root, ".resoloop", "flux-state", Path.GetFileName(manifest));
        var originalCheckpoint = File.ReadAllText(statePath);
        if (change == "source-changed") File.AppendAllText(Path.Combine(_root, name + ".pg"), "\n");
        var references = new Dictionary<string, string>
            { ["Source"] = "Reso_NewSlot", ["Result"] = change == "target-not-referenced" ? "Reso_OldMember" : "Reso_NewMember" };

        // After a reload the parent and every target have new IDs.
        var reloaded = await orchestrator.DeployAsync(manifest, "Reso_NewParent", uri, null, null, "session-2",
            Bindings("Reso_NewSlot", "Reso_NewMember"),
            (_, _) => Task.FromResult<string?>(change == "module-child-missing" ? null : "Reso_NewModule"),
            verifyModuleBindings: change == "no-binding-verifier" ? null : (_, bindings, _) =>
                Task.FromResult(bindings.Bindings.All(binding => references.GetValueOrDefault(binding.Name) == binding.TargetId)));

        var deployment = Assert.Single(reloaded.Modules);
        Assert.Equal(expected, deployment.Action);
        if (expected == "update")
        {
            Assert.Equal("Reso_NewMember", fake.Requests[^1].OutputMap!["Result"]);
            if (change is "module-child-missing" or "target-not-referenced")
            {
                Assert.False(reloaded.Success);
                Assert.Equal(originalCheckpoint, File.ReadAllText(statePath));
            }
            else Assert.True(reloaded.Success);
            return;
        }
        Assert.Single(fake.Requests);
        // Even with unchanged IDs, confirm each named binding so manual rewiring is not hidden by the checkpoint.
        var verified = false;
        var again = await orchestrator.DeployAsync(manifest, "Reso_NewParent", uri, null, null, "session-3",
            Bindings("Reso_NewSlot", "Reso_NewMember"), (_, _) => Task.FromResult<string?>("Reso_NewModule"),
            verifyModuleBindings: (_, bindings, _) =>
            {
                verified = true;
                return Task.FromResult(bindings.Bindings.All(binding => references.GetValueOrDefault(binding.Name) == binding.TargetId));
            });
        Assert.Equal("no-op", Assert.Single(again.Modules).Action);
        Assert.True(verified);
    }

    [Fact]
    public async Task FluxManifestKeepsUnboundModulesAfterAWorldReload()
    {
        File.WriteAllText(Path.Combine(_root, "unbound.pg"), "module Unbound where { 1->display }");
        var manifest = Path.Combine(_root, "unbound-flux.json");
        File.WriteAllText(manifest, """{ "schemaVersion":"1", "modules":[{"name":"unbound","source":"unbound.pg","module":"Unbound"}] }""");
        var fake = new FakeFluxTool();
        var orchestrator = new FluxManifestOrchestrator(fake);
        var uri = new Uri("ws://localhost:12449");
        await orchestrator.DeployAsync(manifest, "Reso_OldParent", uri, null, null, "session-1",
            resolveModuleSlot: (_, _) => Task.FromResult<string?>("Reso_OldModule"));

        var reloaded = await orchestrator.DeployAsync(manifest, "Reso_NewParent", uri, null, null, "session-2",
            resolveModuleSlot: (_, _) => Task.FromResult<string?>("Reso_NewModule"));

        Assert.Equal("no-op", Assert.Single(reloaded.Modules).Action);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task FluxManifestRejectsDeclaredBindingsThatWereNotResolved()
    {
        File.WriteAllText(Path.Combine(_root, "unresolved.pg"), "module Unresolved where { 1->display }");
        var manifest = Path.Combine(_root, "unresolved-flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "modules":[{
              "name":"unresolved", "source":"unresolved.pg", "module":"Unresolved",
              "bindings":{"Source":{"target":"$slot:root","mode":"source"}}
            }] }
            """);

        var error = await Assert.ThrowsAsync<RLoopException>(() => new FluxManifestOrchestrator(new FakeFluxTool())
            .DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"), null, null));

        Assert.Equal("FLUX_BINDINGS_UNRESOLVED", error.Code);
    }

    [Theory]
    [InlineData("1.9.0", false)]
    [InlineData("1.11.0", true)]
    [InlineData("1.11.3-preview", true)]
    [InlineData("2.0.0", false)]
    [InlineData(null, false)]
    public void FluxSdkCompatibilityIsExplicit(string? version, bool expected) =>
        Assert.Equal(expected, FluxCompatibility.Check(version).Compatible);

    [Fact]
    public void FluxDiagnosticsParseStdoutLocationsAndSeparatePrimaryFromCascade()
    {
        const string stdout = """
            C:/project/Main.pg(3,3,3,4): error: Unable to parse expression inside a context sequence:
            Expecting: Expression
            C:/project/Main.pg(3,3,3,4): warning: Found a bottom value. Skipping node generation for it and its children.
            """;

        var diagnostics = FluxDiagnostics.Parse(stdout, "");

        Assert.Equal(2, diagnostics.Count);
        Assert.Equal("stdout", diagnostics[0].Channel);
        Assert.Equal("parse", diagnostics[0].Category);
        Assert.True(diagnostics[0].IsPrimary);
        Assert.Equal("cascade", diagnostics[1].Category);
        Assert.False(diagnostics[1].IsPrimary);
    }

    [Fact]
    public async Task FluxManagedDataProbeDistinguishesSuccessfulAutoDiscoveryFromFailure()
    {
        var successTool = new FakeFluxTool
        {
            BuildResult = new FluxResult(true, 0, "Added Froox nodes: 3306\n", "")
        };

        var success = await FluxManagedDataProbe.RunAsync(successTool, null);

        Assert.True(success.Success);
        Assert.True(success.AutoDiscovery);
        Assert.Equal(3306, success.LoadedNodes);
        Assert.Null(Assert.Single(successTool.BuildRequests).LibraryPath);

        var failureTool = new FakeFluxTool
        {
            BuildResult = new FluxResult(false, 1, "", "Could not find FrooxEngine assemblies")
        };
        var failure = await FluxManagedDataProbe.RunAsync(failureTool, "C:/missing-managed-data");

        Assert.False(failure.Success);
        Assert.False(failure.AutoDiscovery);
        Assert.Contains("Could not find FrooxEngine assemblies", failure.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FluxManagedDataProbePrefersPrimaryThenOrdinaryDiagnostics(bool? hasPrimary)
    {
        const string stdout = "module.pg(1,2,3,4): warning: ordinary diagnostic";
        const string stderr = """
            module.pg(2,3,4,5): error: primary diagnostic
               at Sdk.Command.Main()
            """;
        var diagnostics = FluxDiagnostics.Parse(stdout, stderr);
        var ordinary = Assert.Single(diagnostics, diagnostic => diagnostic.Channel == "stdout");
        var primary = Assert.Single(diagnostics, diagnostic => diagnostic.Channel == "stderr");
        var tool = new FakeFluxTool
        {
            BuildResult = new FluxResult(false, 1, stdout, stderr, Diagnostics: diagnostics,
                PrimaryDiagnostics: hasPrimary switch { true => [primary], false => [], null => null })
        };

        var result = await FluxManagedDataProbe.RunAsync(tool, null);

        Assert.Equal((hasPrimary == true ? primary : ordinary).Message, result.Message);
    }

    [Theory]
    [InlineData("\n", true)]
    [InlineData("\r\n", false)]
    public async Task FluxManagedDataProbeShowsTheCompleteExceptionMessageBeforeTheStack(string newline, bool stderrIsComplete)
    {
        var message = string.Join(newline, [
            "Unhandled exception. System.Exception: Missing managed libraries",
            "- FrooxEngine.dll", "- LZ4.dll", "- MimeDetective.dll", "- BepuPhysics.dll",
            "- Elements.Assets.dll", "- Elements.Quantity.dll", "- Elements.Core.dll",
            "- ProtoFluxBindings.dll", "- ProtoFlux.Nodes.FrooxEngine.dll", "- ProtoFlux.Nodes.Core.dll", "- ProtoFlux.Core.dll",
            "", "These were the directories I searched in:", "- /sdk/managed", "- /steam/managed"
        ]);
        var exception = message + newline + "   at FluxSDK.FrooxBridge.Load.throwMissingAssemblies()"
            + newline + "   at FluxSDK.CLI.Main.main(String[] args) in /sdk/Main.fs:line 32";
        const string otherHeader = "Unhandled exception. System.InvalidOperationException: Other stream";
        var tool = new FakeFluxTool
        {
            BuildResult = stderrIsComplete
                ? new FluxResult(false, 134, otherHeader + "\n   at Other.Command.Main()", exception)
                : new FluxResult(false, 134, exception, otherHeader)
        };

        var result = await FluxManagedDataProbe.RunAsync(tool, null);

        Assert.Equal(message.ReplaceLineEndings("\n"), result.Message.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task FluxManagedDataProbePreservesBothEndsOfAnOversizedExceptionMessage()
    {
        var exception = "Unhandled exception. System.Exception: FrooxEngine.dll\n"
            + string.Concat(Enumerable.Repeat("💾", 2500))
            + "\nSearch directory: /steam/managed\n   at FluxSDK.CLI.Main.main(String[] args)";
        var tool = new FakeFluxTool { BuildResult = new FluxResult(false, 134, "", exception) };

        var result = await FluxManagedDataProbe.RunAsync(tool, null);

        Assert.InRange(result.Message.Length, 1, 4096);
        Assert.Contains("FrooxEngine.dll", result.Message);
        Assert.Contains("/steam/managed", result.Message);
        Assert.Contains("truncated", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FluxSDK.CLI.Main", result.Message);
        _ = new UnicodeEncoding(false, false, true).GetByteCount(result.Message);
    }

    [Theory]
    [InlineData("Unhandled exception. System.Exception:\n\n   at Sdk.Command.Main()", "at Sdk.Command.Main()")]
    [InlineData("Unhandled exception. System.Exception: incomplete\nlast line\n", "last line")]
    [InlineData("", "Flux-SDK check/build probe failed with exit code 134.")]
    public async Task FluxManagedDataProbeUsesFallbackWhenNoExceptionMessageCanBeExtracted(string stderr, string expected)
    {
        var tool = new FakeFluxTool { BuildResult = new FluxResult(false, 134, "", stderr) };

        var result = await FluxManagedDataProbe.RunAsync(tool, null);

        Assert.Equal(expected, result.Message);
    }

    [Fact]
    public void FluxNodeCatalogPreservesDuplicateShortNamesAndParsesPorts()
    {
        var nodes = FluxNodeCatalog.Parse("""
            ToLower:
              FullName: FrooxEngine.ProtoFlux.Runtimes.Execution.Nodes.Strings.ToLower
              ThisType: "string"
              Inputs:
                Str: string
              Outputs: {}
              Globals: {}

            ToLower:
              FullName: FrooxEngine.ProtoFlux.Runtimes.Execution.Nodes.Characters.ToLower
              ThisType: "char"
              Inputs:
                Character: char
              Outputs:
                Value: char
              Globals: {}
            """);

        Assert.Equal(2, nodes.Count);
        Assert.All(nodes, node => Assert.Equal("ToLower", node.Name));
        Assert.Equal(2, nodes.Select(node => node.FullName).Distinct().Count());
        Assert.Equal("Str", Assert.Single(nodes[0].Inputs).Name);
        Assert.Equal("Value", Assert.Single(nodes[1].Outputs).Name);
    }

    [Fact]
    public async Task FluxManifestRejectsZeroNodeBuildBeforeDeploy()
    {
        File.WriteAllText(Path.Combine(_root, "empty.pg"), "module Empty\nwhere { }");
        var manifest = Path.Combine(_root, "empty-flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "modules":[{"name":"empty","source":"empty.pg","module":"Empty"}] }
            """);
        var fake = new FakeFluxTool { BuildResult = new FluxResult(true, 0, "Packing 0 ProtoFlux nodes and 0 comments.", "") };

        var error = await Assert.ThrowsAsync<RLoopException>(() => new FluxManifestOrchestrator(fake)
            .DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"), null, null));

        Assert.Equal("FLUX_EMPTY_MODULE", error.Code);
        Assert.Empty(fake.Deployed);
    }

    [Fact]
    public async Task FluxManifestRejectsInterfaceGlobalBeforeDeploy()
    {
        File.WriteAllText(Path.Combine(_root, "button.pg"), """
            module Button
            in TouchButton: IButton global
            where { TouchButton->display }
            """);
        var manifest = Path.Combine(_root, "button-flux.json");
        File.WriteAllText(manifest, """
            { "schemaVersion":"1", "modules":[{"name":"button","source":"button.pg","module":"Button",
              "bindings":{"TouchButton":{"target":"$component:button","mode":"source"}}}] }
            """);
        var resolved = new Dictionary<string, FluxResolvedModuleBindings>
        {
            ["button"] = new([new("TouchButton", "source", "$component:button", "Reso_Button", "component", "FrooxEngine.PhysicalButton")])
        };
        var fake = new FakeFluxTool();

        var error = await Assert.ThrowsAsync<RLoopException>(() => new FluxManifestOrchestrator(fake)
            .DeployAsync(manifest, "Reso_Parent", new Uri("ws://localhost:12449"), null, null, resolvedBindings: resolved));

        Assert.Equal("FLUX_INTERFACE_GLOBAL_UNSUPPORTED", error.Code);
        Assert.Empty(fake.BuildRequests);
        Assert.Empty(fake.Deployed);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class FakeFluxTool : IFluxTool
    {
        public List<string> Deployed { get; } = [];
        public List<FluxDeployRequest> Requests { get; } = [];
        public List<FluxBuildRequest> BuildRequests { get; } = [];
        public FluxResult? BuildResult { get; init; }
        public Task<FluxResult> BuildAsync(FluxBuildRequest request, CancellationToken cancellationToken = default)
        {
            BuildRequests.Add(request);
            return Task.FromResult(BuildResult ?? new FluxResult(true, 0, "", ""));
        }
        public Task<FluxResult> CheckAsync(FluxBuildRequest request, CancellationToken cancellationToken = default) => BuildAsync(request, cancellationToken);
        public Task<FluxResult> WatchAsync(FluxBuildRequest request, CancellationToken cancellationToken = default) => BuildAsync(request, cancellationToken);
        public Task<FluxResult> DeployAsync(FluxDeployRequest request, CancellationToken cancellationToken = default)
        {
            Deployed.Add(request.Module);
            Requests.Add(request);
            return Task.FromResult(new FluxResult(true, 0, "", "", "Reso_" + request.Module));
        }
        public Task<FluxToolStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new FluxToolStatus(true, "fake", "1.9.0"));
    }
}
