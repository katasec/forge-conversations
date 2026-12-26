using System.Text.Json;
using ForgeMission.Conversations.Contracts;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Core.Runtime;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Round-trips every durable conversation contract type through
/// <see cref="ConversationContractsJsonContext"/> only — the actual wire format Host and (from
/// Task 7) Client Runtime share. A round trip is proved by re-serializing the deserialized value
/// and comparing JSON text rather than record equality, because <see cref="JsonElement"/> fields
/// (<see cref="MissionToolRequest.Arguments"/>, <see cref="ConversationCapabilityDeclaration.InputSchema"/>)
/// have reference-based default equality even when their content is identical.</summary>
public class ConversationContractsRoundTripTests
{
    [Fact]
    public void Project_names_trim_whitespace_enforce_the_UTF16_limit_and_reject_controls()
    {
        var atLimit = new string('a', 118) + "😀";
        Assert.True(MissionProjectName.TryNormalize($"  {atLimit}  ", out var trimmed));
        Assert.Equal(atLimit, trimmed);
        Assert.False(MissionProjectName.TryNormalize(atLimit + "a", out var tooLong));
        Assert.Empty(tooLong);
        Assert.False(MissionProjectName.TryNormalize("Name\t", out var control));
        Assert.Empty(control);
        Assert.False(MissionProjectName.TryNormalize(null, out var missing));
        Assert.Empty(missing);
    }

