using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using RLoop.Core;

namespace RLoop.Tests;

public sealed partial class ApplyWorkflowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "resoloop-workflow-" + Guid.NewGuid().ToString("N"));

    public ApplyWorkflowTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task OfflineValidationAcceptsForwardReferencesAndRejectsUnknownKeys()
    {
        var valid = Document("forward", """
            [
              { "key": "source", "type": "Test.Source", "fields": { "Target": "$ref:target" } },
              { "key": "target", "type": "Test.Target", "fields": { "Enabled": true } }
            ]
            """);
        var result = await ApplyDocumentValidator.ValidateAsync(valid);
        Assert.True(result.Valid);
        Assert.Equal(1, result.References);

        var invalid = Document("invalid", """
            [{ "key": "source", "type": "Test.Source", "fields": { "Target": "$ref:missing" } }]
            """);
        var invalidResult = await ApplyDocumentValidator.ValidateAsync(invalid);
        Assert.False(invalidResult.Valid);
        Assert.Contains(invalidResult.Issues, x => x.Code == "APPLY_REFERENCE_NOT_FOUND");
    }

    [Fact]
    public async Task ApplyResolvesForwardReferenceAndSecondRunHasNoWrites()
    {
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        var document = Document("forward", """
            [
              { "key": "source", "type": "Test.Source", "fields": { "Target": "$ref:target" } },
              { "key": "target", "type": "Test.Target", "fields": { "Enabled": true } }
            ]
            """);
        var state = Path.Combine(_root, "forward.state.json");

        var first = await service.ApplyAsync(document, new ApplyOptions(state, Profile: true));
        Assert.Equal(1, first.SlotsCreated);
        Assert.Equal(2, first.ComponentsAdded);
        Assert.True(File.Exists(state));
        Assert.Equal(1, client.BatchUpdates);
        Assert.NotNull(first.Profile);

        client.ResetWriteCounts();
        var second = await service.ApplyAsync(document, new ApplyOptions(state, Profile: true));
        Assert.Equal(0, second.SlotsCreated);
        Assert.Equal(0, second.SlotsUpdated);
        Assert.Equal(0, second.ComponentsAdded);
        Assert.Equal(0, second.ComponentsUpdated);
        Assert.Equal(1, second.SlotsUnchanged);
        Assert.Equal(2, second.ComponentsUnchanged);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task ApplyTagsGeneratedRootAndPortableItemRootsWithoutDuplicates()
    {
        var path = Path.Combine(_root, "generated-content.json");
        File.WriteAllText(path, """
            {
              "schemaVersion":"1", "ownership":{"key":"generated-content"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{
                "key":"declared-ai", "type":"FrooxEngine.AI_GeneratedContent",
                "fields":{"Source":"old source"}
              }],
              "children":[
                {
                  "slot":{"key":"item","name":"Item"},
                  "components":[{"key":"grab","type":"FrooxEngine.Grabbable","fields":{}}]
                },
                {
                  "slot":{"key":"equipped","name":"Equipped","runtimeRelocatable":true},
                  "components":[{"key":"identity","type":"Test.Target","fields":{"Enabled":true}}]
                },
                { "slot":{"key":"plain","name":"Plain"}, "components":[] }
              ]
            }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        const string source = "[resoloop 0.1.0-preview.5]";
        var service = new WorldService(client, source);
        var state = Path.Combine(_root, "generated-content.state.json");

        var validation = await service.ValidateApplyAsync(document, true);
        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));
        await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.True(validation.Valid);
        Assert.Equal(3, plan.Operations.Count(operation =>
            operation.Type == GeneratedContentMetadata.ComponentType && operation.Action == "create"));
        AssertGeneratedContent(client.Root.Children.Single(slot => slot.Name == "Managed"), source);
        var root = client.Root.Children.Single(slot => slot.Name == "Managed");
        AssertGeneratedContent(root.Children.Single(slot => slot.Name == "Item"), source);
        AssertGeneratedContent(root.Children.Single(slot => slot.Name == "Equipped"), source);
        Assert.DoesNotContain(root.Children.Single(slot => slot.Name == "Plain").Components,
            component => component.Type == GeneratedContentMetadata.ComponentType);

        client.ResetWriteCounts();
        var converged = await service.PlanApplyAsync(document, new ApplyOptions(state));
        await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.DoesNotContain(converged.Changes, operation =>
            operation.Type == GeneratedContentMetadata.ComponentType);
        Assert.Equal(0, client.Writes);

        static void AssertGeneratedContent(FakeResoniteClient.FakeSlot slot, string expectedSource)
        {
            var marker = Assert.Single(slot.Components, component =>
                component.Type == GeneratedContentMetadata.ComponentType);
            Assert.Equal(expectedSource, marker.Members[GeneratedContentMetadata.SourceMember].Value!.GetValue<string>());
        }
    }

    [Fact]
    public async Task EnsureGeneratedContentTagIsIdempotentForPrimitiveSlotCreation()
    {
        var client = new FakeResoniteClient();
        const string source = "[resoloop 0.1.0-preview.5]";
        var service = new WorldService(client, source);
        var slotId = await client.CreateSlotAsync(new SlotCreateRequest("Root", "Primitive"));

        var first = await service.EnsureGeneratedContentTagAsync(slotId);
        client.ResetWriteCounts();
        var second = await service.EnsureGeneratedContentTagAsync(slotId);

        Assert.Equal(first, second);
        Assert.Equal(0, client.Writes);
        var slot = Assert.Single(client.Root.Children);
        var marker = Assert.Single(slot.Components);
        Assert.Equal(GeneratedContentMetadata.ComponentType, marker.Type);
        Assert.Equal(source, marker.Members[GeneratedContentMetadata.SourceMember].Value!.GetValue<string>());
    }

    [Fact]
    public async Task RuntimeRelocatableItemCanBeResolvedAfterMoveButApplyStopsBeforeMutation()
    {
        var path = Path.Combine(_root, "runtime-relocatable.json");
        File.WriteAllText(path, """
            {
              "schemaVersion":"1", "ownership":{"key":"runtime-relocatable"},
              "slot":{"key":"root","name":"ManagedTool","parent":"Root","runtimeRelocatable":true},
              "components":[{"key":"identity","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}]
            }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "runtime-relocatable.state.json");
        var first = await service.ApplyAsync(document, new ApplyOptions(state));
        var hand = await client.CreateSlotAsync(new SlotCreateRequest("Root", "UserHand"));
        await client.UpdateSlotAsync(new SlotUpdateRequest(first.SlotId, ParentId: hand));
        await client.CreateSlotAsync(new SlotCreateRequest("Root", "ManagedTool"));
        client.SessionId = "session-2";
        client.ResetWriteCounts();

        var resolved = await service.ResolveStableReferenceAsync(state, "$slot:root");
        var error = await Assert.ThrowsAsync<RLoopException>(() => service.PlanApplyAsync(document, new ApplyOptions(state)));

        Assert.Equal(first.SlotId, resolved.Id);
        Assert.Equal("APPLY_RUNTIME_RELOCATABLE_ACTIVE", error.Code);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task InitialFieldsAreAppliedOnlyWhenComponentIsCreated()
    {
        var path = Path.Combine(_root, "initial-fields.json");
        File.WriteAllText(path, """
            {
              "schemaVersion":"1", "ownership":{"key":"initial-fields"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"state","type":"Test.Target","fields":{"Enabled":true},"initialFields":{"Count":0}}]
            }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "initial-fields.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var component = Assert.Single(Assert.Single(client.Root.Children).Components);
        await client.SetComponentMemberAsync(component.Id, "Count", "5");
        client.ResetWriteCounts();

        var second = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(0, client.Writes);
        Assert.Equal(5, component.Members["Count"].Value!.GetValue<int>());
    }

    [Fact]
    public async Task FixedCameraFixtureConvergesWithoutSecondApplyWrites()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "real-world", "camera", "fixed.apply.json");
        var document = ApplyDocument.Load(fixture);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "camera-fixture.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ResetWriteCounts();

        var second = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(0, second.SlotsCreated);
        Assert.Equal(0, second.SlotsUpdated);
        Assert.Equal(0, second.ComponentsAdded);
        Assert.Equal(0, second.ComponentsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task FixedTeleporterFixtureIsPortableAndConvergesWithoutSecondApplyWrites()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "real-world", "teleporter", "fixed.apply.json");
        var document = ApplyDocument.Load(fixture);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "teleporter-fixture.state.json");
        var first = await service.ApplyAsync(document, new ApplyOptions(state));
        client.ResetWriteCounts();

        var second = await service.ApplyAsync(document, new ApplyOptions(state));
        var audit = await service.AuditItemAsync(first.SlotId, strict: true);

        Assert.True(audit.Portable);
        Assert.Equal(0, second.SlotsCreated);
        Assert.Equal(0, second.SlotsUpdated);
        Assert.Equal(0, second.ComponentsAdded);
        Assert.Equal(0, second.ComponentsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task TestSupportsComponentExistenceAndFilteredChildCount()
    {
        var path = Path.Combine(_root, "existence-tests.json");
        File.WriteAllText(path, """
            {
              "schemaVersion":"1", "ownership":{"key":"existence-tests"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"target","type":"Test.Target","fields":{"Enabled":true}}],
              "children":[{"slot":{"key":"output","name":"Output"},"children":[
                {"slot":{"key":"generated","name":"Image"},"components":[{"key":"metadata","type":"Test.Metadata","fields":{}}]}
              ]}],
              "tests":[{"name":"structure","assertions":[
                {"target":"$component:target","exists":true},
                {"kind":"child-count","target":"$slot:output","name":"Image","componentType":"Test.Metadata","count":1}
              ]}]
            }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "existence-tests.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));

        var report = await service.TestAsync(document, new ApplyOptions(state));

        Assert.True(report.Passed);
        Assert.All(Assert.Single(report.Tests).Assertions, assertion => Assert.True(assertion.Passed));
    }

    [Fact]
    public async Task TupleCompatibilityStringConvergesAgainstRuntimeObject()
    {
        var path = Path.Combine(_root, "tuple-convergence.json");
        File.WriteAllText(path, """
            {
              "schemaVersion":"1", "ownership":{"key":"tuple-convergence"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"target","type":"Test.Target","fields":{"Offset":"1,2,3"}}]
            }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "tuple-convergence.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var component = Assert.Single(Assert.Single(client.Root.Children).Components);
        component.Members["Offset"] = new MemberValue("field", component.Id + ":Offset", "float3",
            new JsonObject { ["x"] = 1, ["y"] = 2, ["z"] = 3 });
        client.ResetWriteCounts();

        var second = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task SyncObjectListConvergesWhenRuntimeMembersMatchDeclaredStructure()
    {
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        var document = Document("sync-list", """
            [{ "key": "slider", "type": "Test.Slider", "fields": {
              "SnapPositions": [{ "Position": [0, 1.14, -0.1], "MaxDistance": 10.0 }]
            } }]
            """);
        var state = Path.Combine(_root, "sync-list.state.json");

        await service.ApplyAsync(document, new ApplyOptions(state));
        var component = Assert.Single(Assert.Single(client.Root.Children).Components);
        component.Members["SnapPositions"] = new MemberValue("list", Elements:
        [
            new MemberValue("syncObject", Members: new Dictionary<string, MemberValue>
            {
                ["Position"] = new("field", Type: "ResoniteLink.float3", Value: JsonNode.Parse("{\"x\":0,\"y\":1.14,\"z\":-0.1}")),
                ["MaxDistance"] = new("field", Type: "System.Single", Value: JsonValue.Create(10f))
            })
        ]);
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));
        var applied = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.DoesNotContain(plan.Changes, operation => operation.Key == "slider");
        Assert.Equal("no-op", Assert.Single(plan.Operations, operation => operation.Kind == "component").Action);
        Assert.Equal(0, applied.ComponentsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task PartialNestedReferencesConvergeAndStillDetectDrift()
    {
        var document = Document("nested", """
            [{"key":"positioner","type":"Test.Slider","fields":{"SnapPositions":{"LocalSpace":"$slot:root","Offset":[0,1,0]}}}]
            """);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "nested.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var root = Assert.Single(client.Root.Children);
        var component = Assert.Single(root.Components);
        var children = new Dictionary<string, MemberValue> {
            ["LocalSpace"] = new("reference", TargetId: root.Id),
            ["Offset"] = new("field", Type: "float3", Value: JsonNode.Parse("{\"x\":0,\"y\":1,\"z\":0}")),
            ["UnspecifiedDefault"] = new("field", Type: "int", Value: JsonValue.Create(42)) };
        component.Members["SnapPositions"] = new("syncObject", Members: children);
        client.ResetWriteCounts();
        await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, client.Writes);
        children["LocalSpace"] = new("reference", TargetId: "OtherSlot");
        var changed = await service.PlanApplyAsync(document, new ApplyOptions(state));
        Assert.Contains(changed.Changes, entry => entry.Key == "positioner");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task NamedProvidersResumeBeforeReferenceWiringAfterReconnect(int interruptAfter)
    {
        var path = Path.Combine(_root, "providers.json");
        await File.WriteAllTextAsync(path, """
            {"schemaVersion":"1","ownership":{"key":"providers"},"slot":{"key":"root","name":"Providers"},
             "children":[
              {"slot":{"key":"a","name":"Provider_A"},"components":[{"key":"a-provider","type":"Test.Target","fields":{"Enabled":true}}]},
              {"slot":{"key":"b","name":"Provider_B"},"components":[{"key":"b-provider","type":"Test.Target","fields":{"Enabled":false}}]}]}
            """);
        var document = ApplyDocument.Load(path);
        var state = Path.Combine(_root, "providers.state.json");
        using var cancellation = new CancellationTokenSource();
        var client = new FakeResoniteClient(document) { CancelAfterWrites = interruptAfter, Cancellation = cancellation };
        var service = new WorldService(client);
        var interrupted = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document, new ApplyOptions(state), cancellation.Token));
        Assert.IsType<OperationCanceledException>(interrupted.InnerException);
        client.CancelAfterWrites = null;
        client.Cancellation = null;
        client.SessionId = "reconnected";
        await service.ApplyAsync(document, new ApplyOptions(state));
        var children = Assert.Single(client.Root.Children).Children;
        Assert.Equal(2, children.Count);
        Assert.All(children, child => Assert.Single(child.Components));
        client.ResetWriteCounts();
        await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task ExistingRootRequiresExplicitAdoption()
    {
        var client = new FakeResoniteClient();
        await client.CreateSlotAsync(new SlotCreateRequest("Root", "Managed"));
        client.ResetWriteCounts();
        var service = new WorldService(client);
        var document = Document("adopt", "[]");
        var state = Path.Combine(_root, "adopt.state.json");

        var error = await Assert.ThrowsAsync<RLoopException>(() => service.PlanApplyAsync(document, new ApplyOptions(state)));
        Assert.Equal("APPLY_OWNERSHIP_UNVERIFIED", error.Code);
        Assert.Equal(0, client.Writes);

        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state, Adopt: true));
        Assert.Single(plan.Operations);
        Assert.Equal("update", plan.Operations[0].Action);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task CheckpointAllowsResumeWithoutDuplicateSlot()
    {
        var client = new FakeResoniteClient { CancelAfterWrites = 1 };
        using var cancellation = new CancellationTokenSource();
        client.Cancellation = cancellation;
        var service = new WorldService(client);
        var document = Document("resume", """
            [{ "key": "target", "type": "Test.Target", "fields": { "Enabled": true } }]
            """);
        var state = Path.Combine(_root, "resume.state.json");

        var error = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document, new ApplyOptions(state), cancellation.Token));
        Assert.Equal("APPLY_CANCELLED", error.Code);
        Assert.True((int)error.Context["remaining"]! > 0);
        Assert.True(File.Exists(state));

        client.CancelAfterWrites = null;
        client.Cancellation = null;
        var resumed = await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, resumed.SlotsCreated);
        Assert.Equal(1, resumed.ComponentsAdded);
        Assert.Single(client.Root.Children);
    }

    [Fact]
    public async Task PendingCheckpointRecoversWhenCreateResponseIsLost()
    {
        var client = new FakeResoniteClient { LoseNextSlotCreateResponse = true };
        var service = new WorldService(client);
        var state = Path.Combine(_root, "lost-response.state.json");
        var document = Document("lost-response", "[]");

        var error = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document, new ApplyOptions(state)));
        Assert.Equal("APPLY_CANCELLED", error.Code);
        Assert.Single(client.Root.Children);

        var resumed = await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, resumed.SlotsCreated);
        Assert.Single(client.Root.Children);
    }

    [Fact]
    public async Task StrictValidationChecksRuntimeMembersBeforeMutation()
    {
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        var document = Document("strict", """
            [{ "key": "target", "type": "Test.Target", "fields": { "Missing": true } }]
            """);

        var validation = await service.ValidateApplyAsync(document, true);
        Assert.False(validation.Valid);
        Assert.Contains(validation.Issues, x => x.Code == "COMPONENT_MEMBER_NOT_FOUND");
        var error = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document,
            new ApplyOptions(Path.Combine(_root, "strict.state.json"))));
        Assert.Equal("APPLY_VALIDATION_FAILED", error.Code);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task StableKeysResolveDuplicateTypesAfterSessionChange()
    {
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        var document = Document("duplicates", """
            [
              { "key": "first", "type": "Test.Target", "fields": { "Enabled": true } },
              { "key": "second", "type": "Test.Target", "fields": { "Enabled": false } }
            ]
            """);
        var state = Path.Combine(_root, "duplicates.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));

        client.SessionId = "session-2";
        client.ResetWriteCounts();
        var reapplied = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(0, reapplied.ComponentsAdded);
        Assert.Equal(2, reapplied.ComponentsUnchanged);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task IdentityFieldsResolveStableComponentAfterSameTypeInsertionAndSessionChange()
    {
        var path = Path.Combine(_root, "identity-fields.json");
        File.WriteAllText(path, """
            { "schemaVersion":"1", "ownership":{"key":"identity-fields"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"target","type":"Test.Target","fields":{"Enabled":false},"identityFields":["Enabled"]}] }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "identity-fields.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var managed = Assert.Single(client.Root.Children);
        var originalId = Assert.Single(managed.Components).Id;
        client.PrependComponent(managed, "Test.Target", new Dictionary<string, string> { ["Enabled"] = "true" });
        client.SessionId = "session-2";
        client.WorldSessionId = "world-reopened";
        client.ResetWriteCounts();

        var resolved = await service.ResolveStableReferenceAsync(state, "$component:target");
        var reapplied = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(originalId, resolved.Id);
        Assert.Equal(0, reapplied.ComponentsAdded);
        Assert.Equal(1, reapplied.ComponentsUnchanged);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task StableSelectorsResolveThroughTheSameSlotAndComponentEntryPoints()
    {
        var path = Path.Combine(_root, "shared-selectors.json");
        File.WriteAllText(path, """
            { "schemaVersion":"1", "ownership":{"key":"shared-selectors"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"target","type":"Test.Target","fields":{"Enabled":true}}] }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "shared-selectors.state.json");
        var applied = await service.ApplyAsync(document, new ApplyOptions(state));
        var componentId = Assert.Single(Assert.Single(client.Root.Children).Components).Id;

        Assert.Equal(applied.SlotId, await service.ResolveSlotSelectorAsync("$slot:root", state));
        Assert.Equal(componentId, await service.ResolveComponentSelectorAsync("$component:target", state));
        Assert.Equal(applied.SlotId, await service.ResolveSlotSelectorAsync(applied.SlotId));
        Assert.Equal(componentId, await service.ResolveComponentSelectorAsync(componentId));
        var error = await Assert.ThrowsAsync<RLoopException>(() => service.ResolveSlotSelectorAsync("$slot:root"));
        Assert.Equal("WORLD_STATE_REQUIRED", error.Code);
    }

    [Theory]
    [InlineData("$slot:root", "slot", "root", null)]
    [InlineData("$component:target", "component", "target", null)]
    [InlineData("$ref:legacy", "component", "legacy", null)]
    [InlineData("$member:target.Enabled", "member", "target", "Enabled")]
    [InlineData("$slot-member:target.Rotation", "slot-member", "target", "Rotation")]
    public void StableSelectorSyntaxIsSharedAcrossWorkflows(string raw, string kind, string key, string? member)
    {
        var selector = StableSelectorSyntax.Parse(raw);

        Assert.Equal(kind, selector.Kind);
        Assert.Equal(key, selector.Key);
        Assert.Equal(member, selector.MemberName);
    }

    [Fact]
    public async Task SlotAndComponentMemberReferencesConvergeAndResolveAfterReconnect()
    {
        var path = Path.Combine(_root, "slot-member.json");
        File.WriteAllText(path, """
            {"schemaVersion":"1","ownership":{"key":"slot-members"},"slot":{"key":"root","name":"Managed","parent":"Root"},
             "components":[{"key":"target","type":"Test.Target","fields":{"Target":"$slot-member:child.Rotation","TargetValue":"$member:target.Enabled","Enabled":false}}],
             "children":[{"slot":{"key":"child","name":"Driven"}}]}
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "slot-member.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var target = client.Root.Children.Single();
        var expected = target.Children.Single().Id + ":Rotation";
        Assert.Equal(expected, target.Components.Single().Members["Target"].TargetId);
        Assert.Equal(target.Components.Single().Id + ":Enabled", target.Components.Single().Members["TargetValue"].TargetId);
        client.SessionId = "reconnected";
        client.ResetWriteCounts();
        var reference = await service.ResolveStableReferenceAsync(state, "$slot-member:child.Rotation");
        Assert.Equal(expected, reference.Id);
        Assert.Equal("member", reference.Kind);
        var again = await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(0, again.ComponentsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task SlotMemberReferencesUseTheSnapshotAndReadANewSlotOnce()
    {
        string Manifest(bool enabled) => """
            {"schemaVersion":"1","ownership":{"key":"slot-member-reads"},"slot":{"key":"root","name":"Managed","parent":"Root"},
             "components":[
               {"key":"rotation","type":"Test.Target","fields":{"Target":"$slot-member:child.Rotation","Enabled":ENABLED}},
               {"key":"position","type":"Test.Target","fields":{"Target":"$slot-member:child.Position","Enabled":ENABLED}}],
             "children":[{"slot":{"key":"child","name":"Driven"}}]}
            """.Replace("ENABLED", enabled ? "true" : "false");
        var path = Path.Combine(_root, "slot-member-reads.json");
        File.WriteAllText(path, Manifest(false));
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "slot-member-reads.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var child = client.Root.Children.Single().Children.Single();
        // The child is created by this apply, so its fields are read once for both references.
        Assert.Single(client.SlotReads, read => read == (child.Id, 0));

        File.WriteAllText(path, Manifest(true));
        document = ApplyDocument.Load(path);
        client.SlotReads.Clear();
        var updated = await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(2, updated.ComponentsUpdated);
        // Now the preflight snapshot has the child's field IDs.
        Assert.DoesNotContain(client.SlotReads, read => read == (child.Id, 0));
        var components = client.Root.Children.Single().Components.Where(x => x.Type == "Test.Target").ToArray();
        Assert.Contains(components, x => x.Members["Target"].TargetId == child.Id + ":Rotation");
        Assert.Contains(components, x => x.Members["Target"].TargetId == child.Id + ":Position");
    }

    [Theory]
    [InlineData("$slot-member:missing.Rotation", "APPLY_REFERENCE_NOT_FOUND")]
    [InlineData("$slot-member:root.NotAField", "APPLY_MEMBER_REFERENCE_NOT_FOUND")]
    [InlineData("$slot-member:root.", "APPLY_MEMBER_REFERENCE_INVALID")]
    public async Task InvalidSlotMemberReferenceFailsBeforeMutation(string selector, string code)
    {
        var path = Path.Combine(_root, "bad-slot-member.json");
        File.WriteAllText(path, """
            {"schemaVersion":"1","slot":{"key":"root","name":"Managed","parent":"Root"},
             "components":[{"key":"source","type":"Test.Source","fields":{"Target":"SELECTOR"}}]}
            """.Replace("SELECTOR", selector));
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var validation = await ApplyDocumentValidator.ValidateAsync(document);
        Assert.Contains(validation.Issues, issue => issue.Code == code);
        await Assert.ThrowsAsync<RLoopException>(() => new WorldService(client).ApplyAsync(document));
        Assert.Equal(0, client.Writes);
        Assert.Equal(0, client.AssetImports);
    }

    [Fact]
    public async Task ReferenceTopologyResolvesSameTypeComponentAfterInsertionAndSessionChange()
    {
        var path = Path.Combine(_root, "reference-topology.json");
        File.WriteAllText(path, """
            { "schemaVersion":"1", "ownership":{"key":"reference-topology"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[
                {"key":"source-a","type":"Test.Source","fields":{"Target":"$slot:target-a"}},
                {"key":"source-b","type":"Test.Source","fields":{"Target":"$slot:target-b"}}
              ],
              "children":[
                {"slot":{"key":"target-a","name":"TargetA"}},
                {"slot":{"key":"target-b","name":"TargetB"}}
              ] }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "reference-topology.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var root = Assert.Single(client.Root.Children);
        var targetA = root.Children.Single(slot => slot.Name == "TargetA");
        var targetB = root.Children.Single(slot => slot.Name == "TargetB");
        var sourceB = root.Components.Single(component => component.Members["Target"].TargetId == targetB.Id);
        client.PrependComponent(root, "Test.Source", new Dictionary<string, string> { ["Target"] = targetA.Id });
        client.SessionId = "session-2";
        client.WorldSessionId = "world-reopened";
        client.ResetWriteCounts();

        var resolved = await service.ResolveStableReferenceAsync(state, "$component:source-b");
        var reapplied = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(sourceB.Id, resolved.Id);
        Assert.Equal(0, reapplied.ComponentsAdded);
        Assert.Equal(2, reapplied.ComponentsUnchanged);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task ExplicitSlotKeySupportsRenameAfterSessionChange()
    {
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        var state = Path.Combine(_root, "rename.state.json");
        await service.ApplyAsync(Document("rename", "[]"), new ApplyOptions(state));

        client.SessionId = "session-2";
        client.WorldSessionId = "world-reopened";
        client.ResetWriteCounts();
        var renamedDocument = Document("rename", "[]", "ManagedRenamed");
        var renamePlan = await service.PlanApplyAsync(renamedDocument, new ApplyOptions(state));
        Assert.Contains(renamePlan.Operations, operation => operation.Action == "rename" && operation.Key == "root");
        var renamed = await service.ApplyAsync(renamedDocument, new ApplyOptions(state));

        Assert.Equal(1, renamed.SlotsUpdated);
        Assert.Equal("ManagedRenamed", Assert.Single(client.Root.Children).Name);
        Assert.Equal(1, client.Writes);
    }

    [Fact]
    public async Task PreserveWorldTransformKeepsAnExistingUserPlacement()
    {
        var path = Path.Combine(_root, "preserve-transform.json");
        File.WriteAllText(path, """
            { "schemaVersion":"1", "ownership":{"key":"preserve-transform"},
              "slot":{"key":"root","name":"Managed","parent":"Root","position":[0,0,0],"preserveWorldTransform":true} }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        var state = Path.Combine(_root, "preserve-transform.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var managed = Assert.Single(client.Root.Children);
        managed.Position = new Vector3Value(5, 6, 7);
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(document, new ApplyOptions(state));
        var applied = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal("no-op", Assert.Single(plan.Operations, operation => operation.Kind == "slot").Action);
        Assert.Equal(new Vector3Value(5, 6, 7), managed.Position);
        Assert.Equal(0, applied.SlotsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task ManagedFieldsUpdatesOnlySelectedTransforms()
    {
        var path = Path.Combine(_root, "managed-fields.json");
        File.WriteAllText(path, """
            { "schemaVersion":"1", "ownership":{"key":"managed-fields"},
              "slot":{"key":"root","name":"Managed","parent":"Root","position":[0,0,0],"scale":[1,1,1],
                      "managedFields":["scale"]} }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        var state = Path.Combine(_root, "managed-fields.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var managed = Assert.Single(client.Root.Children);
        managed.Position = new Vector3Value(5, 6, 7);
        managed.Scale = new Vector3Value(2, 2, 2);
        client.ResetWriteCounts();

        var applied = await service.ApplyAsync(document, new ApplyOptions(state));

        Assert.Equal(new Vector3Value(5, 6, 7), managed.Position);
        Assert.Equal(new Vector3Value(1, 1, 1), managed.Scale);
        Assert.Equal(1, applied.SlotsUpdated);
        Assert.Equal(1, client.Writes);
    }

    [Fact]
    public async Task ValidationRejectsUnknownManagedFieldsAndAmbiguousMigrationSources()
    {
        var path = Path.Combine(_root, "invalid-management-policy.json");
        File.WriteAllText(path, """
            { "schemaVersion":"1", "ownership":{"key":"invalid-management-policy"},
              "slot":{"key":"root","name":"Managed","parent":"Root","managedFields":["name"]},
              "children":[
                {"slot":{"key":"old","name":"Old"}},
                {"slot":{"key":"new","migrateFrom":"old","name":"New"}}
              ] }
            """);

        var result = await ApplyDocumentValidator.ValidateAsync(ApplyDocument.Load(path));

        Assert.False(result.Valid);
        Assert.Contains(result.Issues, issue => issue.Code == "APPLY_MANAGED_FIELD_INVALID");
        Assert.Contains(result.Issues, issue => issue.Code == "APPLY_MIGRATION_SOURCE_DECLARED");
    }

    [Fact]
    public async Task MigrateFromRenamesStableSlotAndComponentKeysWithoutWorldWrites()
    {
        var initial = Path.Combine(_root, "migration-initial.json");
        File.WriteAllText(initial, """
            { "schemaVersion":"1", "ownership":{"key":"migration"},
              "slot":{"key":"old-root","name":"Managed","parent":"Root"},
              "components":[{"key":"old-target","type":"Test.Target","fields":{"Enabled":true}}] }
            """);
        var desired = Path.Combine(_root, "migration-desired.json");
        File.WriteAllText(desired, """
            { "schemaVersion":"1", "ownership":{"key":"migration"},
              "slot":{"key":"new-root","migrateFrom":"old-root","name":"Managed","parent":"Root"},
              "components":[{"key":"new-target","migrateFrom":"old-target","type":"Test.Target","fields":{"Enabled":true}}] }
            """);
        var client = new FakeResoniteClient(ApplyDocument.Load(initial));
        var service = new WorldService(client);
        var state = Path.Combine(_root, "migration.state.json");
        await service.ApplyAsync(ApplyDocument.Load(initial), new ApplyOptions(state));
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(ApplyDocument.Load(desired), new ApplyOptions(state));
        var applied = await service.ApplyAsync(ApplyDocument.Load(desired), new ApplyOptions(state));

        Assert.DoesNotContain(plan.Operations, operation => operation.Action is "create" or "delete");
        Assert.Contains(plan.Operations, operation => operation.Key == "new-root" && operation.Reason?.Contains("migrated from 'old-root'") == true);
        Assert.Contains(plan.Operations, operation => operation.Key == "new-target" && operation.Reason?.Contains("migrated from 'old-target'") == true);
        Assert.Equal(0, client.Writes);
        Assert.Equal(0, applied.SlotsCreated);
        using var checkpoint = JsonDocument.Parse(File.ReadAllText(state));
        Assert.True(checkpoint.RootElement.GetProperty("slots").TryGetProperty("new-root", out _));
        Assert.False(checkpoint.RootElement.GetProperty("slots").TryGetProperty("old-root", out _));
        Assert.True(checkpoint.RootElement.GetProperty("components").TryGetProperty("new-target", out _));
    }

    [Fact]
    public async Task PruneRequiresConfirmationAndDeletesOnlyStaleOwnedTargets()
    {
        var state = Path.Combine(_root, "prune.state.json");
        var initialPath = Path.Combine(_root, "prune-initial.json");
        File.WriteAllText(initialPath, """
            { "schemaVersion":"1", "ownership":{"key":"prune"}, "slot":{"key":"root","name":"Managed","parent":"Root"},
              "children":[{"slot":{"key":"old-slot","name":"Old"},"components":[{"key":"old-component","type":"Test.Target","fields":{"Enabled":true}}]}] }
            """);
        var desiredPath = Path.Combine(_root, "prune-desired.json");
        File.WriteAllText(desiredPath, """
            { "schemaVersion":"1", "ownership":{"key":"prune"}, "slot":{"key":"root","name":"Managed","parent":"Root"}, "children":[] }
            """);
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        await service.ApplyAsync(ApplyDocument.Load(initialPath), new ApplyOptions(state));

        var plan = await service.PlanApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        Assert.Contains(plan.Operations, operation => operation.Action == "delete" && operation.Key == "old-slot");
        Assert.DoesNotContain(plan.Operations, operation => operation.Action == "delete" && operation.Kind == "component");
        Assert.Single(Assert.Single(client.Root.Children).Children);
        await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state, Prune: true)));

        var applied = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state, Prune: true, ConfirmDeletes: true));
        Assert.Equal(1, applied.SlotsDeleted);
        Assert.Equal(0, applied.ComponentsDeleted);
        Assert.Empty(Assert.Single(client.Root.Children).Children);
        Assert.False(applied.Atomic);
        Assert.NotNull(applied.Recovery);
    }

    [Fact]
    public async Task ParentPruneKeepsStateForAStableChildMovedOutOfTheDeletedParent()
    {
        var state = Path.Combine(_root, "prune-move.state.json");
        var initialPath = Path.Combine(_root, "prune-move-initial.json");
        File.WriteAllText(initialPath, """
            { "schemaVersion":"1", "ownership":{"key":"prune-move"}, "slot":{"key":"root","name":"Managed","parent":"Root"},
              "children":[{"slot":{"key":"old-parent","name":"OldParent"},"children":[
                {"slot":{"key":"kept-child","name":"Kept"},"components":[
                  {"key":"kept-component","type":"Test.Target","fields":{"Enabled":true}}
                ]}
              ]}] }
            """);
        var desiredPath = Path.Combine(_root, "prune-move-desired.json");
        File.WriteAllText(desiredPath, """
            { "schemaVersion":"1", "ownership":{"key":"prune-move"}, "slot":{"key":"root","name":"Managed","parent":"Root"},
              "children":[{"slot":{"key":"kept-child","name":"Kept"},"components":[
                {"key":"kept-component","type":"Test.Target","fields":{"Enabled":true}}
              ]}] }
            """);
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        await service.ApplyAsync(ApplyDocument.Load(initialPath), new ApplyOptions(state));
        var managed = Assert.Single(client.Root.Children);
        var oldParent = Assert.Single(managed.Children);
        var originalChild = Assert.Single(oldParent.Children);
        var originalSlotId = originalChild.Id;
        var originalComponentId = Assert.Single(originalChild.Components).Id;

        var applied = await service.ApplyAsync(ApplyDocument.Load(desiredPath),
            new ApplyOptions(state, Prune: true, ConfirmDeletes: true));
        client.ResetWriteCounts();
        var reapplied = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));

        Assert.Equal(1, applied.SlotsDeleted);
        Assert.Equal(1, applied.SlotsUpdated);
        Assert.Equal(0, applied.SlotsCreated);
        Assert.Equal(0, applied.ComponentsAdded);
        Assert.Equal(0, applied.ComponentsDeleted);
        var movedChild = Assert.Single(Assert.Single(client.Root.Children).Children);
        Assert.Equal(originalSlotId, movedChild.Id);
        Assert.Equal(originalComponentId, Assert.Single(movedChild.Components).Id);
        Assert.Equal(0, reapplied.SlotsCreated);
        Assert.Equal(0, reapplied.ComponentsAdded);
        Assert.Equal(0, client.Writes);
        using var checkpoint = JsonDocument.Parse(File.ReadAllText(state));
        Assert.True(checkpoint.RootElement.GetProperty("slots").TryGetProperty("kept-child", out _));
        Assert.True(checkpoint.RootElement.GetProperty("components").TryGetProperty("kept-component", out _));
    }

    [Fact]
    public async Task StableComponentMoveRecreatesAtDestinationAndRemovesExactSource()
    {
        var state = Path.Combine(_root, "component-move.state.json");
        var initialPath = Path.Combine(_root, "component-move-initial.json");
        File.WriteAllText(initialPath, """
            { "schemaVersion":"1", "ownership":{"key":"component-move"}, "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"moved-component","type":"Test.Target","fields":{"Enabled":true}}],
              "children":[{"slot":{"key":"destination","name":"Destination"}}] }
            """);
        var desiredPath = Path.Combine(_root, "component-move-desired.json");
        File.WriteAllText(desiredPath, """
            { "schemaVersion":"1", "ownership":{"key":"component-move"}, "slot":{"key":"root","name":"Managed","parent":"Root"},
              "children":[{"slot":{"key":"destination","name":"Destination"},"components":[
                {"key":"moved-component","type":"Test.Target","fields":{"Enabled":true}}
              ]}] }
            """);
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        await service.ApplyAsync(ApplyDocument.Load(initialPath), new ApplyOptions(state));
        var managed = Assert.Single(client.Root.Children);
        var originalId = Assert.Single(managed.Components).Id;

        var plan = await service.PlanApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        Assert.Contains(plan.Operations, operation => operation.Action == "relocate" && operation.Key == "moved-component");
        var applied = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        client.ResetWriteCounts();
        var reapplied = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));

        Assert.Empty(managed.Components);
        var replacement = Assert.Single(Assert.Single(managed.Children).Components);
        Assert.NotEqual(originalId, replacement.Id);
        Assert.Equal(1, applied.ComponentsAdded);
        Assert.Equal(1, applied.ComponentsDeleted);
        Assert.Equal(0, reapplied.ComponentsAdded);
        Assert.Equal(0, reapplied.ComponentsDeleted);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task StableComponentMoveDoesNotAdoptAnUnrelatedSameTypeDestinationComponent()
    {
        var state = Path.Combine(_root, "component-move-collision.state.json");
        var initialPath = Path.Combine(_root, "component-move-collision-initial.json");
        File.WriteAllText(initialPath, """
            { "schemaVersion":"1", "ownership":{"key":"component-move-collision"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"moved","type":"Test.Target","fields":{"Enabled":true}}],
              "children":[{"slot":{"key":"destination","name":"Destination"},"components":[
                {"key":"resident","type":"Test.Target","fields":{"Enabled":false}}
              ]}] }
            """);
        var desiredPath = Path.Combine(_root, "component-move-collision-desired.json");
        File.WriteAllText(desiredPath, """
            { "schemaVersion":"1", "ownership":{"key":"component-move-collision"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "children":[{"slot":{"key":"destination","name":"Destination"},"components":[
                {"key":"resident","type":"Test.Target","fields":{"Enabled":false}},
                {"key":"moved","type":"Test.Target","fields":{"Enabled":true}}
              ]}] }
            """);
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        await service.ApplyAsync(ApplyDocument.Load(initialPath), new ApplyOptions(state));
        var managed = Assert.Single(client.Root.Children);
        var sourceId = Assert.Single(managed.Components).Id;
        var residentId = Assert.Single(Assert.Single(managed.Children).Components).Id;

        var applied = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));

        Assert.Empty(managed.Components);
        var destinationComponents = Assert.Single(managed.Children).Components;
        Assert.Equal(2, destinationComponents.Count);
        Assert.Contains(destinationComponents, component => component.Id == residentId);
        Assert.Contains(destinationComponents, component => component.Id != residentId && component.Id != sourceId);
        Assert.Equal(1, applied.ComponentsAdded);
        Assert.Equal(1, applied.ComponentsDeleted);
    }

    [Fact]
    public async Task StableOwnershipRootMovesBetweenParentsWithoutChangingId()
    {
        var initialPath = Path.Combine(_root, "root-move-initial.json");
        File.WriteAllText(initialPath, """
            { "schemaVersion":"1", "ownership":{"key":"root-move"},
              "slot":{"key":"root","name":"Managed","parent":"Root/ParentA"} }
            """);
        var desiredPath = Path.Combine(_root, "root-move-desired.json");
        File.WriteAllText(desiredPath, """
            { "schemaVersion":"1", "ownership":{"key":"root-move"},
              "slot":{"key":"root","name":"Managed","parent":"Root/ParentB"} }
            """);
        var client = new FakeResoniteClient();
        await client.CreateSlotAsync(new SlotCreateRequest("Root", "ParentA"));
        await client.CreateSlotAsync(new SlotCreateRequest("Root", "ParentB"));
        var service = new WorldService(client);
        var state = Path.Combine(_root, "root-move.state.json");
        var initial = await service.ApplyAsync(ApplyDocument.Load(initialPath), new ApplyOptions(state));
        client.ResetWriteCounts();

        var plan = await service.PlanApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        var moved = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        client.ResetWriteCounts();
        var reapplied = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));

        Assert.Contains(plan.Operations, operation => operation.Action == "relocate" && operation.Key == "root");
        Assert.Equal(1, plan.Updates);
        Assert.Equal(initial.SlotId, moved.SlotId);
        Assert.Equal(initial.SlotId, Assert.Single(client.Root.Children.Single(slot => slot.Name == "ParentB").Children).Id);
        Assert.Empty(client.Root.Children.Single(slot => slot.Name == "ParentA").Children);
        Assert.Equal(0, reapplied.SlotsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task StableOwnershipRootMoveCanPruneAStaleChildFromItsPreviousLocation()
    {
        var initialPath = Path.Combine(_root, "root-move-prune-initial.json");
        File.WriteAllText(initialPath, """
            { "schemaVersion":"1", "ownership":{"key":"root-move-prune"},
              "slot":{"key":"root","name":"Managed","parent":"Root/ParentA"},
              "children":[{"slot":{"key":"stale","name":"Stale"}}] }
            """);
        var desiredPath = Path.Combine(_root, "root-move-prune-desired.json");
        File.WriteAllText(desiredPath, """
            { "schemaVersion":"1", "ownership":{"key":"root-move-prune"},
              "slot":{"key":"root","name":"Managed","parent":"Root/ParentB"}, "children":[] }
            """);
        var client = new FakeResoniteClient();
        await client.CreateSlotAsync(new SlotCreateRequest("Root", "ParentA"));
        await client.CreateSlotAsync(new SlotCreateRequest("Root", "ParentB"));
        var service = new WorldService(client);
        var state = Path.Combine(_root, "root-move-prune.state.json");
        var initial = await service.ApplyAsync(ApplyDocument.Load(initialPath), new ApplyOptions(state));

        var plan = await service.PlanApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        var applied = await service.ApplyAsync(ApplyDocument.Load(desiredPath),
            new ApplyOptions(state, Prune: true, ConfirmDeletes: true));

        Assert.Contains(plan.Operations, operation => operation.Action == "relocate" && operation.Key == "root");
        Assert.Contains(plan.Operations, operation => operation.Action == "delete" && operation.Key == "stale");
        Assert.Equal(initial.SlotId, applied.SlotId);
        Assert.Equal(1, applied.SlotsUpdated);
        Assert.Equal(1, applied.SlotsDeleted);
        Assert.Empty(client.Root.Children.Single(slot => slot.Name == "ParentA").Children);
        Assert.Empty(Assert.Single(client.Root.Children.Single(slot => slot.Name == "ParentB").Children).Children);
    }

    [Fact]
    public async Task WorldTransformRelocationRecomputesLocalTransformAndConverges()
    {
        var initialPath = Path.Combine(_root, "world-relocation-initial.json");
        File.WriteAllText(initialPath, """
            { "schemaVersion":"1", "ownership":{"key":"world-relocation"},
              "slot":{"key":"root","name":"Managed","parent":"Root/ParentA","position":[2,0,0],
                      "relocationTransform":"world"} }
            """);
        var desiredPath = Path.Combine(_root, "world-relocation-desired.json");
        File.WriteAllText(desiredPath, """
            { "schemaVersion":"1", "ownership":{"key":"world-relocation"},
              "slot":{"key":"root","name":"Managed","parent":"Root/ParentB","position":[2,0,0],
                      "relocationTransform":"world"} }
            """);
        var client = new FakeResoniteClient();
        await client.CreateSlotAsync(new SlotCreateRequest("Root", "ParentA", new Vector3Value(10, 0, 0)));
        await client.CreateSlotAsync(new SlotCreateRequest("Root", "ParentB", new Vector3Value(20, 0, 0)));
        var service = new WorldService(client);
        var state = Path.Combine(_root, "world-relocation.state.json");
        var initial = await service.ApplyAsync(ApplyDocument.Load(initialPath), new ApplyOptions(state));

        var plan = await service.PlanApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        var moved = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        client.ResetWriteCounts();
        var reapplied = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));

        var slot = Assert.Single(client.Root.Children.Single(parent => parent.Name == "ParentB").Children);
        Assert.Equal(initial.SlotId, moved.SlotId);
        Assert.Contains(plan.Operations, operation => operation.Action == "relocate" &&
            operation.Reason?.Contains("relocationTransform=world", StringComparison.Ordinal) == true);
        Assert.NotNull(slot.Position);
        Assert.Equal(-8f, slot.Position!.X, 4);
        Assert.Equal(0, reapplied.SlotsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task LocalTransformRelocationKeepsLocalValuesWhenTheEngineKeepsWorldPose()
    {
        var initialPath = Path.Combine(_root, "local-relocation-initial.json");
        File.WriteAllText(initialPath, """
            { "schemaVersion":"1", "ownership":{"key":"local-relocation"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "children":[{"slot":{"key":"parent","name":"Parent","position":[10,0,0]},
                "children":[{"slot":{"key":"declared","name":"Declared","position":[2,0,0]}},
                            {"slot":{"key":"undeclared","name":"Undeclared"}}]}] }
            """);
        var desiredPath = Path.Combine(_root, "local-relocation-desired.json");
        File.WriteAllText(desiredPath, """
            { "schemaVersion":"1", "ownership":{"key":"local-relocation"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "children":[{"slot":{"key":"declared","name":"Declared","position":[2,0,0]}},
                          {"slot":{"key":"undeclared","name":"Undeclared"}}] }
            """);
        var client = new FakeResoniteClient { KeepsWorldPositionOnReparent = true };
        var service = new WorldService(client);
        var state = Path.Combine(_root, "local-relocation.state.json");
        await service.ApplyAsync(ApplyDocument.Load(initialPath), new ApplyOptions(state));
        var parent = client.Root.Children.Single().Children.Single();
        parent.Children.Single(slot => slot.Name == "Undeclared").Position = new Vector3Value(0, 3, 0);

        await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));
        client.ResetWriteCounts();
        var reapplied = await service.ApplyAsync(ApplyDocument.Load(desiredPath), new ApplyOptions(state));

        var children = client.Root.Children.Single().Children;
        Assert.Equal(new Vector3Value(2, 0, 0), children.Single(slot => slot.Name == "Declared").Position);
        Assert.Equal(new Vector3Value(0, 3, 0), children.Single(slot => slot.Name == "Undeclared").Position);
        Assert.Equal(0, reapplied.SlotsUpdated);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task ValidationRejectsUnknownRelocationTransformPolicy()
    {
        var path = Path.Combine(_root, "invalid-relocation-transform.json");
        File.WriteAllText(path, """
            { "schemaVersion":"1", "ownership":{"key":"invalid-relocation"},
              "slot":{"key":"root","name":"Managed","parent":"Root","relocationTransform":"screen"} }
            """);

        var result = await ApplyDocumentValidator.ValidateAsync(ApplyDocument.Load(path));

        Assert.Contains(result.Issues, issue => issue.Code == "APPLY_RELOCATION_TRANSFORM_INVALID");
    }

    [Fact]
    public async Task AssetImportIsContentAddressedAndAssetReferenceUpdatesOnChange()
    {
        var asset = Path.Combine(_root, "texture.bin");
        await File.WriteAllTextAsync(asset, "first");
        var source = Path.Combine(_root, "assets.json");
        await File.WriteAllTextAsync(source, """
            { "schemaVersion":"1", "ownership":{"key":"assets"}, "slot":{"key":"root","name":"Managed","parent":"Root"},
              "assets":{"surface":{"kind":"texture","source":"texture.bin"}},
              "components":[{"key":"holder","type":"Test.AssetHolder","fields":{"Uri":"$asset:surface"}}] }
            """);
        var document = ApplyDocument.Load(source);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "assets.state.json");

        await service.ApplyAsync(document, new ApplyOptions(state));
        await service.ApplyAsync(document, new ApplyOptions(state));
        Assert.Equal(1, client.AssetImports);

        await File.WriteAllTextAsync(asset, "second");
        var changed = await service.ApplyAsync(ApplyDocument.Load(source), new ApplyOptions(state));
        Assert.Equal(2, client.AssetImports);
        Assert.Equal(1, changed.ComponentsUpdated);
    }

    [Fact]
    public async Task ClosedGenericComponentTypeIsPassedIntactToRuntimeReflection()
    {
        const string generic = "Test.Generic<System.Boolean>";
        var document = Document("generic", $$"""
            [{ "key": "generic", "type": "{{generic}}", "fields": { "Value": true } }]
            """);
        var client = new FakeResoniteClient(document);

        var validation = await new WorldService(client).ValidateApplyAsync(document, true);

        Assert.True(validation.Valid);
        Assert.Contains(generic, client.DescribedTypes);
    }

    [Fact]
    public async Task HouseFixtureHasBoundedRequestsAndZeroWriteSecondRun()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "house-world.json"));
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "house.state.json");

        var first = await service.ApplyAsync(document, new ApplyOptions(state, Profile: true));
        Assert.Equal(69, first.SlotsCreated);
        Assert.Equal(148, first.ComponentsAdded);
        Assert.Equal(217, client.Writes);

        client.ResetWriteCounts();
        var second = await service.ApplyAsync(document, new ApplyOptions(state, Profile: true));
        Assert.Equal(217, second.Profile!.NoOps);
        Assert.InRange(second.Profile.Client.Requests, 1, 12);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task HouseMirrorFixtureVerifiesWiringAndReportsUnavailableProbeAsStructuralOnly()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "house-world.json"));
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "house-test.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));

        var report = await service.TestAsync(document, new ApplyOptions(state));

        Assert.True(report.Passed);
        Assert.True(report.StructuralOnly);
        var test = Assert.Single(report.Tests);
        Assert.Contains(test.Assertions, assertion => assertion.Target == "$component:mirrorToggle.TargetValue" && assertion.Passed);
        Assert.Contains(test.Assertions, assertion => assertion.Phase == "after" && !assertion.Evaluated);
    }

    [Fact]
    public async Task SetMemberProbePollsTemporaryValueAndAlwaysRestoresOriginal()
    {
        var path = Path.Combine(_root, "transactional-probe.json");
        File.WriteAllText(path, """
            {
              "schemaVersion":"1",
              "ownership":{"key":"transactional-probe"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"target","type":"Test.Target","fields":{"Enabled":false}}],
              "tests":[{
                "name":"temporary toggle",
                "assertions":[
                  {"target":"$component:target.Enabled","expected":false},
                  {"target":"$component:target.Enabled","expected":true,"phase":"after"}
                ],
                "probe":{
                  "kind":"set-member",
                  "target":"$component:target.Enabled",
                  "value":true,
                  "restore":true,
                  "safe":true
                }
              }]
            }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "transactional-probe.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        client.ResetWriteCounts();

        var report = await service.TestAsync(document, new ApplyOptions(state), allowProbe: true);

        Assert.True(report.Passed);
        Assert.False(report.StructuralOnly);
        var test = Assert.Single(report.Tests);
        Assert.True(test.ProbeExecuted);
        Assert.All(test.Assertions, assertion => Assert.True(assertion.Passed));
        Assert.Equal(2, client.Writes);
        var component = Assert.Single(Assert.Single(client.Root.Children).Components);
        Assert.False(component.Members["Enabled"].Value!.GetValue<bool>());
    }

    [Fact]
    public async Task SetMemberProbeRestoresOriginalWhenAfterAssertionFails()
    {
        var path = Path.Combine(_root, "failing-transactional-probe.json");
        File.WriteAllText(path, """
            {
              "schemaVersion":"1", "ownership":{"key":"failing-probe"},
              "slot":{"key":"root","name":"Managed","parent":"Root"},
              "components":[{"key":"target","type":"Test.Target","fields":{"Enabled":false}}],
              "tests":[{
                "name":"intentional mismatch",
                "assertions":[{"target":"$component:target.Enabled","expected":false,"phase":"after"}],
                "probe":{"kind":"set-member","target":"$component:target.Enabled","value":true,"restore":true,"safe":true},
                "timeoutMs":10, "pollMs":10
              }]
            }
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "failing-transactional-probe.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));

        var report = await service.TestAsync(document, new ApplyOptions(state), allowProbe: true);

        Assert.False(report.Passed);
        var component = Assert.Single(Assert.Single(client.Root.Children).Components);
        Assert.False(component.Members["Enabled"].Value!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NewKeyNeverReusesStaleOwnedComponent(bool reconnect, bool prune)
    {
        var original = Document("replace-key", """
            [{"key":"old","type":"Test.Target","fields":{"Enabled":false},"identityFields":["Enabled"]}]
            """);
        var client = new FakeResoniteClient(original);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "replace.state.json");
        await service.ApplyAsync(original, new ApplyOptions(state));
        var oldId = Assert.Single(Assert.Single(client.Root.Children).Components).Id;
        var desired = Document("replace-key", """
            [{"key":"new","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}]
            """);
        if (reconnect) client.SessionId = "session-2";
        client.ResetWriteCounts();
        var options = new ApplyOptions(state, Prune: prune, ConfirmDeletes: prune);
        var plan = await service.PlanApplyAsync(desired, options);
        Assert.Contains(plan.Changes, x => x.Key == "new" && x.Action == "create");
        Assert.Equal(0, client.Writes);
        await service.ApplyAsync(desired, options);
        var current = await service.ResolveStableReferenceAsync(state, "$component:new");
        Assert.NotEqual(oldId, current.Id);
        Assert.Contains(Assert.Single(client.Root.Children).Components, c => c.Id == current.Id);
        Assert.Equal(prune ? 1 : 2, Assert.Single(client.Root.Children).Components.Count);
        client.ResetWriteCounts();
        await service.ApplyAsync(desired, options);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task SameTypeInsertionPreservesExistingKeysAfterReordering()
    {
        var original = Document("insert-key", """
            [{"key":"kept","type":"Test.Target","fields":{"Enabled":false},"identityFields":["Enabled"]}]
            """);
        var client = new FakeResoniteClient(original);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "insert.state.json");
        await service.ApplyAsync(original, new ApplyOptions(state));
        var keptId = Assert.Single(Assert.Single(client.Root.Children).Components).Id;
        var desired = Document("insert-key", """
            [{"key":"inserted","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]},
             {"key":"kept","type":"Test.Target","fields":{"Enabled":false},"identityFields":["Enabled"]}]
            """);
        client.SessionId = "session-2";
        await service.ApplyAsync(desired, new ApplyOptions(state));
        Assert.Equal(2, Assert.Single(client.Root.Children).Components.Count);
        Assert.Equal(keptId, (await service.ResolveStableReferenceAsync(state, "$component:kept")).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiMemberProbeRestoresAllOriginalValuesEvenWhenAssertionFails(bool mismatch)
    {
        var path = Path.Combine(_root, "multi-probe.json");
        File.WriteAllText(path, $$$"""
            {"schemaVersion":"1","ownership":{"key":"multi-probe"},"slot":{"key":"root","name":"Managed","parent":"Root"},
             "components":[{"key":"a","type":"Test.Target","initialFields":{"Enabled":false},"identityFields":["Enabled"]},
               {"key":"b","type":"Test.Target","initialFields":{"Enabled":true},"identityFields":["Enabled"]}],
             "tests":[{"name":"temporary states","timeoutMs":10,"pollMs":10,
               "probe":{"kind":"set-members","safe":true,"restore":true,"values":{"$member:a.Enabled":true,"$member:b.Enabled":false}},
               "assertions":[{"target":"$member:a.Enabled","expected":{{{(mismatch ? "false" : "true")}}},"phase":"after"},
                 {"target":"$member:b.Enabled","expected":false,"phase":"after"}]}]}
            """);
        var document = ApplyDocument.Load(path);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var options = new ApplyOptions(Path.Combine(_root, "multi.state.json"));
        await service.ApplyAsync(document, options);
        var report = await service.TestAsync(document, options, true);
        Assert.Equal(!mismatch, report.Passed);
        var components = Assert.Single(client.Root.Children).Components;
        Assert.False(components[0].Members["Enabled"].Value!.GetValue<bool>());
        Assert.True(components[1].Members["Enabled"].Value!.GetValue<bool>());
    }

    [Fact]
    public async Task MultiMemberProbeChecksEveryTargetBeforeWriting()
    {
        var document = Document("probe-preflight", """
            [{"key":"a","type":"Test.Target","fields":{"Enabled":false}}]
            """);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var options = new ApplyOptions(Path.Combine(_root, "preflight.state.json"));
        await service.ApplyAsync(document, options);
        var json = JsonNode.Parse(File.ReadAllText(document.SourcePath!))!;
        json["tests"] = JsonNode.Parse("""
            [{"name":"missing second target","probe":{"kind":"set-members","safe":true,"values":{"$member:a.Enabled":true,"$member:a.Missing":false}},
              "assertions":[{"target":"$slot:root","exists":true}]}]
            """);
        File.WriteAllText(document.SourcePath!, json.ToJsonString());
        client.ResetWriteCounts();
        await Assert.ThrowsAsync<RLoopException>(() => service.TestAsync(ApplyDocument.Load(document.SourcePath!), options, true));
        Assert.Equal(0, client.Writes);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("write-failure")]
    [InlineData("restore-failure")]
    public async Task MultiMemberProbeCompensatesAttemptedWritesAndReportsRestoreFailures(string failure)
    {
        var document = Document("probe-compensation", """
            [{"key":"a","type":"Test.Target","fields":{"Enabled":false},"identityFields":["Enabled"]},
             {"key":"b","type":"Test.Target","fields":{"Enabled":true},"identityFields":["Enabled"]}]
            """);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var options = new ApplyOptions(Path.Combine(_root, "compensation.state.json"));
        await service.ApplyAsync(document, options);
        var json = JsonNode.Parse(File.ReadAllText(document.SourcePath!))!;
        json["tests"] = JsonNode.Parse("""
            [{"name":"compensate","probe":{"kind":"set-members","safe":true,"values":{"$member:a.Enabled":true,"$member:b.Enabled":false}},
              "assertions":[{"target":"$member:a.Enabled","expected":true,"phase":"after"}]}]
            """);
        File.WriteAllText(document.SourcePath!, json.ToJsonString());
        client.ResetWriteCounts();
        using var cancellation = new CancellationTokenSource();
        if (failure == "cancel") { client.Cancellation = cancellation; client.CancelAfterWrites = 2; }
        else client.FailOnWrite = failure == "write-failure" ? 2 : 3;
        var error = await Record.ExceptionAsync(() => service.TestAsync(ApplyDocument.Load(document.SourcePath!), options, true, cancellation.Token));
        Assert.NotNull(error);
        if (failure == "restore-failure")
        {
            Assert.Equal("PROBE_RESTORE_FAILED", Assert.IsType<RLoopException>(error).Code);
            Assert.Contains("$member:b.Enabled", JsonSerializer.Serialize(((RLoopException)error).Context));
        }
        else if (failure == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.IsType<IOException>(error);
        var components = Assert.Single(client.Root.Children).Components;
        Assert.False(components[0].Members["Enabled"].Value!.GetValue<bool>());
        Assert.Equal(failure != "restore-failure", components[1].Members["Enabled"].Value!.GetValue<bool>());
        Assert.Equal(4, client.Writes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RelocationPreparesParentComponentsAndResumesFromCheckpoint(int interruptAfter)
    {
        var path = Path.Combine(_root, "prepare-parent.json");
        File.WriteAllText(path, """
            {"schemaVersion":"1","ownership":{"key":"prepare"},"slot":{"key":"root","name":"Managed","parent":"Root"},
             "children":[{"slot":{"key":"leaf","name":"Retained"}}]}
            """);
        var client = new FakeResoniteClient();
        var service = new WorldService(client);
        var options = new ApplyOptions(Path.Combine(_root, "prepare.state.json"));
        await service.ApplyAsync(ApplyDocument.Load(path), options);
        var original = Assert.Single(Assert.Single(client.Root.Children).Children).Id;
        File.WriteAllText(path, """
            {"schemaVersion":"1","ownership":{"key":"prepare"},"slot":{"key":"root","name":"Managed","parent":"Root"},
             "children":[{"slot":{"key":"parent","name":"NewParent"},"components":[{"key":"parent-component","type":"Test.Target","fields":{"Enabled":true}}],
               "children":[{"slot":{"key":"leaf","name":"Retained"}}]}]}
            """);
        client.ResetWriteCounts();
        client.Mutations.Clear();
        using var cancellation = new CancellationTokenSource();
        if (interruptAfter > 0)
        {
            client.CancelAfterWrites = interruptAfter;
            client.Cancellation = cancellation;
            await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(ApplyDocument.Load(path), options, cancellation.Token));
            var checkpoint = JsonNode.Parse(File.ReadAllText(options.StateFile!))!;
            Assert.Equal("Root/Managed/Retained", checkpoint["slots"]!["leaf"]!["path"]!.GetValue<string>());
            client.CancelAfterWrites = null;
            client.Cancellation = null;
        }
        await service.ApplyAsync(ApplyDocument.Load(path), options);
        var newParent = Assert.Single(Assert.Single(client.Root.Children).Children);
        Assert.Equal(original, Assert.Single(newParent.Children).Id);
        Assert.True(client.Mutations.IndexOf("add-component:" + newParent.Id) < client.Mutations.IndexOf("move:" + original));
        client.ResetWriteCounts();
        await service.ApplyAsync(ApplyDocument.Load(path), options);
        Assert.Equal(0, client.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsAliasedStateBeforeAnyMutation(bool prune)
    {
        var document = Document("alias", """
            [{"key":"kept","type":"Test.Target","fields":{"Enabled":true}}]
            """);
        var client = new FakeResoniteClient(document);
        var service = new WorldService(client);
        var state = Path.Combine(_root, "alias.state.json");
        await service.ApplyAsync(document, new ApplyOptions(state));
        var checkpoint = JsonNode.Parse(File.ReadAllText(state))!;
        checkpoint["components"]!["obsolete"] = checkpoint["components"]!["kept"]!.DeepClone();
        File.WriteAllText(state, checkpoint.ToJsonString());
        client.ResetWriteCounts();
        var error = await Assert.ThrowsAsync<RLoopException>(() => service.ApplyAsync(document, new ApplyOptions(state, Prune: prune, ConfirmDeletes: prune)));
        Assert.Equal("APPLY_COMPONENT_OWNERSHIP_CONFLICT", error.Code);
        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task UixObservationStopsAtSlotBudgetWithoutWrites()
    {
        var client = new FakeResoniteClient();
        var root = await client.CreateSlotAsync(new SlotCreateRequest("Root", "UI"));
        for (var i = 0; i < 5; i++) await client.CreateSlotAsync(new SlotCreateRequest(root, "Child" + i));
        client.ResetWriteCounts();
        var report = await UixAuditService.InspectAsync(client, root, 2, 2);
        Assert.Equal(2, report.ObservedSlots);
        Assert.True(report.Truncated);
        Assert.Equal(0, client.Writes);
    }

    private ApplyDocument Document(string ownership, string components, string name = "Managed")
    {
        var path = Path.Combine(_root, ownership + ".json");
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": "1",
              "ownership": { "key": "{{ownership}}" },
              "slot": { "key": "root", "name": "{{name}}", "parent": "Root", "position": [0, 1, 2] },
              "components": {{components}}
            }
            """);
        return ApplyDocument.Load(path);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class FakeResoniteClient : IResoniteClient, IResoniteClientDiagnostics
    {
        private int _nextSlot = 1;
        private int _nextComponent = 1;
        private readonly Dictionary<string, FakeSlot> _slots = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FakeComponent> _components = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _knownMembers = new(StringComparer.Ordinal);
        private int _requests;
        public FakeSlot Root { get; }
        public int Writes { get; private set; }
        public int BatchUpdates { get; private set; }
        public int ComponentReads { get; private set; }
        public List<string> Mutations { get; } = [];
        public List<(string Id, int Depth)> SlotReads { get; } = [];
        public bool KeepsWorldPositionOnReparent { get; set; }
        public int? CancelAfterWrites { get; set; }
        public int? FailOnWrite { get; set; }
        // The write with this number lands, and then its response is lost.
        public int? LoseResponseOnWrite { get; set; }
        public string? TargetClaimedBy { get; set; }
        public CancellationTokenSource? Cancellation { get; set; }
        public string SessionId { get; set; } = "session-1";
        public string? WorldSessionId { get; set; } = "world-1";
        public int WorldSessionReads { get; private set; }
        public Func<CancellationToken, Task<string?>>? WorldSessionLookup { get; set; }
        public bool LoseNextSlotCreateResponse { get; set; }
        public bool LoseNextFieldWriteResponse { get; set; }
        public int AssetImports { get; private set; }
        public List<string> FileImports { get; } = [];
        public List<(string? ColorProfile, int Width, int Height)> PixelImports { get; } = [];
        public string ImportUrlPrefix { get; set; } = "resdb:///asset-";
        public List<string> DescribedTypes { get; } = [];
        public Dictionary<(string Type, string Member), MemberDefinitionInfo> ReflectedMembers { get; } = [];
        // Members kept as lists: string elements are references, other elements values. ResoniteLink 0.13.1 replaces only
        // the leading elements and cannot remove any (Resonite 2026.9.18.82): [A,B] stays [A,B] after [A], [] changes
        // nothing, and [B] then gives [B,B].
        public HashSet<string> ListMembers { get; } = new(StringComparer.Ordinal) { "Materials" };
        // When set, every written list is padded back to this many elements, as runtime logic that refills a list would.
        public int? RefillListsTo { get; set; }
        // Removing this Component fails before it lands.
        public string? FailRemovingComponent { get; set; }

        public FakeResoniteClient(ApplyDocument? definitions = null)
        {
            Root = new FakeSlot("Root", "Root", null, null, null, null);
            _slots[Root.Id] = Root;
            _knownMembers["Test.Source"] = ["Target"];
            _knownMembers["Test.Target"] = ["Enabled"];
            _knownMembers["Test.Slider"] = ["SnapPositions"];
            _knownMembers[GeneratedContentMetadata.ComponentType] = [GeneratedContentMetadata.SourceMember];
            if (definitions is not null) RegisterDefinitions(definitions);
        }

        public Task ConnectAsync(Uri uri, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SessionInfo> GetSessionInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Read(new SessionInfo("ws://fake", true, "test", "test", SessionId)));

        public Task<string?> GetWorldSessionIdAsync(CancellationToken cancellationToken = default)
        {
            WorldSessionReads++;
            return WorldSessionLookup?.Invoke(cancellationToken) ?? Task.FromResult(WorldSessionId);
        }

        public Task<SlotInfo> GetSlotAsync(string id, int depth, bool includeComponentData, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _requests++;
            SlotReads.Add((id, depth));
            if (!_slots.TryGetValue(id, out var slot)) throw new RLoopException("SLOT_NOT_FOUND", id, ExitCodes.NotFound);
            return Task.FromResult(Map(slot, depth, includeComponentData));
        }

        public Task<ComponentInfo> GetComponentAsync(string id, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _requests++;
            ComponentReads++;
            var component = _components[id];
            return Task.FromResult(new ComponentInfo(component.Id, component.Type, component.Members));
        }

        public Task<string> CreateSlotAsync(SlotCreateRequest request, CancellationToken cancellationToken = default)
        {
            Write();
            var id = "S" + _nextSlot++;
            var slot = new FakeSlot(id, request.Name, request.ParentId, request.Position, request.Rotation, request.Scale);
            _slots[id] = slot;
            _slots[request.ParentId].Children.Add(slot);
            if (LoseNextSlotCreateResponse)
            {
                LoseNextSlotCreateResponse = false;
                throw new OperationCanceledException("Simulated lost create response.");
            }
            Acknowledge();
            return Task.FromResult(id);
        }

        public Task UpdateSlotAsync(SlotUpdateRequest request, CancellationToken cancellationToken = default)
        {
            if (request.ParentId is not null) Mutations.Add("move:" + request.Id);
            Write();
            var slot = _slots[request.Id];
            if (request.ParentId is not null && request.ParentId != slot.ParentId)
            {
                var world = WorldPosition(slot);
                if (slot.ParentId is not null) _slots[slot.ParentId].Children.Remove(slot);
                _slots[request.ParentId].Children.Add(slot);
                slot.ParentId = request.ParentId;
                // Like Resonite, a Parent change keeps the world pose (modelled for translation only).
                var local = world - WorldPosition(_slots[request.ParentId]);
                if (KeepsWorldPositionOnReparent) slot.Position = new Vector3Value(local.X, local.Y, local.Z);
            }
            if (request.Name is not null) slot.Name = request.Name;
            if (request.Position is not null) slot.Position = request.Position;
            if (request.Rotation is not null) slot.Rotation = request.Rotation;
            if (request.Scale is not null) slot.Scale = request.Scale;
            Acknowledge();
            return Task.CompletedTask;
        }

        private Vector3 WorldPosition(FakeSlot slot) =>
            new Vector3(slot.Position?.X ?? 0, slot.Position?.Y ?? 0, slot.Position?.Z ?? 0) +
            (slot.ParentId is null ? Vector3.Zero : WorldPosition(_slots[slot.ParentId]));

        public Task DeleteSlotAsync(string id, CancellationToken cancellationToken = default)
        {
            Write();
            var slot = _slots[id];
            _slots[slot.ParentId!].Children.Remove(slot);
            RemoveSlotTree(slot);
            Acknowledge();
            return Task.CompletedTask;
        }

        public Task<ComponentCreateResult> AddComponentAsync(string slotId, string componentType,
            IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken = default)
        {
            Mutations.Add("add-component:" + slotId);
            Write();
            var id = "C" + _nextComponent++;
            var component = new FakeComponent(id, componentType);
            foreach (var member in _knownMembers.GetValueOrDefault(componentType) ?? [])
                component.Members[member] = InitialMember(id, member);
            SetFields(component, fields);
            if (TargetClaimedBy is not null && _components.ContainsKey(TargetClaimedBy) && fields.ContainsKey("Target"))
                component.Members["Target"] = new MemberValue("reference", id + ":Target");
            _components[id] = component;
            _slots[slotId].Components.Add(component);
            Acknowledge();
            return Task.FromResult(new ComponentCreateResult(id, componentType));
        }

        public Task SetComponentMemberAsync(string componentId, string member, string rawValue, CancellationToken cancellationToken = default) =>
            SetComponentMembersAsync(componentId, _components[componentId].Type, new Dictionary<string, string> { [member] = rawValue }, cancellationToken);

        public Task SetComponentMembersAsync(string componentId, string componentType,
            IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write();
            BatchUpdates++;
            SetFields(_components[componentId], fields);
            if (LoseNextFieldWriteResponse)
            {
                LoseNextFieldWriteResponse = false;
                throw new IOException("Simulated lost response after applying fields.");
            }
            if (TargetClaimedBy is not null && componentId != TargetClaimedBy && _components.ContainsKey(TargetClaimedBy) && fields.ContainsKey("Target"))
                _components[componentId].Members["Target"] = new MemberValue("reference", componentId + ":Target");
            Acknowledge();
            return Task.CompletedTask;
        }

        public Task RemoveComponentAsync(string componentId, CancellationToken cancellationToken = default)
        {
            if (componentId == FailRemovingComponent) throw new IOException("Simulated failure while removing a Component.");
            Write();
            var component = _components[componentId];
            foreach (var slot in _slots.Values) slot.Components.Remove(component);
            _components.Remove(componentId);
            Acknowledge();
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<string>> SearchComponentTypesAsync(string query, int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Read(_knownMembers.Keys.Where(x => x.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(limit).ToArray()));

        public Task<ComponentTypeInfo> DescribeComponentTypeAsync(string type, CancellationToken cancellationToken = default)
        {
            _requests++;
            DescribedTypes.Add(type);
            if (!_knownMembers.TryGetValue(type, out var known))
                throw new RLoopException("COMPONENT_TYPE_NOT_FOUND", type, ExitCodes.NotFound);
            IReadOnlyList<MemberDefinitionInfo> members = known.Select(name =>
                ReflectedMembers.GetValueOrDefault((type, name)) ??
                new MemberDefinitionInfo(name, name is "Target" or "Mesh" or "TargetValue" ? "reference" : ListMembers.Contains(name) ? "list" : "field",
                    null, name == GeneratedContentMetadata.SourceMember ? "string" : "bool", null)).ToArray();
            return Task.FromResult(new ComponentTypeInfo(type, null, null, false, members));
        }

        public Task<TypeInfo> DescribeTypeAsync(string type, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> ImportAssetAsync(ApplyAssetSpec asset, string resolvedSource, CancellationToken cancellationToken = default)
        {
            AssetImports++;
            FileImports.Add(asset.Kind.ToLowerInvariant());
            return Task.FromResult(ImportUrlPrefix + AssetImports);
        }
        public Task<string> ImportTexturePixelsAsync(TexturePixels pixels, string? colorProfile, CancellationToken cancellationToken = default)
        {
            PixelImports.Add((colorProfile, pixels.Width, pixels.Height));
            return Task.FromResult(ImportUrlPrefix + "pixels-" + PixelImports.Count);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void ResetMetrics() => _requests = 0;
        public ClientMetrics SnapshotMetrics() => new(_requests, 0, 0,
            [new ClientOperationMetric("fake", _requests, 0)]);
        public void ResetWriteCounts() { Writes = 0; BatchUpdates = 0; ComponentReads = 0; }

        // Simulates saving the world and loading it again: every Slot and Component except Root gets a new ID.
        public void ReloadWorld(string sessionId, string? retainedSlotId = null)
        {
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            void Assign(FakeSlot slot)
            {
                if (slot != Root) ids[slot.Id] = slot.Id == retainedSlotId ? slot.Id : "S" + _nextSlot++;
                foreach (var component in slot.Components) ids[component.Id] = "C" + _nextComponent++;
                foreach (var child in slot.Children) Assign(child);
            }
            Assign(Root);
            string? Remap(string? id)
            {
                if (id is null) return null;
                var separator = id.IndexOf(':');
                var owner = separator < 0 ? id : id[..separator];
                return ids.TryGetValue(owner, out var mapped) ? mapped + (separator < 0 ? "" : id[separator..]) : id;
            }
            MemberValue RemapMember(MemberValue member) => member with
            {
                Id = Remap(member.Id), TargetId = Remap(member.TargetId),
                Members = member.Members?.ToDictionary(pair => pair.Key, pair => RemapMember(pair.Value), StringComparer.Ordinal),
                Elements = member.Elements?.Select(RemapMember).ToArray()
            };
            FakeSlot Copy(FakeSlot slot, string? parentId)
            {
                var copy = slot == Root ? slot : new FakeSlot(ids[slot.Id], slot.Name, parentId, slot.Position, slot.Rotation, slot.Scale);
                var components = slot.Components.Select(component =>
                {
                    var moved = new FakeComponent(ids[component.Id], component.Type);
                    foreach (var member in component.Members) moved.Members[member.Key] = RemapMember(member.Value);
                    return moved;
                }).ToArray();
                var children = slot.Children.Select(child => Copy(child, copy.Id)).ToArray();
                copy.Components.Clear();
                copy.Components.AddRange(components);
                copy.Children.Clear();
                copy.Children.AddRange(children);
                return copy;
            }
            Copy(Root, null);
            _slots.Clear();
            _components.Clear();
            void Register(FakeSlot slot)
            {
                _slots[slot.Id] = slot;
                foreach (var component in slot.Components) _components[component.Id] = component;
                foreach (var child in slot.Children) Register(child);
            }
            Register(Root);
            SessionId = sessionId;
            WorldSessionId = Guid.NewGuid().ToString("N");
        }

        public FakeSlot AddSlotWithId(FakeSlot parent, string id, string name)
        {
            var slot = new FakeSlot(id, name, parent.Id, null, null, null);
            _slots.Add(id, slot);
            parent.Children.Add(slot);
            return slot;
        }

        public FakeComponent PrependComponent(FakeSlot slot, string type, IReadOnlyDictionary<string, string> fields,
            string? id = null)
        {
            var component = new FakeComponent(id ?? "C" + _nextComponent++, type);
            foreach (var member in _knownMembers.GetValueOrDefault(type) ?? [])
                component.Members[member] = InitialMember(component.Id, member);
            SetFields(component, fields);
            _components[component.Id] = component;
            slot.Components.Insert(0, component);
            return component;
        }

        private void Write()
        {
            Writes++;
            if (FailOnWrite == Writes) throw new IOException("Simulated write failure.");
            if (CancelAfterWrites == Writes) Cancellation?.Cancel();
        }

        // Called once a write has landed in the fake world.
        private void Acknowledge()
        {
            if (LoseResponseOnWrite == Writes) throw new IOException("Simulated lost response after the write landed.");
        }

        private void RemoveSlotTree(FakeSlot slot)
        {
            foreach (var child in slot.Children.ToArray()) RemoveSlotTree(child);
            foreach (var component in slot.Components) _components.Remove(component.Id);
            _slots.Remove(slot.Id);
        }

        private MemberValue InitialMember(string componentId, string member) => ListMembers.Contains(member)
            ? new MemberValue("list", componentId + ":" + member, Elements: [])
            : new MemberValue("field", componentId + ":" + member, "bool", JsonValue.Create(false));

        private MemberValue WriteList(MemberValue? current, string id, string raw)
        {
            var desired = (JsonNode.Parse(raw) as JsonArray ?? []).ToArray();
            var kept = current?.Elements ?? [];
            var elements = new List<MemberValue>();
            for (var i = 0; i < Math.Max(desired.Length, kept.Count); i++)
                elements.Add(i >= desired.Length ? kept[i]
                    : desired[i] is null || desired[i] is JsonValue value && value.TryGetValue<string>(out _)
                        ? new MemberValue("reference", $"{id}[{i}]", TargetId: desired[i]?.GetValue<string>())
                        : new MemberValue("field", $"{id}[{i}]", "value", desired[i]!.DeepClone()));
            while (RefillListsTo is { } refill && elements.Count > 0 && elements.Count < refill)
                elements.Add(elements[^1] with { Id = $"{id}[{elements.Count}]" });
            return new MemberValue("list", id, Elements: elements);
        }

        private void SetFields(FakeComponent component, IReadOnlyDictionary<string, string> fields)
        {
            foreach (var field in fields)
            {
                var id = component.Id + ":" + field.Key;
                if (ListMembers.Contains(field.Key))
                {
                    component.Members[field.Key] = WriteList(component.Members.GetValueOrDefault(field.Key), id, field.Value);
                    continue;
                }
                if (field.Key is "Target" or "Mesh" or "TargetValue" ||
                    field.Value.StartsWith("C", StringComparison.Ordinal) || field.Value.StartsWith("S", StringComparison.Ordinal))
                    component.Members[field.Key] = new MemberValue("reference", id, TargetId: field.Value);
                else
                {
                    JsonNode? value;
                    try { value = JsonNode.Parse(field.Value); }
                    catch (JsonException) { value = JsonValue.Create(field.Value); }
                    component.Members[field.Key] = new MemberValue("field", id, "value", value);
                }
            }
        }

        private T Read<T>(T value)
        {
            _requests++;
            return value;
        }

        private void RegisterDefinitions(ApplyDocument document)
        {
            var keyedTypes = new Dictionary<string, string>(StringComparer.Ordinal);
            void Visit(ApplySlotSpec slot, IReadOnlyList<ApplyComponentSpec>? components, IReadOnlyList<ApplyNodeSpec>? children)
            {
                foreach (var component in components ?? [])
                {
                    if (!_knownMembers.TryGetValue(component.Type, out var members))
                        _knownMembers[component.Type] = members = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var field in component.Fields?.Keys ?? []) members.Add(field);
                    foreach (var field in component.InitialFields?.Keys ?? []) members.Add(field);
                    if (!string.IsNullOrWhiteSpace(component.Key)) keyedTypes[component.Key] = component.Type;
                }
                foreach (var child in children ?? []) Visit(child.Slot, child.Components, child.Children);
            }
            Visit(document.Slot!, document.Components, document.Children);

            void Scan(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.String && (value.GetString() ?? string.Empty).StartsWith("$member:", StringComparison.Ordinal))
                {
                    var selector = value.GetString()![8..];
                    var separator = selector.LastIndexOf('.');
                    if (separator > 0 && keyedTypes.TryGetValue(selector[..separator], out var type))
                        _knownMembers[type].Add(selector[(separator + 1)..]);
                }
                else if (value.ValueKind == JsonValueKind.Array)
                    foreach (var item in value.EnumerateArray()) Scan(item);
            }
            void ScanNodes(IReadOnlyList<ApplyComponentSpec>? components, IReadOnlyList<ApplyNodeSpec>? children)
            {
                foreach (var component in components ?? []) foreach (var value in component.Fields?.Values ?? []) Scan(value);
                foreach (var child in children ?? []) ScanNodes(child.Components, child.Children);
            }
            ScanNodes(document.Components, document.Children);
        }

        private static SlotInfo Map(FakeSlot slot, int depth, bool members) => new(slot.Id, slot.Name, slot.ParentId,
            slot.Position, slot.Rotation, slot.Scale, true, true, null, false,
            slot.Components.Select(x => new ComponentSummary(x.Id, x.Type, members ? x.Members : null)).ToArray(),
            depth == 0 ? [] : slot.Children.Select(x => Map(x, depth < 0 ? -1 : depth - 1, members)).ToArray(),
            Members: new Dictionary<string, MemberValue> { ["Rotation"] = new("field", slot.Id + ":Rotation", "floatQ"), ["Position"] = new("field", slot.Id + ":Position", "float3") });

        public sealed class FakeSlot(string id, string name, string? parentId, Vector3Value? position,
            QuaternionValue? rotation, Vector3Value? scale)
        {
            public string Id { get; } = id;
            public string Name { get; set; } = name;
            public string? ParentId { get; set; } = parentId;
            public Vector3Value? Position { get; set; } = position;
            public QuaternionValue? Rotation { get; set; } = rotation;
            public Vector3Value? Scale { get; set; } = scale;
            public List<FakeSlot> Children { get; } = [];
            public List<FakeComponent> Components { get; } = [];
        }

        public sealed class FakeComponent(string id, string type)
        {
            public string Id { get; } = id;
            public string Type { get; } = type;
            public Dictionary<string, MemberValue> Members { get; } = new(StringComparer.Ordinal);
        }
    }
}
