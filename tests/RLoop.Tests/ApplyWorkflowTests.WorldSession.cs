using System.Text.Json.Nodes;
using RLoop.Core;

namespace RLoop.Tests;

public sealed partial class ApplyWorkflowTests
{
    [Fact]
    public async Task ReloadWithSameConnectionAndSlotIdsResolvesNewComponentWithoutWrites()
    {
        var document = Document("collision", """[{"key":"target","type":"Test.Target","fields":{"Enabled":true}}]""");
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "collision.state.json");
        var initial = await service.ApplyAsync(document, new ApplyOptions(state));
        var oldComponent = StateId(state, "target");
        client.ReloadWorld(client.SessionId, initial.SlotId);
        client.ResetWriteCounts();
        var currentComponent = Assert.Single(Assert.Single(client.Root.Children).Components).Id;
        Assert.NotEqual(oldComponent, currentComponent);

        var result = await service.ApplyAsync(document, new ApplyOptions(state));
        var resolved = await service.ResolveComponentSelectorAsync("$component:target", state);

        Assert.Equal(currentComponent, resolved);
        Assert.Equal(initial.SlotId, result.SlotId);
        Assert.Equal(0, result.ComponentsAdded);
        Assert.Equal(0, client.Writes);
    }

    private const string RelocatableBindings = """
        {"schemaVersion":"1","ownership":{"key":"relocatable-collision"},
         "slot":{"key":"root","name":"ManagedTool","parent":"Root","runtimeRelocatable":true},
         "components":[{"key":"anchor","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}],
         "children":[{"slot":{"key":"child","name":"ChildTool","runtimeRelocatable":true},
          "components":[{"key":"child-anchor","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}]}]}
        """;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RelocatableSlotResumesAfterUnconfirmedComponentCreation(bool reopened, bool legacyCheckpoint)
    {
        var document = ReloadDocument("relocatable-resume", RelocatableBindings);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "relocatable-resume.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));

        var manifest = JsonNode.Parse(RelocatableBindings)!;
        manifest["components"]!.AsArray().Add(JsonNode.Parse("""{"key":"extra","type":"Test.Source"}"""));
        var extended = ReloadDocument("relocatable-resume-extended", manifest.ToJsonString());
        client.ResetWriteCounts();
        client.FailOnWrite = 1;
        await Assert.ThrowsAsync<IOException>(() => service.ApplyAsync(extended, new ApplyOptions(state)));
        client.FailOnWrite = null;
        if (legacyCheckpoint)
        {
            var checkpoint = JsonNode.Parse(File.ReadAllText(state))!.AsObject();
            checkpoint.Remove("worldSessionId");
            checkpoint["components"]!["extra"]!.AsObject().Remove("pendingCreate");
            File.WriteAllText(state, checkpoint.ToJsonString());
        }
        if (reopened) client.ReloadWorld("reconnected");
        else
        {
            client.SessionId = "reconnected";
            if (!legacyCheckpoint) client.WorldSessionId = null;
        }
        client.ResetWriteCounts();

        var originalSlot = Assert.Single(client.Root.Children);
        Assert.Equal(originalSlot.Id, await service.ResolveSlotSelectorAsync("$slot:root", state));
        var resumed = await service.ApplyAsync(extended, new ApplyOptions(state));

        Assert.Equal(originalSlot.Id, resumed.SlotId);
        Assert.Equal(1, resumed.ComponentsAdded);
        Assert.Equal(1, client.Writes);
    }

    [Fact]
    public async Task RelocatableEvidenceSurvivesClearingItsRawIdAndWorldIdentity()
    {
        var manifest = JsonNode.Parse(RelocatableBindings)!;
        manifest["slot"]!.AsObject().Remove("runtimeRelocatable");
        var document = ReloadDocument("relocatable-cleared-binding", manifest.ToJsonString());
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "relocatable-cleared-binding.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ReloadWorld("reopened");
        var managedRoot = Assert.Single(client.Root.Children);
        await client.DeleteSlotAsync(Assert.Single(managedRoot.Children).Id);
        manifest.AsObject().Remove("children");
        var trimmed = ReloadDocument("relocatable-cleared-binding-trimmed", manifest.ToJsonString());
        await service.ApplyAsync(trimmed, new ApplyOptions(state));

        client.WorldSessionId = null;
        await service.ApplyAsync(trimmed, new ApplyOptions(state));
        var observedChild = client.AddSlotWithId(managedRoot, "recovered-child", "ChildTool");
        client.PrependComponent(observedChild, "Test.Target", new Dictionary<string, string> { ["Enabled"] = "true" });

        Assert.Equal(observedChild.Id, await service.ResolveSlotSelectorAsync("$slot:child", state));
    }

    [Fact]
    public async Task ReloadedRelocatableBindingsDoNotTargetReusedIds()
    {
        var document = ReloadDocument("relocatable-collision", RelocatableBindings);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "relocatable-collision.state.json");
        var initial = await service.ApplyAsync(document, new ApplyOptions(state));
        var originalCheckpoint = File.ReadAllText(state);
        var oldChildId = Assert.Single(Assert.Single(client.Root.Children).Children).Id;
        var oldComponentId = StateId(state, "anchor");
        client.ReloadWorld(client.SessionId);
        var liveRoot = Assert.Single(client.Root.Children);
        var liveChild = Assert.Single(liveRoot.Children);
        var liveComponent = Assert.Single(liveRoot.Components);
        var unrelatedRoot = client.AddSlotWithId(client.Root, initial.SlotId, "ManagedTool");
        var unrelatedChild = client.AddSlotWithId(liveRoot, oldChildId, "ChildTool");
        client.PrependComponent(unrelatedRoot, "Test.Target", new Dictionary<string, string> { ["Enabled"] = "false" }, oldComponentId);
        client.ResetWriteCounts();

        Assert.Equal(liveRoot.Id, await service.ResolveSlotSelectorAsync("$slot:root", state));
        Assert.Equal(liveComponent.Id, await service.ResolveComponentSelectorAsync("$component:anchor", state));
        await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, client.Writes);

        var trimmedManifest = JsonNode.Parse(RelocatableBindings)!.AsObject();
        trimmedManifest.Remove("children");
        var trimmed = ReloadDocument("relocatable-collision-trimmed", trimmedManifest.ToJsonString());
        File.WriteAllText(state, originalCheckpoint);
        var pruned = await service.ApplyAsync(trimmed, new ApplyOptions(state, Prune: true, ConfirmDeletes: true));

        Assert.Equal(1, pruned.SlotsDeleted);
        Assert.DoesNotContain(liveChild, liveRoot.Children);
        Assert.Contains(unrelatedChild, liveRoot.Children);
        Assert.Contains(unrelatedRoot, client.Root.Children);
    }

    [Fact]
    public async Task ReloadedRelocatableSlotWithoutEvidenceStopsBeforeCreatingAnother()
    {
        var document = ReloadDocument("missing-relocatable", RelocatableBindings);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "missing-relocatable.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ReloadWorld("different-connection");
        var child = Assert.Single(Assert.Single(client.Root.Children).Children);
        await client.DeleteSlotAsync(child.Id);
        client.ResetWriteCounts();
        var checkpoint = File.ReadAllText(state);

        await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document, new ApplyOptions(state)));

        Assert.Equal(0, client.Writes);
        Assert.Equal(checkpoint, File.ReadAllText(state));
    }

    [Fact]
    public async Task ReloadedRelocatablePruneRequiresDistinctComponentEvidence()
    {
        var manifest = JsonNode.Parse(RelocatableBindings)!;
        manifest["children"]![0]!["components"] = JsonNode.Parse("""
            [{"key":"first","type":"Test.Target"},{"key":"second","type":"Test.Target"}]
            """);
        var document = ReloadDocument("relocatable-two-components", manifest.ToJsonString());
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "relocatable-two-components.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var savedChildId = Assert.Single(Assert.Single(client.Root.Children).Children).Id;
        client.ReloadWorld(client.SessionId);
        var root = Assert.Single(client.Root.Children);
        await client.DeleteSlotAsync(Assert.Single(root.Children).Id);
        var unrelated = client.AddSlotWithId(root, savedChildId, "ChildTool");
        client.PrependComponent(unrelated, "Test.Target", new Dictionary<string, string>());
        manifest.AsObject().Remove("children");
        var trimmed = ReloadDocument("relocatable-two-components-trimmed", manifest.ToJsonString());
        client.ResetWriteCounts();

        var result = await service.ApplyAsync(trimmed, new ApplyOptions(state, Prune: true, ConfirmDeletes: true));

        Assert.Equal(0, result.SlotsDeleted);
        Assert.Same(unrelated, Assert.Single(root.Children));
        Assert.Equal(0, client.Writes);
    }

    [Theory]
    [InlineData("same-world")]
    [InlineData("another-reload")]
    [InlineData("no-discovery")]
    [InlineData("verified-originals")]
    public async Task PruneAfterReloadOnlyDeletesPreviouslyConfirmedTargets(string scenario)
    {
        const string original = """
            {"schemaVersion":"1","ownership":{"key":"prune-after-reload"},
             "slot":{"key":"root","name":"Managed","parent":"Root"},
             "components":[{"key":"old-component","type":"Test.Source"}],
             "children":[{"slot":{"key":"old-slot","name":"Shelf"}}]}
            """;
        var full = ReloadDocument("prune-full", original);
        var trimmed = ReloadDocument("prune-trimmed", """
            {"schemaVersion":"1","ownership":{"key":"prune-after-reload"},
             "slot":{"key":"root","name":"Managed","parent":"Root"}}
            """);
        var client = new FakeResoniteClient(full);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "prune-after-reload.state.json");
        await service.ApplyAsync(full, new ApplyOptions(state));
        client.ReloadWorld("reopened");
        if (scenario == "no-discovery") client.WorldSessionId = null;
        var root = Assert.Single(client.Root.Children);
        var keepOriginals = scenario == "verified-originals";
        if (!keepOriginals)
        {
            await client.DeleteSlotAsync(Assert.Single(root.Children).Id);
            await client.RemoveComponentAsync(Assert.Single(root.Components).Id);
        }

        // Record what was actually found in the reopened world before unrelated content appears.
        await service.ApplyAsync(trimmed, new ApplyOptions(state));
        if (!keepOriginals)
        {
            if (scenario == "another-reload") client.ReloadWorld("third-world");
            root = Assert.Single(client.Root.Children);
            await client.CreateSlotAsync(new SlotCreateRequest(root.Id, "Shelf"));
            client.PrependComponent(root, "Test.Source", new Dictionary<string, string>());
        }
        var child = Assert.Single(root.Children);
        var component = Assert.Single(root.Components);
        client.ResetWriteCounts();
        var checkpoint = File.ReadAllText(state);
        var plan = await service.PlanApplyAsync(trimmed, new ApplyOptions(state));
        Assert.Equal(checkpoint, File.ReadAllText(state));
        var result = await service.ApplyAsync(trimmed, new ApplyOptions(state, Prune: true, ConfirmDeletes: true));

        if (keepOriginals)
        {
            Assert.Equal(2, plan.Deletes);
            Assert.Equal(1, result.SlotsDeleted);
            Assert.Equal(1, result.ComponentsDeleted);
            Assert.Empty(root.Children);
            Assert.Empty(root.Components);
        }
        else
        {
            Assert.Equal(0, plan.Deletes);
            Assert.Equal(0, result.SlotsDeleted);
            Assert.Equal(0, result.ComponentsDeleted);
            Assert.Same(child, Assert.Single(root.Children));
            Assert.Same(component, Assert.Single(root.Components));
            Assert.Equal(0, client.Writes);
        }
    }

    [Fact]
    public async Task WorldSessionPruneKeepsUnresolvedBindingsOutOfInterruptedIndexRecovery()
    {
        var document = Document("prune-unresolved", """
            [{"key":"removed","type":"Test.Target","fields":{"Enabled":true}},
             {"key":"unresolved","type":"Test.Source"}]
            """);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "prune-unresolved.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ReloadWorld("reopened");
        var root = Assert.Single(client.Root.Children);
        var unresolved = root.Components.Single(component => component.Type == "Test.Source");
        await client.RemoveComponentAsync(unresolved.Id);
        var trimmed = Document("prune-unresolved", "[]");
        var result = await service.ApplyAsync(trimmed, new ApplyOptions(state, Prune: true, ConfirmDeletes: true));
        Assert.Equal(1, result.ComponentsDeleted);
        client.ResetWriteCounts();

        await service.ApplyAsync(trimmed, new ApplyOptions(state));

        Assert.Equal(0, client.Writes);
        Assert.Empty(root.Components);
    }

    [Fact]
    public async Task WorldSessionCheckpointDoesNotPromoteUnresolvedIds()
    {
        var (_, client, service, state) = await ApplySavedAssetWorldAsync("checkpoint-world-change");
        var oldComponent = StateId(state, "mesh-b");
        client.ReloadWorld("reopened");
        var savedRoot = Assert.Single(client.Root.Children);
        var removed = savedRoot.Children.Single(slot => slot.Name == "CrateB");
        await client.DeleteSlotAsync(removed.Id);
        client.PrependComponent(client.Root, "Test.AssetHolder", new Dictionary<string, string>(), oldComponent);
        var trimmed = ReloadDocument("checkpoint-world-trimmed", """
            {"schemaVersion":"1","ownership":{"key":"saved-assets"},"slot":{"key":"root","name":"SavedAssets","parent":"Root"},
             "assets":{"mesh":{"kind":"mesh","source":"crate.bin"}},"children":[
             {"slot":{"key":"crate-a","name":"CrateA"},"components":[{"key":"mesh-a","type":"Test.AssetHolder","fields":{"URL":"$asset:mesh"}}]}]}
            """);
        using var cancellation = new CancellationTokenSource();
        var error = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(trimmed,
            new ApplyOptions(state, Progress: progress => { if (progress.Stage == "assets") cancellation.Cancel(); }),
            cancellation.Token));

        Assert.Equal("APPLY_CANCELLED", error.Code);
        var saved = JsonNode.Parse(File.ReadAllText(state))!;
        Assert.Equal(client.WorldSessionId, saved["worldSessionId"]?.GetValue<string>());
        Assert.NotEqual(oldComponent, StateId(state, "mesh-b"));
        await Assert.ThrowsAsync<RLoopException>(() => service.ResolveComponentSelectorAsync("$component:mesh-b", state));
    }

    [Fact]
    public async Task UnknownWorldSessionDoesNotUseReplacementProviderAsTopologyEvidence()
    {
        var manifest = JsonNode.Parse("""
            {"schemaVersion":"1","ownership":{"key":"unknown-topology"},"slot":{"key":"root","name":"Owned"},
             "children":[
               {"slot":{"key":"provider-slot","name":"Provider"},"components":[{"key":"provider","type":"Test.Target"}]},
               {"slot":{"key":"consumer-slot","name":"Consumer"},"components":[
                 {"key":"consumer","type":"Test.Source","fields":{"Target":"$ref:provider"}}]}]}
            """)!;
        var full = ReloadDocument("unknown-topology", manifest.ToJsonString());
        var client = new FakeResoniteClient(full);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "unknown-topology.state.json");
        await service.ApplyAsync(full, new ApplyOptions(state));
        var root = Assert.Single(client.Root.Children);
        var provider = root.Children.Single(slot => slot.Name == "Provider");
        client.ReloadWorld(client.SessionId, provider.Id);
        client.WorldSessionId = null;
        root = Assert.Single(client.Root.Children);
        provider = root.Children.Single(slot => slot.Name == "Provider");
        await client.RemoveComponentAsync(Assert.Single(provider.Components).Id);
        var unrelatedProvider = client.PrependComponent(provider, "Test.Target", new Dictionary<string, string>());
        var consumerSlot = root.Children.Single(slot => slot.Name == "Consumer");
        client.PrependComponent(consumerSlot, "Test.Source",
            new Dictionary<string, string> { ["Target"] = unrelatedProvider.Id });
        manifest["children"]!.AsArray().RemoveAt(0);
        manifest["children"]![0]!["components"]![0]!["fields"]!["Target"] = "$slot:root";
        var trimmed = ReloadDocument("unknown-topology-trimmed", manifest.ToJsonString());
        client.ResetWriteCounts();
        var checkpoint = File.ReadAllText(state);

        var error = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(trimmed, new ApplyOptions(state)));

        Assert.Equal("STABLE_COMPONENT_AMBIGUOUS", error.Code);
        Assert.Equal(0, client.Writes);
        Assert.Equal(checkpoint, File.ReadAllText(state));
    }

    [Fact]
    public async Task WorldSessionRebindsReferenceChainWithUnresolvedIdsOnTheSameSlot()
    {
        var document = Document("unresolved-chain", """
            [{"key":"anchor","type":"Test.Target"},
             {"key":"relay","type":"Test.Source","fields":{"Target":"$ref:anchor"}},
             {"key":"consumer","type":"Test.Source","fields":{"Target":"$ref:relay"}}]
            """);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "unresolved-chain.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var relay = StateId(state, "relay");
        var consumer = StateId(state, "consumer");
        var saved = JsonNode.Parse(File.ReadAllText(state))!;
        foreach (var key in new[] { "relay", "consumer" })
        {
            saved["components"]![key]!["id"] = "";
            saved["components"]![key]!["componentIndex"] = null;
        }
        File.WriteAllText(state, saved.ToJsonString());
        client.WorldSessionId = "reopened";
        client.PrependComponent(Assert.Single(client.Root.Children), "Test.Source",
            new Dictionary<string, string> { ["Target"] = "Root" });
        client.ResetWriteCounts();

        await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(relay, StateId(state, "relay"));
        Assert.Equal(consumer, StateId(state, "consumer"));
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task UnavailableWorldSessionClearsOldIdentityWhileKeepingBindings()
    {
        var document = Document("unavailable", """[{"key":"target","type":"Test.Target","fields":{"Enabled":true}}]""");
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "unavailable.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var saved = JsonNode.Parse(File.ReadAllText(state))!;
        saved["worldSessionId"] = client.WorldSessionId;
        File.WriteAllText(state, saved.ToJsonString());
        var component = StateId(state, "target");
        client.WorldSessionLookup = _ => throw new RLoopException("RESONITE_DISCOVERY_UNAVAILABLE", "UDP failed", ExitCodes.OperationFailed);
        var previousReads = client.WorldSessionReads;
        client.ResetWriteCounts();

        await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(previousReads + 1, client.WorldSessionReads);
        Assert.Null(JsonNode.Parse(File.ReadAllText(state))!["worldSessionId"]);
        Assert.Equal(component, StateId(state, "target"));
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task WorldSessionCancellationStopsApplyBeforeWriting()
    {
        var document = Document("cancel-world-session", "[]");
        using var cancellation = new CancellationTokenSource();
        var client = new FakeResoniteClient(document)
        {
            WorldSessionLookup = _ =>
            {
                cancellation.Cancel();
                return Task.FromResult<string?>(null);
            }
        };
        var service = new WorldService(client);
        var state = Path.Combine(_root, "cancel-world-session.state.json");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ApplyAsync(document, new ApplyOptions(state), cancellation.Token));

        Assert.False(File.Exists(state));
        Assert.Equal(0, client.Writes);
    }

    private const string RelocatableChildWorld = """
        {"schemaVersion":"1","ownership":{"key":"relocatable-child"},
         "slot":{"key":"root","name":"ManagedTool","parent":"Root","runtimeRelocatable":true},
         "components":[{"key":"anchor","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}],
         "children":[{"slot":{"key":"child","name":"ChildTool","runtimeRelocatable":true},
          "components":[{"key":"child-anchor","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}]}]}
        """;

    private static string WithoutChildren(string manifest)
    {
        var node = JsonNode.Parse(manifest)!.AsObject();
        node.Remove("children");
        return node.ToJsonString();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PruneDoesNotUseUnconfirmedComponentCreationToDeleteAnotherComponent(bool reopened)
    {
        var document = Document("pending-prune", """[{"key":"anchor","type":"Test.Target","fields":{"Enabled":true}}]""");
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "pending-prune.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var extended = Document("pending-prune", """[{"key":"anchor","type":"Test.Target","fields":{"Enabled":true}},{"key":"extra","type":"Test.Source"}]""");
        client.ResetWriteCounts();
        client.FailOnWrite = 1;
        await Assert.ThrowsAsync<IOException>(() => service.ApplyAsync(extended, new ApplyOptions(state)));
        client.FailOnWrite = null;
        if (reopened) client.ReloadWorld("reopened");
        var root = Assert.Single(client.Root.Children);
        var unrelated = client.PrependComponent(root, "Test.Source", new Dictionary<string, string>());

        var result = await service.ApplyAsync(document, new ApplyOptions(state, Prune: true, ConfirmDeletes: true));

        Assert.Equal(0, result.ComponentsDeleted);
        Assert.Contains(unrelated, root.Components);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedRelocatableSlotBindingIsNotDeletedByItsSavedPath(bool newConnection)
    {
        var document = ReloadDocument("unconfirmed-child", RelocatableChildWorld);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "unconfirmed-child.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ReloadWorld("reopened");
        var root = Assert.Single(client.Root.Children);
        await client.DeleteSlotAsync(Assert.Single(root.Children).Id);
        var trimmed = ReloadDocument("unconfirmed-child-trimmed", WithoutChildren(RelocatableChildWorld));
        await service.ApplyAsync(trimmed, new ApplyOptions(state));
        var other = client.AddSlotWithId(root, "other-child", "ChildTool");
        client.PrependComponent(other, "Test.Target", new Dictionary<string, string> { ["Enabled"] = "false" });
        if (newConnection) client.SessionId = "another-connection";

        var plan = await service.PlanApplyAsync(trimmed, new ApplyOptions(state));
        var result = await service.ApplyAsync(trimmed, new ApplyOptions(state, Prune: true, ConfirmDeletes: true));

        Assert.DoesNotContain(plan.Operations, operation => operation is { Action: "delete", Kind: "slot" });
        Assert.Equal(0, result.SlotsDeleted);
        Assert.Contains(other, root.Children);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RelocatableChildCreationResumesWithoutWorldIdentity(bool lostResponse, bool unrelatedSameName)
    {
        var rootOnly = ReloadDocument("child-without-world", WithoutChildren(RelocatableChildWorld));
        var client = new FakeResoniteClient(rootOnly) { WorldSessionId = null };
        var service = new WorldService(client);
        var state = Path.Combine(_root, "child-without-world.state.json");
        await service.ApplyAsync(rootOnly, new ApplyOptions(state));
        var managed = Assert.Single(client.Root.Children);
        if (unrelatedSameName) await client.CreateSlotAsync(new SlotCreateRequest(client.Root.Id, "ChildTool"));
        var full = ReloadDocument("child-without-world-full", RelocatableChildWorld);
        client.ResetWriteCounts();
        if (lostResponse) client.LoseResponseOnWrite = 1; else client.FailOnWrite = 1;
        await Assert.ThrowsAsync<IOException>(() => service.ApplyAsync(full, new ApplyOptions(state)));
        client.LoseResponseOnWrite = null;
        client.FailOnWrite = null;
        client.SessionId = "reconnected";

        await service.ApplyAsync(full, new ApplyOptions(state));

        Assert.Single(managed.Children);
    }

    [Fact]
    public async Task LegacyComponentCreationWithUnverifiedIndexResumes()
    {
        var document = ReloadDocument("legacy-unverified-index", RelocatableBindings);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "legacy-unverified-index.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var checkpoint = JsonNode.Parse(File.ReadAllText(state))!.AsObject();
        checkpoint.Remove("worldSessionId");
        checkpoint["components"]!.AsObject()["extra"] = JsonNode.Parse("""{"id":"","slotKey":"root","type":"Test.Source","typeOrdinal":0,"componentIndex":-1}""");
        File.WriteAllText(state, checkpoint.ToJsonString());
        var manifest = JsonNode.Parse(RelocatableBindings)!;
        manifest["components"]!.AsArray().Add(JsonNode.Parse("""{"key":"extra","type":"Test.Source"}"""));
        var extended = ReloadDocument("legacy-unverified-index-extended", manifest.ToJsonString());
        client.SessionId = "reconnected";
        client.ResetWriteCounts();

        var resumed = await service.ApplyAsync(extended, new ApplyOptions(state));

        Assert.Equal(1, resumed.ComponentsAdded);
        Assert.Single(Assert.Single(client.Root.Children).Components, component => component.Type == "Test.Source");
    }

    private static int CountSlotsNamed(FakeResoniteClient.FakeSlot slot, string name) =>
        (slot.Name == name ? 1 : 0) + slot.Children.Sum(child => CountSlotsNamed(child, name));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RelocatableRootWithoutEvidenceIsNotRecreatedWhileMoved(bool lostTagResponse, bool moved)
    {
        var document = ReloadDocument("root-without-evidence", WithoutChildren(RelocatableChildWorld));
        var client = new FakeResoniteClient(document);
        if (lostTagResponse) client.LoseResponseOnWrite = 2; else client.LoseNextSlotCreateResponse = true;
        var service = new WorldService(client);
        var state = Path.Combine(_root, "root-without-evidence.state.json");
        await Assert.ThrowsAnyAsync<Exception>(() => service.ApplyAsync(document, new ApplyOptions(state)));
        client.LoseResponseOnWrite = null;
        var item = Assert.Single(client.Root.Children);
        if (moved)
        {
            var holder = await client.CreateSlotAsync(new SlotCreateRequest(client.Root.Id, "Holder"));
            await client.UpdateSlotAsync(new SlotUpdateRequest(item.Id, ParentId: holder));
        }
        client.WorldSessionId = null;
        client.SessionId = "reconnected";
        client.ResetWriteCounts();

        if (moved)
        {
            await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document, new ApplyOptions(state)));
            Assert.Equal(0, client.Writes);
        }
        else
            await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(1, CountSlotsNamed(client.Root, "ManagedTool"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StableSelectorDoesNotResolveUnconfirmedComponentCreation(bool legacyCheckpoint)
    {
        var document = Document("pending-selector", """[{"key":"anchor","type":"Test.Target","fields":{"Enabled":true}}]""");
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "pending-selector.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        if (legacyCheckpoint)
        {
            var checkpoint = JsonNode.Parse(File.ReadAllText(state))!.AsObject();
            checkpoint.Remove("worldSessionId");
            checkpoint["components"]!.AsObject()["extra"] = JsonNode.Parse("""{"id":"","slotKey":"root","type":"Test.Source","typeOrdinal":0,"componentIndex":-1}""");
            File.WriteAllText(state, checkpoint.ToJsonString());
            await service.ApplyAsync(document, new ApplyOptions(state));
        }
        else
        {
            var extended = Document("pending-selector", """[{"key":"anchor","type":"Test.Target","fields":{"Enabled":true}},{"key":"extra","type":"Test.Source"}]""");
            client.ResetWriteCounts();
            client.FailOnWrite = 1;
            await Assert.ThrowsAsync<IOException>(() => service.ApplyAsync(extended, new ApplyOptions(state)));
            client.FailOnWrite = null;
        }
        client.PrependComponent(Assert.Single(client.Root.Children), "Test.Source", new Dictionary<string, string>());

        var error = await Assert.ThrowsAsync<RLoopException>(() => service.ResolveComponentSelectorAsync("$component:extra", state));

        Assert.Equal("STABLE_COMPONENT_AMBIGUOUS", error.Code);
    }
}
