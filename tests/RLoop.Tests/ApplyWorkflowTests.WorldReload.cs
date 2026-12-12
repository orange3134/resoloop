using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RLoop.Core;

namespace RLoop.Tests;

public sealed partial class ApplyWorkflowTests
{
    private const string ReloadedWorld = """
        {"schemaVersion":"1","ownership":{"key":"reload"},"slot":{"key":"root","name":"OwnedWorld","parent":"Root"},
         "components":[{"key":"renderer","type":"Test.Source","fields":{"Target":"$ref:foundation-target"}}],
         "children":[{"slot":{"key":"terrain","name":"Terrain"},
           "children":[{"slot":{"key":"foundation","name":"foundation"},
             "components":[{"key":"foundation-target","type":"Test.Target","fields":{"Enabled":true}}]}]}]}
        """;

    [Fact]
    public async Task TextInputReloadReusesTheInputAndItsConsumerAndRefreshesTheCheckpoint()
    {
        var (client, service, document, state) = await PrepareTextInputReloadAsync();
        var root = Assert.Single(client.Root.Children);
        var slot = root.Children.Single(child => child.Name == "Input");
        var input = slot.Components.Single(component => component.Type == "Test.Input");
        var editor = slot.Components.Single(component => component.Type == "Test.Editor");
        var text = Assert.Single(Assert.Single(slot.Children).Components);
        var consumer = root.Components.Single(component => component.Type == "Test.Consumer");
        client.PrependComponent(root, consumer.Type, new Dictionary<string, string> { ["Target"] = editor.Id });
        var checkpoint = File.ReadAllBytes(state);
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));

        Assert.Empty(plan.Changes);
        Assert.Equal(checkpoint, File.ReadAllBytes(state));
        Assert.Equal(0, client.Writes);

        var result = await service.ApplyAsync(document, new ApplyOptions(state));
        var saved = ApplyStateStore.Load(state, "text-input-reload");
        Assert.Equal(0, result.ComponentsAdded);
        Assert.Equal(input.Id, saved.Components["input"].Id);
        Assert.Equal(consumer.Id, saved.Components["consumer"].Id);
        Assert.Equal(editor.Id, input.Members["Target"].TargetId);
        Assert.Equal(text.Id, editor.Members["Target"].TargetId);
        Assert.False(text.Members["Enabled"].Value!.GetValue<bool>());
        Assert.Equal("$component:editor", Assert.Single(saved.Components["input"].ReferenceSelectors!).Value);
        Assert.Equal(input.Id, (await service.ResolveStableReferenceAsync(state, "$component:input")).Id);
        await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, client.Writes);
    }

    [Theory]
    [InlineData("unresolved")]
    [InlineData("mismatch")]
    [InlineData("index")]
    [InlineData("ordinal")]
    public async Task TextInputReloadRejectsInsufficientEvidenceBeforeMakingChanges(string scenario)
    {
        var (client, service, document, state) = await PrepareTextInputReloadAsync();
        var slot = Assert.Single(client.Root.Children).Children.Single(child => child.Name == "Input");
        var input = slot.Components.Single(component => component.Type == "Test.Input");
        var editor = slot.Components.Single(component => component.Type == "Test.Editor");
        if (scenario == "unresolved")
            editor.Members["Target"] = editor.Members["Target"] with { TargetId = null };
        else if (scenario == "mismatch")
            input.Members["Target"] = input.Members["Target"] with { TargetId = Assert.Single(slot.Children).Id };
        else
        {
            client.PrependComponent(slot, input.Type, new Dictionary<string, string> { ["Target"] = editor.Id });
            if (scenario == "ordinal")
            {
                var saved = JsonNode.Parse(File.ReadAllText(state))!;
                var component = saved["components"]!["input"]!.AsObject();
                component.Remove("componentIndex");
                component.Remove("memberNames");
                component.Remove("identityValues");
                File.WriteAllText(state, saved.ToJsonString());
            }
        }
        var checkpoint = File.ReadAllBytes(state);
        client.ResetWriteCounts();

        var diffError = await Assert.ThrowsAsync<RLoopException>(() => service.PlanApplyAsync(document, new ApplyOptions(state)));
        var applyError = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document, new ApplyOptions(state)));

        Assert.Equal("STABLE_COMPONENT_AMBIGUOUS", diffError.Code);
        Assert.Equal("STABLE_COMPONENT_AMBIGUOUS", applyError.Code);
        Assert.Equal(0, client.Writes);
        Assert.Equal(checkpoint, File.ReadAllBytes(state));
    }

    [Fact]
    public async Task TextInputReloadDoesNotChooseByIndexWhenAReferenceCycleRevisitsTheInput()
    {
        var (client, service, document, state) = await PrepareTextInputReloadAsync(circular: true);
        var slot = Assert.Single(client.Root.Children).Children.Single(child => child.Name == "Input");
        var input = slot.Components.Single(component => component.Type == "Test.Input");
        var editor = slot.Components.Single(component => component.Type == "Test.Editor");
        var decoyInput = client.PrependComponent(slot, input.Type, new Dictionary<string, string> { ["Mesh"] = "" });
        var decoyEditor = client.PrependComponent(slot, editor.Type, new Dictionary<string, string>
        {
            ["Target"] = editor.Members["Target"].TargetId!,
            ["Mesh"] = decoyInput.Id,
        });
        await client.SetComponentMemberAsync(decoyInput.Id, "Target", decoyEditor.Id);
        var checkpoint = File.ReadAllBytes(state);
        client.ResetWriteCounts();

        var diffError = await Assert.ThrowsAsync<RLoopException>(() => service.PlanApplyAsync(document, new ApplyOptions(state)));
        var applyError = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document, new ApplyOptions(state)));

        Assert.Equal("STABLE_COMPONENT_AMBIGUOUS", diffError.Code);
        Assert.Equal("STABLE_COMPONENT_AMBIGUOUS", applyError.Code);
        Assert.Equal(0, client.Writes);
        Assert.Equal(checkpoint, File.ReadAllBytes(state));
    }

    [Fact]
    public async Task TextInputReloadUsesTheSavedReferenceBeforeApplyingAChangedTarget()
    {
        var (client, service, document, state) = await PrepareTextInputReloadAsync();
        var root = Assert.Single(client.Root.Children);
        var slot = root.Children.Single(child => child.Name == "Input");
        var input = slot.Components.Single(component => component.Type == "Test.Input");
        var otherEditor = Assert.Single(root.Children.Single(child => child.Name == "Other").Components);
        client.PrependComponent(slot, input.Type, new Dictionary<string, string> { ["Target"] = otherEditor.Id });
        var declaration = document.Children!.Single(child => child.Slot.Key == "control");
        var updatedInputFields = new Dictionary<string, JsonElement>
            { ["Target"] = JsonSerializer.SerializeToElement("$component:other-editor") };
        var updatedControl = declaration with
        {
            Components = declaration.Components!.Select(component => component.Key == "input"
                ? component with { Fields = updatedInputFields }
                : component).ToArray()
        };
        var updated = document with
        {
            Children = document.Children!.Select(child => child == declaration ? updatedControl : child).ToArray()
        };

        var result = await service.ApplyAsync(updated, new ApplyOptions(state));

        Assert.Equal(0, result.ComponentsAdded);
        Assert.Equal(otherEditor.Id, input.Members["Target"].TargetId);
        Assert.Equal(input.Id, ApplyStateStore.Load(state, "text-input-reload").Components["input"].Id);
    }

    [Fact]
    public async Task TextInputReloadPreservesThePruneEvidenceForARemovedKey()
    {
        var (client, service, document, state) = await PrepareTextInputReloadAsync();
        var trimmed = document with
        {
            Components = [],
            Children = document.Children!.Select(child => child.Slot.Key == "control"
                ? child with { Components = child.Components!.Where(component => component.Key != "input").ToArray() }
                : child).ToArray()
        };

        var plan = await service.PlanApplyAsync(trimmed, new ApplyOptions(state, Prune: true));

        Assert.DoesNotContain(plan.Operations, operation => operation.Key == "input" && operation.Action == "delete");
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task TextInputReloadStillCreatesAnActuallyMissingInput()
    {
        var (client, service, document, state) = await PrepareTextInputReloadAsync();
        var slot = Assert.Single(client.Root.Children).Children.Single(child => child.Name == "Input");
        await client.RemoveComponentAsync(slot.Components.Single(component => component.Type == "Test.Input").Id);
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));

        Assert.Contains(plan.Operations, operation => operation.Key == "input" && operation.Action == "create");
        Assert.Equal(0, client.Writes);
    }

    private async Task<(FakeResoniteClient Client, WorldService Service, ApplyDocument Updated, string State)>
        PrepareTextInputReloadAsync(bool circular = false)
    {
        // Target and Mesh are reference members in the fake. The input has two saved dependencies,
        // like TextField.Editor and TextField.__text, and the consumer refers to the input itself.
        const string old = """
            {"schemaVersion":"1","ownership":{"key":"text-input-reload"},"slot":{"key":"root","name":"OwnedUI","parent":"Root"},
             "components":[{"key":"consumer","type":"Test.Consumer","fields":{"Target":"$component:input"}}],
             "children":[
               {"slot":{"key":"control","name":"Input"},
                "components":[
                  {"key":"editor","type":"Test.Editor","fields":{"Target":"$component:text"}},
                  {"key":"input","type":"Test.Input","fields":{"Target":"$component:editor","Mesh":"$component:text"}}],
                "children":[{"slot":{"key":"label","name":"Text"},
                  "components":[{"key":"text","type":"Test.Target","initialFields":{"Enabled":true}}]}]},
               {"slot":{"key":"other","name":"Other"},
                "components":[{"key":"other-editor","type":"Test.Editor","fields":{"Target":"$component:text"}}]}]}
            """;
        var originalManifest = circular
            ? old.Replace("\"key\":\"editor\",\"type\":\"Test.Editor\",\"fields\":{\"Target\":\"$component:text\"}",
                "\"key\":\"editor\",\"type\":\"Test.Editor\",\"fields\":{\"Target\":\"$component:text\",\"Mesh\":\"$component:input\"}",
                StringComparison.Ordinal)
            : old;
        var original = ReloadDocument("text-input-old", originalManifest);
        var updated = ReloadDocument("text-input-updated", originalManifest.Replace(",\"Mesh\":\"$component:text\"", "", StringComparison.Ordinal));
        var client = new FakeResoniteClient(original);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "text-input-reload.state.json");
        await service.ApplyAsync(original, new ApplyOptions(state));
        var originalSlot = Assert.Single(client.Root.Children).Children.Single(child => child.Name == "Input");
        var originalInput = originalSlot.Components.Single(component => component.Type == "Test.Input");
        await client.SetComponentMemberAsync(Assert.Single(Assert.Single(originalSlot.Children).Components).Id, "Enabled", "false");
        client.ReloadWorld("reopened-text-input");
        var currentSlot = Assert.Single(client.Root.Children).Children.Single(child => child.Name == "Input");
        var currentInput = currentSlot.Components.Single(component => component.Type == "Test.Input");
        Assert.NotEqual(originalInput.Id, currentInput.Id);
        currentInput.Members["Mesh"] = currentInput.Members["Mesh"] with { TargetId = null };
        client.ResetWriteCounts();
        return (client, service, updated, state);
    }

    [Fact]
    public async Task CrossSlotReferencesResolveAfterWorldReloadWithoutMutation()
    {
        var document = ReloadDocument("reload", ReloadedWorld);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "reload.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var oldFoundationId = client.Root.Children.Single().Children.Single().Children.Single().Id;
        client.ReloadWorld("session-reloaded");
        client.ResetWriteCounts();
        var stateHash = SHA256.HashData(File.ReadAllBytes(state));

        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(stateHash, SHA256.HashData(File.ReadAllBytes(state)));
        Assert.Equal(0, client.Writes);
        Assert.NotEqual(oldFoundationId, client.Root.Children.Single().Children.Single().Children.Single().Id);
        Assert.Equal(0, plan.Creates);
        Assert.Equal(0, plan.Deletes);
        Assert.Empty(plan.Changes);

        var applied = await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, applied.SlotsCreated);
        Assert.Equal(0, applied.ComponentsAdded);
        Assert.Equal(0, applied.ComponentsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task NoChangeApplyAfterWorldReloadSavesTheNewSession()
    {
        var document = ReloadDocument("reload-save", ReloadedWorld);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "reload-save.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ReloadWorld("session-reloaded");
        client.ResetWriteCounts();

        await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(0, client.Writes);
        var saved = ApplyStateStore.Load(state, "reload");
        Assert.Equal("session-reloaded", saved.SessionId);
        var foundation = client.Root.Children.Single().Children.Single().Children.Single();
        Assert.Equal(foundation.Id, saved.Slots["foundation"].Id);
    }

    [Fact]
    public async Task PruneAfterWorldReloadPlansTheStaleSlotOnce()
    {
        var document = ReloadDocument("reload-prune", ReloadedWorld);
        var trimmed = ReloadDocument("reload-prune-trimmed", """
            {"schemaVersion":"1","ownership":{"key":"reload"},"slot":{"key":"root","name":"OwnedWorld","parent":"Root"},
             "children":[{"slot":{"key":"terrain","name":"Terrain"}}]}
            """);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "reload-prune.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ReloadWorld("session-reloaded");
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(trimmed, new ApplyOptions(state, Prune: true));

        var deletedSlot = Assert.Single(plan.Operations, operation => operation.Action == "delete" && operation.Kind == "slot");
        Assert.Equal("foundation", deletedSlot.Key);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task DistinctSlotsOnTheSameManagedPathStayAmbiguousAfterWorldReload()
    {
        var document = ReloadDocument("reload-ambiguous", ReloadedWorld);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "reload-ambiguous.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ReloadWorld("session-reloaded");
        var terrain = client.Root.Children.Single().Children.Single();
        await client.CreateSlotAsync(new SlotCreateRequest(terrain.Id, "foundation"));
        client.ResetWriteCounts();

        var error = await Assert.ThrowsAsync<RLoopException>(() => service.PlanApplyAsync(document, new ApplyOptions(state)));

        Assert.Equal("APPLY_TARGET_AMBIGUOUS", error.Code);
        var ids = Assert.IsAssignableFrom<IEnumerable<string>>(error.Context!["ids"]).ToArray();
        Assert.Equal(2, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(0, client.Writes);
    }

    [Theory]
    [InlineData("same-session")]
    [InlineData("new-session")]
    [InlineData("world-reload")]
    public async Task RelocatableRootMovedDeeperInsideTheParentKeepsItsDescendants(string reconnect)
    {
        var (service, client, state) = await ApplyAndMoveRelocatableToolAsync("relocatable-deeper-" + reconnect, reconnect);
        // A new name declares a new path, so the plan relocates the item instead of stopping at APPLY_RUNTIME_RELOCATABLE_ACTIVE.
        var renamed = ReloadDocument("relocatable-deeper-" + reconnect + "-renamed", RelocatableTool("RenamedTool"));

        var plan = await service.PlanApplyAsync(renamed, new ApplyOptions(state));

        Assert.Equal(0, plan.Creates);
        Assert.Contains(plan.Operations, operation => operation.Action == "relocate" && operation.Kind == "slot" && operation.Key == "root");
        Assert.Contains(plan.Operations, operation => operation.Action == "no-op" && operation.Kind == "slot" && operation.Key == "tip");
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task PruneAfterWorldReloadDeletesTheDescendantOfARelocatableRootMovedDeeper()
    {
        var (service, client, state) = await ApplyAndMoveRelocatableToolAsync("relocatable-deeper-prune", "world-reload");
        var trimmed = ReloadDocument("relocatable-deeper-prune-trimmed", """
            {"schemaVersion":"1","ownership":{"key":"relocatable"},"slot":{"key":"root","name":"RenamedTool","parent":"Root","runtimeRelocatable":true},
             "components":[{"key":"identity","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}],
             "children":[{"slot":{"key":"grip","name":"Grip"}}]}
            """);

        var plan = await service.PlanApplyAsync(trimmed, new ApplyOptions(state, Prune: true));

        var deletedSlot = Assert.Single(plan.Operations, operation => operation.Action == "delete" && operation.Kind == "slot");
        Assert.Equal("tip", deletedSlot.Key);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task RelocatableRootConvergesAfterWorldReloadWithoutMove()
    {
        var document = ReloadDocument("relocatable-stay", RelocatableTool("ManagedTool"));
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "relocatable-stay.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ReloadWorld("session-reloaded");
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(0, plan.Creates);
        Assert.Equal(0, plan.Deletes);
        Assert.Empty(plan.Changes);
        var applied = await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, applied.SlotsCreated);
        Assert.Equal(0, applied.ComponentsAdded);
        Assert.Equal(0, applied.ComponentsUpdated);
        Assert.Equal(0, client.Writes);
    }

    private static string ReferenceListIdentityWorld(string materials = """["$ref:m1","$ref:m2"]""") => $$$"""
        {"schemaVersion":"1","ownership":{"key":"reference-list-identity"},"slot":{"key":"root","name":"Party","parent":"Root"},
         "children":[
           {"slot":{"key":"materials","name":"Materials"},"components":[
             {"key":"m1","type":"Test.Material","fields":{"Enabled":true}},
             {"key":"m2","type":"Test.Material","fields":{"Enabled":true}}]},
           {"slot":{"key":"state","name":"State"},"components":[
             {"key":"renderer","type":"Test.Renderer","fields":{"Materials":{{{materials}}}},"identityFields":["Materials"]}]}]}
        """;

    [Theory]
    [InlineData("all-set", """["$ref:m1","$ref:m2"]""")]
    [InlineData("with-null", """["$ref:m1",null]""")]
    public async Task AReferenceListIdentityFieldIsNotRecordedAsSessionIds(string name, string materials)
    {
        var document = ReloadDocument("reference-list-identity-" + name, ReferenceListIdentityWorld(materials));
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "reference-list-identity-" + name + ".state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));

        var identity = JsonNode.Parse(File.ReadAllText(state))!["components"]!["renderer"]!["identityValues"];
        Assert.True(identity is null || identity.AsObject()["Materials"] is null);

        client.ReloadWorld("session-reloaded");
        client.ResetWriteCounts();
        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(0, plan.Creates);
        Assert.Empty(plan.Changes);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task AnOlderCheckpointWithReferenceListIdsStillBindsAfterAWorldReload()
    {
        var document = ReloadDocument("reference-list-legacy", ReferenceListIdentityWorld());
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "reference-list-legacy.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        // Earlier versions saved the list's target IDs as identity evidence.
        var checkpoint = JsonNode.Parse(File.ReadAllText(state))!;
        checkpoint["components"]!["renderer"]!["identityValues"] = new JsonObject { ["Materials"] = "[\"Reso_old1\",\"Reso_old2\"]" };
        File.WriteAllText(state, checkpoint.ToJsonString());
        client.ReloadWorld("session-reloaded");
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(0, plan.Creates);
        Assert.Empty(plan.Changes);
        Assert.Equal(0, client.Writes);
    }

    private static string RelocatableTool(string name) => $$$"""
        {"schemaVersion":"1","ownership":{"key":"relocatable"},"slot":{"key":"root","name":"{{{name}}}","parent":"Root","runtimeRelocatable":true},
         "components":[{"key":"identity","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}],
         "children":[{"slot":{"key":"grip","name":"Grip"},
           "children":[{"slot":{"key":"tip","name":"Tip"},
             "components":[{"key":"tip-target","type":"Test.Target","fields":{"Enabled":true}}]}]}]}
        """;

    private async Task<(WorldService Service, FakeResoniteClient Client, string State)> ApplyAndMoveRelocatableToolAsync(
        string name, string reconnect)
    {
        var document = ReloadDocument(name, RelocatableTool("ManagedTool"));
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, name + ".state.json");
        var applied = await service.ApplyAsync(document, new ApplyOptions(state));
        // Root/Shelf/ManagedTool stays inside the parent snapshot, but Tip falls below the depth that snapshot reads.
        var shelf = await client.CreateSlotAsync(new SlotCreateRequest("Root", "Shelf"));
        await client.UpdateSlotAsync(new SlotUpdateRequest(applied.SlotId, ParentId: shelf));
        if (reconnect == "world-reload") client.ReloadWorld("session-reloaded");
        else if (reconnect == "new-session") client.SessionId = "session-2";
        client.ResetWriteCounts();
        return (service, client, state);
    }

    private ApplyDocument ReloadDocument(string name, string json)
    {
        var path = Path.Combine(_root, name + ".json");
        File.WriteAllText(path, json);
        return ApplyDocument.Load(path);
    }
}