    [Fact]
    public void Output_artifact_round_trips_and_retains_three_argument_ABI()
    {
        Assert.NotNull(typeof(ConversationArtifactReference).GetConstructor([typeof(string), typeof(string), typeof(string)]));
        var legacy = new ConversationArtifactReference("old", "text/plain", "old.txt");
        var oldJson = JsonSerializer.Serialize(legacy, ConversationContractsJsonContext.Default.ConversationArtifactReference);
        Assert.DoesNotContain("relativePath", oldJson);
        Assert.DoesNotContain("\"content\"", oldJson);
        var content = new MissionContentReference(Guid.NewGuid(), 100, new string('a', 64), "application/octet-stream", MissionContentKind.Output);
        var artifact = legacy with { ArtifactId = content.ContentId.ToString("N"), ContentType = content.ContentType,
            Content = content, RelativePath = "outputs/" + new string('b', 64) + "/1/result.bin" };
        var json = JsonSerializer.Serialize(artifact, ConversationContractsJsonContext.Default.ConversationArtifactReference);
        Assert.Equal(artifact, JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationArtifactReference));
        var (id, type, name) = legacy;
        Assert.Equal(("old", "text/plain", "old.txt"), (id, type, name));
    }

    [Fact]
    public void Package_assets_round_trip_through_generated_JSON_and_preserve_legacy_ABI()
    {
        var package = TestLaunches.Launch(MissionHandsProfile.NoHands).Package!;
        Assert.NotNull(typeof(DurableMissionPackage).GetConstructor([
            typeof(int), typeof(string), typeof(string), typeof(string), typeof(string), typeof(DurableResolvedExpert[])]));
        var oldJson = JsonSerializer.Serialize(package, ConversationContractsJsonContext.Default.DurableMissionPackage);
        Assert.DoesNotContain("assets", oldJson);
        Assert.True(DurableMissionLaunchComparison.SamePackage(package,
            JsonSerializer.Deserialize(oldJson, ConversationContractsJsonContext.Default.DurableMissionPackage)));
        Assert.True(DurableMissionLaunchComparison.SamePackage(package, package with { Assets = [] }));
        var asset = new DurableMissionAsset("experts/Researcher/data.bin", "application/octet-stream", [0, 255, 128],
            "sha256:" + ConversationBodies.Sha256Hex([0, 255, 128]));
        var withAsset = package with { Assets = [asset] };
        var json = JsonSerializer.Serialize(withAsset, ConversationContractsJsonContext.Default.DurableMissionPackage);
        var restored = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.DurableMissionPackage)!;
        Assert.Equal(asset.Bytes, Assert.Single(restored.Assets!).Bytes);
        Assert.DoesNotContain("executable", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"bytes\":\"AP+A\"", json);
        Assert.True(DurableMissionLaunchComparison.SamePackage(withAsset, restored));
        var legacyJson = json.Replace("\"bytes\":\"AP+A\"", "\"bytes\":\"AP+A\",\"executable\":true", StringComparison.Ordinal);
        Assert.NotEqual(json, legacyJson);
        Assert.True(DurableMissionLaunchComparison.SamePackage(withAsset,
            JsonSerializer.Deserialize(legacyJson, ConversationContractsJsonContext.Default.DurableMissionPackage)));
        Assert.False(DurableMissionLaunchComparison.SamePackage(withAsset, restored with { Assets = [asset with { Bytes = [1] }] }));
    }

    [Fact]
    public void Pinned_model_round_trips_and_participates_in_structural_launch_comparison()
    {
        var legacy = TestLaunches.Launch(MissionHandsProfile.NoHands);
        var oldJson = JsonSerializer.Serialize(legacy, ConversationContractsJsonContext.Default.DurableMissionLaunch);
        Assert.DoesNotContain("\"selection\"", oldJson);
        Assert.DoesNotContain("\"providerSelections\"", oldJson);
        Assert.False(DurableMissionLaunchComparison.SamePackage(legacy.Package, legacy.Package! with { ProviderSelections = [] }));
        var launch = LaunchWithProfiles("Researcher using review", new("anthropic", "claude-opus-5-5"));

        var json = JsonSerializer.Serialize(launch, ConversationContractsJsonContext.Default.DurableMissionLaunch);
        var restored = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.DurableMissionLaunch)!;

        Assert.Equal(new MissionModelSelection("anthropic", "claude-opus-5-5"), restored.Package!.Selection);
        Assert.True(DurableMissionLaunchComparison.SameLaunch(launch, restored));
        Assert.False(DurableMissionLaunchComparison.SameLaunch(launch, restored with { Package = restored.Package with { Selection = null } }));
        var changed = restored with { Package = restored.Package with { Selection = new("openai", "gpt-4o") } };
        Assert.False(DurableMissionLaunchComparison.SameLaunch(launch, changed));
        Assert.False(DurableMissionPackageAdmission.TryValidate(changed, out var reason));
        Assert.Contains("hash", reason);
    }

    [Fact]
    public void Named_selections_round_trip_and_pin_each_name_provider_and_model_regardless_of_order()
    {
        var launch = TestLaunches.MixedLaunch();
        var metadata = ConversationContractsJsonContext.Default.DurableMissionLaunch;
        var json = JsonSerializer.SerializeToElement(launch, metadata);
        var restored = json.Deserialize(metadata)!;
        var package = restored.Package!;
        var entry = json.GetProperty("package").GetProperty("providerSelections")[0];
        Assert.Equal("default", entry.GetProperty("profileName").GetString());
        Assert.Equal(["model", "provider"], entry.GetProperty("selection").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Null(package.Selection);
        Assert.Equal(launch.Package!.ProviderSelections, package.ProviderSelections);
        Assert.True(DurableMissionLaunchComparison.SameLaunch(launch, restored));
        var first = package.ProviderSelections![0];
        var review = package.ProviderSelections[1];
        Assert.True(DurableMissionLaunchComparison.SamePackage(package, package with { ProviderSelections = [review, first] }));
        Assert.False(Matches(null!));
        Assert.False(Matches(review with { ProfileName = "Review" }));
        Assert.False(Matches(review with { Selection = review.Selection with { Provider = "codex-cli" } }));
        Assert.False(Matches(review with { Selection = review.Selection with { Model = "changed" } }));

        bool Matches(MissionProviderSelection entry) =>
            DurableMissionLaunchComparison.SamePackage(package, package with { ProviderSelections = [first, entry] });
    }

    [Fact]
    public void Host_requires_NoHands_and_subscription_pins_for_each_named_profile()
    {
        var launch = TestLaunches.MixedLaunch();
        Assert.True(DurableMissionPackageAdmission.TryValidate(launch, out var validated, out var reason), reason);
        Assert.Equal(new DurableModelSelection("codex-cli", "gpt-6.3-astra"), validated!.SelectedProviders["default"]);
        Assert.Equal(new DurableModelSelection("claude-cli", "claude-opus-5-5"), validated.SelectedProviders["review"]);
        Assert.False(DurableMissionPackageAdmission.TryValidate(launch with { Profile = MissionHandsProfile.ProjectWorkspace }, out reason));
        Assert.Contains("NoHands", reason);
        Assert.False(DurableMissionPackageAdmission.TryValidate(launch with { Profile = MissionHandsProfile.ProjectWorkspaceAndTerminal }, out _));
        Assert.False(DurableMissionPackageAdmission.TryValidate(TestLaunches.MixedLaunch(new("anthropic", "claude-opus-5-5")), out reason));
        Assert.Contains("shape", reason);

        var missing = TestLaunches.Launch(MissionHandsProfile.NoHands, pipeline: "Researcher -> Researcher using another",
            providerSelections: launch.Package!.ProviderSelections);
        Assert.False(DurableMissionPackageAdmission.TryValidate(missing, out reason));
        Assert.Contains("'another' is missing", reason);
    }

    [Fact]
    public void Host_rejects_missing_duplicate_and_null_named_bindings_through_generated_JSON()
    {
        var launch = TestLaunches.MixedLaunch();
        var first = launch.Package!.ProviderSelections![0];
        Reject(null);
        Reject([first]);
        Reject([first, first]);
        Reject([first, null!]);
        Reject([first, new("review", null!)]);

        void Reject(MissionProviderSelection[]? entries)
        {
            var invalid = launch with { Package = launch.Package with { ProviderSelections = entries } };
            var json = JsonSerializer.Serialize(invalid, ConversationContractsJsonContext.Default.DurableMissionLaunch);
            var restored = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.DurableMissionLaunch);
            Assert.False(DurableMissionPackageAdmission.TryValidate(restored, out var reason));
            Assert.Contains("shape", reason);
        }
    }

    [Theory]
    [InlineData("openai", "gpt-4o", true)]
    [InlineData("openai", "gpt-4o-mini", true)]
    [InlineData("openai", "gpt-6-luna", true)]
    [InlineData("anthropic", "claude-haiku-4-5-20251001", true)]
    [InlineData("anthropic", "claude-opus-5-5", true)]
    [InlineData("openai", "claude-opus-5-5", false)]
    [InlineData("anthropic", "gpt-6-luna", false)]
    [InlineData("OpenAI", "gpt-4o", false)]
    [InlineData("anthropic", "claude-sonnet-4-6", false)]
    public void Host_admits_only_supported_pinned_pairs_on_a_single_named_profile(string provider, string model, bool accepted)
    {
        var selection = new MissionModelSelection(provider, model);
        var launch = LaunchWithProfiles("Researcher using review", selection);

        Assert.Equal(accepted, selection.IsSupported());
        Assert.Equal(accepted, DurableMissionPackageAdmission.TryValidate(launch, out var validated, out var reason));
        if (accepted) Assert.Equal(new DurableModelSelection(provider, model), validated!.Input.Selection);
        else Assert.Contains("not supported", reason);
    }

    [Theory]
    [InlineData("Researcher", false, true)]
    [InlineData("Researcher using anthropic", false, true)]
    [InlineData("Researcher using review", false, false)]
    [InlineData("Researcher using anthropic -> Researcher", false, false)]
    [InlineData("Researcher using review -> Researcher", true, false)]
    public void Host_retains_legacy_profile_restrictions_and_rejects_mixed_selected_profiles(string pipeline, bool pinned, bool accepted)
    {
        var launch = LaunchWithProfiles(pipeline, pinned ? new("openai", "gpt-4o") : null);

        Assert.Equal(accepted, DurableMissionPackageAdmission.TryValidate(launch, out _));
    }

    [Theory]
    [InlineData("claude-cli", "claude-opus-5-5")]
    [InlineData("codex-cli", "gpt-6.3-astra")]
    public void Client_inference_requires_NoHands_and_a_valid_immutable_model_pin(string provider, string model)
    {
        var launch = LaunchWithProfiles("Researcher using review", new(provider, model));
        Assert.True(DurableMissionPackageAdmission.TryValidate(launch, out var validated, out var reason), reason);
        Assert.Equal(new DurableModelSelection(provider, model), validated!.Input.Selection);
        Assert.False(DurableMissionPackageAdmission.TryValidate(launch with { Profile = MissionHandsProfile.ProjectWorkspace }, out _));
        Assert.False(DurableMissionPackageAdmission.TryValidate(launch with { Profile = MissionHandsProfile.ProjectWorkspaceAndTerminal }, out _));
        var changed = launch with { Package = launch.Package! with { Selection = new(provider, "changed") } };
        Assert.False(DurableMissionPackageAdmission.TryValidate(changed, out reason));
        Assert.Contains("hash", reason);
        var invalid = LaunchWithProfiles("Researcher", new(provider, "--help"));
        Assert.False(DurableMissionPackageAdmission.TryValidate(invalid, out reason));
        Assert.Contains("shape", reason);
    }

    private static DurableMissionLaunch LaunchWithProfiles(string pipeline, MissionModelSelection? selection) =>
        TestLaunches.Launch(MissionHandsProfile.NoHands, selection, pipeline);

    [Theory]
    [InlineData("valid", true)]
    [InlineData("traversal", false)]
    [InlineData("inputCollision", false)]
    [InlineData("markdownCollision", false)]
    [InlineData("hash", false)]
    public void Host_admission_validates_transported_assets_with_Core(string fault, bool accepted)
    {
        var launch = TestLaunches.Launch(MissionHandsProfile.NoHands);
        var package = launch.Package!;
        var path = fault switch
        {
            "traversal" => "experts/Researcher/../data.bin",
            "inputCollision" => "inputs/data.bin",
            "markdownCollision" => "experts/Researcher/expert.md",
            _ => "experts/Researcher/data.bin",
        };
        var asset = new DurableMissionAsset(path, "application/octet-stream", [0, 255, 128],
            "sha256:" + ConversationBodies.Sha256Hex(fault == "hash" ? [1] : [0, 255, 128]));
        var input = new DurableMissionPackageInput(package.FormatVersion, "", package.MissionSource,
            package.RootMissionName, package.RootInputName, package.ResolvedExperts.Select(expert =>
                new DurableResolvedExpertInput(expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray(),
            [new(asset.Path, asset.ContentType, asset.Bytes, asset.Sha256)]);
        package = package with { Assets = [asset], PackageHash = DurableMissionPackageValidator.ComputeHash(input) };
        Assert.Equal(accepted, DurableMissionPackageAdmission.TryValidate(launch with { Package = package }, out var validated, out var reason));
        if (accepted) Assert.Equal(asset.Bytes, Assert.Single(validated!.Input.Assets!).Bytes);
        else Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void Host_admission_rejects_a_null_asset_from_generated_JSON()
    {
        var launch = TestLaunches.Launch(MissionHandsProfile.NoHands);
        var json = JsonSerializer.Serialize(launch.Package! with { Assets = [null!] },
            ConversationContractsJsonContext.Default.DurableMissionPackage);
        Assert.Contains("\"assets\":[null]", json);
        var package = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.DurableMissionPackage);
        Assert.False(DurableMissionPackageAdmission.TryValidate(launch with { Package = package }, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    private static void AssertRoundTrips<T>(T value)
    {
        var json1 = JsonSerializer.Serialize(value, typeof(T), ConversationContractsJsonContext.Default);
        var deserialized = JsonSerializer.Deserialize(json1, typeof(T), ConversationContractsJsonContext.Default);
        var json2 = JsonSerializer.Serialize(deserialized, typeof(T), ConversationContractsJsonContext.Default);
        Assert.Equal(json1, json2);
    }

    // Deliberately never disposed: the returned JsonElement stays valid only while its parent
    // JsonDocument is alive, and every caller here uses it synchronously within one test method.
    private static JsonElement SampleJson(string json) => JsonDocument.Parse(json).RootElement;

    private static ConversationBodyReference Ref(string text) =>
        ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, text).Reference;

    private static ConversationEvent BuildEvent(ConversationEventKind kind)
    {
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var occurredAt = DateTimeOffset.UtcNow;

        return kind switch
        {
            ConversationEventKind.UserMessage => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 1, kind, ConversationParticipant.User,
                null, "please refactor the parser", null, null, null, occurredAt),

            ConversationEventKind.ParticipantStarted => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 2, kind, ConversationParticipant.Proposer,
                null, null, null, null, null, occurredAt),

            ConversationEventKind.ParticipantMessage => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 3, kind, ConversationParticipant.Proposer,
                1, "here is my proposal", null, null, null, occurredAt),

            ConversationEventKind.RunStatus => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 7, kind, ConversationParticipant.Forge,
                null, null, null, null, ConversationRunStatus.Completed, occurredAt),

            ConversationEventKind.Artifact => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 8, kind, ConversationParticipant.Implementer,
                1, null, null,
                new ConversationArtifactReference("art-1", "text/plain", "output.txt"), null, occurredAt),

            ConversationEventKind.Error => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 9, kind, ConversationParticipant.Forge,
                null, null, "provider request failed", null, null, occurredAt),

            ConversationEventKind.MissionHandsRequested => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 10, kind, ConversationParticipant.Forge,
                null, null, null, null, null, occurredAt,
                new MissionToolRequest(Guid.NewGuid(), conversationId, Guid.NewGuid(), "root", "agent", "call", "read",
                    SampleJson("{}"))),

            ConversationEventKind.MissionHandsAwaiting => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 11, kind, ConversationParticipant.Forge,
                null, null, "Awaiting hands", null, null, occurredAt),

            ConversationEventKind.MissionHandsResult => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 12, kind, ConversationParticipant.Forge,
                null, "done", null, null, null, occurredAt,
                MissionHandsOutcome: MissionToolOutcome.Succeeded),

            ConversationEventKind.MissionHandsCancelled => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 14, kind, ConversationParticipant.Forge,
                null, null, "operator cancelled", null, null, occurredAt,
                MissionHandsOutcome: MissionToolOutcome.Cancelled),

            ConversationEventKind.MissionHandsInFlight => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 15, kind, ConversationParticipant.Forge,
                null, "Mission hands request claimed", null, null, null, occurredAt),

            ConversationEventKind.MissionHandsInterrupted => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 16, kind, ConversationParticipant.Forge,
                null, null, "old Bob could not be proven stopped", null, null, occurredAt,
                MissionHandsOutcome: MissionToolOutcome.Interrupted),

            ConversationEventKind.ParticipantDelta => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 16, kind, ConversationParticipant.Forge,
                1, "Hello, wor", null, null, null, occurredAt),

            ConversationEventKind.ModelRequested => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 17, kind, ConversationParticipant.Forge,
                1, """[{"role":"user","text":"Hello"}]""", null, null, null, occurredAt, StepOrdinal: 1),

            ConversationEventKind.ModelResult => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 18, kind, ConversationParticipant.Forge,
                1, null, "provider request failed", null, null, occurredAt, StepOrdinal: 1),

            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unhandled ConversationEventKind"),
        };
    }

    public static IEnumerable<object[]> AllEventKinds()
        => Enum.GetValues<ConversationEventKind>().Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(AllEventKinds))]
    public void ConversationEvent_RoundTripsForEveryEventKind(ConversationEventKind kind)
        => AssertRoundTrips(BuildEvent(kind));

    [Fact]
    public void ParticipantStartedEvent_OmitsEveryOptionalPayloadField()
    {
        var evt = BuildEvent(ConversationEventKind.ParticipantStarted);
        var json = JsonSerializer.Serialize(evt, typeof(ConversationEvent), ConversationContractsJsonContext.Default);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        foreach (var omitted in new[] { "attempt", "text", "reason", "artifact", "runStatus", "missionHandsRequest", "missionHandsOutcome", "stepOrdinal", "stepLocation" })
        {
            Assert.False(root.TryGetProperty(omitted, out _), $"expected '{omitted}' to be omitted from {json}");
        }

        Assert.True(root.TryGetProperty("kind", out var kindProperty));
        Assert.Equal("participantStarted", kindProperty.GetString());
    }

    [Fact]
    public void UserMessageEvent_OmitsUnusedOptionalPayloadFieldsButKeepsText()
    {
        var evt = BuildEvent(ConversationEventKind.UserMessage);
        var json = JsonSerializer.Serialize(evt, typeof(ConversationEvent), ConversationContractsJsonContext.Default);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("text", out _));
        foreach (var omitted in new[] { "attempt", "reason", "artifact", "runStatus", "missionHandsRequest", "missionHandsOutcome" })
        {
            Assert.False(root.TryGetProperty(omitted, out _), $"expected '{omitted}' to be omitted from {json}");
        }
    }

    [Fact]
    public void ConversationSnapshot_RoundTrips()
        => AssertRoundTrips(new ConversationSnapshot(
            Guid.NewGuid(), Guid.NewGuid(), 12, ConversationRunStatus.WaitingForTool, DateTimeOffset.UtcNow,
            ConversationPurpose.MissionConversation, Guid.NewGuid(), TestLaunches.Launch(MissionHandsProfile.NoHands)));

    [Fact]
    public void ConversationCommand_StartMission_RoundTrips()
        => AssertRoundTrips(new ConversationCommand(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", Ref("Refactor the parser"),
            [new ConversationCapabilityDeclaration("read_file", "Read a mission-relative file", SampleJson("""{"type":"object"}"""))],
            null, Launch: TestLaunches.Launch(MissionHandsProfile.NoHands), TurnId: Guid.NewGuid()));

    [Fact]
    public void ConversationCommand_MemberId_RoundTripsAndIsOmittedWhenAbsent()
    {
        var member = Guid.NewGuid();
        var owned = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", Ref("goal"), [], null, MemberId: member);
        AssertRoundTrips(owned);
        var json = JsonSerializer.Serialize(owned, ConversationContractsJsonContext.Default.ConversationCommand);
        Assert.Contains($"\"memberId\":\"{member}\"", json);
        Assert.Equal(member, JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationCommand)!.MemberId);

        // A historic body (no memberId) still deserializes; the runner logs its segment unsettled.
        var historic = JsonSerializer.Serialize(owned with { MemberId = null }, ConversationContractsJsonContext.Default.ConversationCommand);
        Assert.DoesNotContain("memberId", historic);
        Assert.Null(JsonSerializer.Deserialize(historic, ConversationContractsJsonContext.Default.ConversationCommand)!.MemberId);
    }

    [Fact]
    public void ConversationCommand_MissionInput_RoundTripsAndIsOmittedWhenAbsent()
    {
        var composed = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", Ref("what is my name?"), [], null, MissionInput: Ref(MissionHistoryJson.Serialize(new MissionHistory(
                [new(MissionHistoryRole.User, "my name is Ameer"), new(MissionHistoryRole.Assistant, "Hi Ameer")]))));
        AssertRoundTrips(composed);

        // An older body (no missionInput) is byte-identical to before and deserializes to null.
        var older = JsonSerializer.Serialize(composed with { MissionInput = null }, ConversationContractsJsonContext.Default.ConversationCommand);
        Assert.DoesNotContain("missionInput", older);
        Assert.Null(JsonSerializer.Deserialize(older, ConversationContractsJsonContext.Default.ConversationCommand)!.MissionInput);
    }

    // Phase 58: the MissionInput body format the Host owns (Contracts 0.8.0).

    [Fact]
    public void MissionHistory_SerializesToTheHostFormatAndRoundTrips()
    {
        var history = new MissionHistory(
            [new(MissionHistoryRole.User, "show me Go <hello> & \"quotes\""), new(MissionHistoryRole.Assistant, "வணக்கம்")]);

        var json = MissionHistoryJson.Serialize(history);

        Assert.Equal("""{"messages":[{"role":"user","text":"show me Go <hello> & \"quotes\""},{"role":"assistant","text":"வணக்கம்"}]}""", json);
        Assert.Equal(history.Messages, MissionHistoryJson.Deserialize(json)!.Messages);
    }

    // Phase 53.8: the delta kind's wire name, and the opt-in flag that an older body omits.
    [Fact]
    public void ParticipantDelta_UsesItsWireName_AndIncludeDeltasDefaultsToFalse()
    {
        Assert.Equal("\"participantDelta\"",
            JsonSerializer.Serialize(ConversationEventKind.ParticipantDelta, ConversationContractsJsonContext.Default.ConversationEventKind));

        var conversationId = Guid.NewGuid();
        var optedIn = new ReadConversationEventsRequest(conversationId, 4, IncludeDeltas: true);
        AssertRoundTrips(optedIn);
        Assert.Contains("\"includeDeltas\":true", JsonSerializer.Serialize(optedIn, ConversationContractsJsonContext.Default.ReadConversationEventsRequest));

        var older = JsonSerializer.Deserialize($$"""{"conversationId":"{{conversationId}}","after":4}""",
            ConversationContractsJsonContext.Default.ReadConversationEventsRequest)!;
        Assert.False(older.IncludeDeltas);
    }

    [Fact]
    public void ConversationReply_RoundTripsBodyAndError()
    {
        AssertRoundTrips(new ConversationReply(202, "{\"conversationId\":\"x\"}", null));
        AssertRoundTrips(new ConversationReply(404, null, new ConversationApiError("notFound", "Conversation not found.")));
    }

    [Fact]
    public void ConversationMessageNames_ListTheActiveIngressCommands()
    {
        Assert.Equal([
            "CreateMissionConversation", "CancelMissionTurn", "StageMissionContentChunk", "RenameMissionProject",
            "StartLocalMissionTurn", "AppendLocalRunFact", "RenewLocalRun", "StageLocalRunFactChunk",
        ], ConversationMessageNames.All);
    }

    [Fact]
    public void ConversationCommand_ContinueAfterTool_RoundTrips()
        => AssertRoundTrips(new ConversationCommand(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.ContinueAfterTool,
            "Durable", Ref("Refactor the parser"), [],
            new ConversationToolResultWire(Guid.NewGuid(), Ref("done"), false)));

    [Fact]
    public void ConversationProgress_RoundTrips()
        => AssertRoundTrips(new ConversationProgress(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationEventKind.ParticipantMessage,
            ConversationParticipant.Proposer, 1, Ref("proposal text"), null, null, null, null, null, null,
            DateTimeOffset.UtcNow));

    [Fact]
    public void ConversationArtifactReference_RoundTrips()
        => AssertRoundTrips(new ConversationArtifactReference("art-1", "application/json", "trace.json"));

    [Fact]
    public void ConversationArtifactReference_WithNullFileName_RoundTrips()
        => AssertRoundTrips(new ConversationArtifactReference("art-2", "text/plain", null));

    [Fact]
    public void ConversationCapabilityDeclaration_RoundTrips()
        => AssertRoundTrips(new ConversationCapabilityDeclaration("read_file", "Read a mission-relative file", SampleJson("""{"type":"object"}""")));

    [Theory]
    [MemberData(nameof(CapabilityArrays))]
    public void ConversationCapabilityDeclarationArray_RoundTrips(ConversationCapabilityDeclaration[] capabilities)
        => AssertRoundTrips(capabilities);

    public static IEnumerable<object[]> CapabilityArrays()
    {
        yield return [Array.Empty<ConversationCapabilityDeclaration>()];
        yield return [new ConversationCapabilityDeclaration[]
        {
            new("read_file", "Read a mission-relative file", SampleJson("""{"type":"object"}""")),
        }];
        yield return [new ConversationCapabilityDeclaration[]
        {
            new("read_file", "Read a mission-relative file", SampleJson("""{"type":"object"}""")),
            new("write_file", "Write a mission-relative file", SampleJson("""{"type":"object"}""")),
        }];
    }

    [Fact]
    public void GetConversationRequest_RoundTrips()
        => AssertRoundTrips(new GetConversationRequest(Guid.NewGuid()));

    [Fact]
    public void GetConversationResponse_RoundTrips()
        => AssertRoundTrips(new GetConversationResponse(new ConversationSnapshot(
            Guid.NewGuid(), Guid.NewGuid(), 12, ConversationRunStatus.WaitingForTool, DateTimeOffset.UtcNow,
            ConversationPurpose.MissionConversation, Guid.NewGuid(), TestLaunches.Launch(MissionHandsProfile.NoHands))));

    [Fact]
    public void ReadConversationEventsRequest_RoundTrips()
        => AssertRoundTrips(new ReadConversationEventsRequest(Guid.NewGuid(), 42));

    [Fact]
    public void Query_names_are_distinct_from_command_names()
    {
        Assert.Equal(["GetConversation", "ListMissionConversations", "StreamConversationEvents"], ConversationQueryNames.All);
        Assert.Empty(ConversationQueryNames.All.Intersect(ConversationMessageNames.All));
    }

    public static IEnumerable<object[]> AllParticipants()
        => Enum.GetValues<ConversationParticipant>().Select(v => new object[] { v });

    [Theory]
    [MemberData(nameof(AllParticipants))]
    public void ConversationParticipant_RoundTripsForEveryValue(ConversationParticipant value)
        => AssertRoundTrips(value);

    public static IEnumerable<object[]> AllRunStatuses()
        => Enum.GetValues<ConversationRunStatus>().Select(v => new object[] { v });

    [Theory]
    [MemberData(nameof(AllRunStatuses))]
    public void ConversationRunStatus_RoundTripsForEveryValue(ConversationRunStatus value)
        => AssertRoundTrips(value);

    public static IEnumerable<object[]> AllCommandKinds()
        => Enum.GetValues<ConversationCommandKind>().Select(v => new object[] { v });

    [Theory]
    [MemberData(nameof(AllCommandKinds))]
    public void ConversationCommandKind_RoundTripsForEveryValue(ConversationCommandKind value)
        => AssertRoundTrips(value);

    [Fact]
    public void Enums_SerializeAsCamelCaseStrings()
    {
        Assert.Equal("\"userMessage\"", JsonSerializer.Serialize(ConversationEventKind.UserMessage, typeof(ConversationEventKind), ConversationContractsJsonContext.Default));
        Assert.Equal("\"waitingForTool\"", JsonSerializer.Serialize(ConversationRunStatus.WaitingForTool, typeof(ConversationRunStatus), ConversationContractsJsonContext.Default));
        Assert.Equal("\"continueAfterTool\"", JsonSerializer.Serialize(ConversationCommandKind.ContinueAfterTool, typeof(ConversationCommandKind), ConversationContractsJsonContext.Default));
        Assert.Equal("\"implementer\"", JsonSerializer.Serialize(ConversationParticipant.Implementer, typeof(ConversationParticipant), ConversationContractsJsonContext.Default));
    }

    [Fact]
    public void JsonElement_RoundTripsThroughContext()
        => AssertRoundTrips(SampleJson("""{"path":"mission/notes.md","recursive":true}"""));

    // The grain state row stores ConversationPurpose as a number: each kept member's number is
    // fixed, MissionRun stays the default of an empty state, and the dead ProjectGoal defaults to null.
    [Fact]
    public void PurposeNumbersAreFixed_AndProjectGoalDefaultsToNull()
    {
        Assert.Equal(ConversationPurpose.MissionRun, default(ConversationPurpose));
        Assert.Equal(0, (int)ConversationPurpose.MissionRun);
        Assert.Equal(3, (int)ConversationPurpose.MissionConversation);
        Assert.Equal([ConversationPurpose.MissionRun, ConversationPurpose.MissionConversation], Enum.GetValues<ConversationPurpose>());

        var command = new ConversationCommand(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", Ref("do the work"), [], null);
        Assert.Null(command.ProjectGoal);
        Assert.DoesNotContain("projectGoal", JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand));
    }
}
