using System.Text.Json;
using ForgeMission.Conversations.Contracts;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Core.Runtime;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Round-trips every durable conversation contract type through
/// <see cref="ConversationContractsJsonContext"/> only — the actual wire format Host and (from
/// Task 7) Client Runtime share. A round trip is proved by re-serializing the deserialized value
/// and comparing JSON text rather than record equality, because <see cref="JsonElement"/> fields
/// (<see cref="ConversationToolRequest.Arguments"/>, <see cref="ConversationCapabilityDeclaration.InputSchema"/>)
/// have reference-based default equality even when their content is identical.</summary>
public class ConversationContractsRoundTripTests
{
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
                null, "please refactor the parser", null, null, null, null, null, null, occurredAt),

            ConversationEventKind.ParticipantStarted => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 2, kind, ConversationParticipant.Proposer,
                null, null, null, null, null, null, null, null, occurredAt),

            ConversationEventKind.ParticipantMessage => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 3, kind, ConversationParticipant.Proposer,
                1, "here is my proposal", null, null, null, null, null, null, occurredAt),

            ConversationEventKind.Approval => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 4, kind, ConversationParticipant.Approver,
                1, null, null, new ConversationApproval(ConversationApprovalOutcome.Approved, "looks good"),
                null, null, null, null, occurredAt),

            ConversationEventKind.ToolRequested => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 5, kind, ConversationParticipant.Implementer,
                1, null, null, null,
                new ConversationToolRequest(Guid.NewGuid(), "read_file", SampleJson("""{"path":"mission/notes.md"}""")),
                null, null, null, occurredAt),

            ConversationEventKind.ToolResult => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 6, kind, ConversationParticipant.Forge,
                1, null, null, null, null,
                new ConversationToolResult(Guid.NewGuid(), "file contents here", false),
                null, null, occurredAt),

            ConversationEventKind.RunStatus => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 7, kind, ConversationParticipant.Forge,
                null, null, null, null, null, null, null, ConversationRunStatus.Completed, occurredAt),

            ConversationEventKind.Artifact => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 8, kind, ConversationParticipant.Implementer,
                1, null, null, null, null, null,
                new ConversationArtifactReference("art-1", "text/plain", "output.txt"), null, occurredAt),

            ConversationEventKind.Error => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 9, kind, ConversationParticipant.Forge,
                null, null, "provider request failed", null, null, null, null, null, occurredAt),

            ConversationEventKind.MissionHandsRequested => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 10, kind, ConversationParticipant.Forge,
                null, null, null, null, null, null, null, null, occurredAt,
                new MissionToolRequest(Guid.NewGuid(), conversationId, Guid.NewGuid(), "root", "agent", "call", "read",
                    SampleJson("{}"))),

            ConversationEventKind.MissionHandsAwaiting => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 11, kind, ConversationParticipant.Forge,
                null, null, "Awaiting hands", null, null, null, null, null, occurredAt),

            ConversationEventKind.MissionHandsResult => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 12, kind, ConversationParticipant.Forge,
                null, "done", null, null, null, null, null, null, occurredAt,
                MissionHandsOutcome: MissionToolOutcome.Succeeded),

            ConversationEventKind.MissionHandsAwaitingToolConfirmation => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 13, kind, ConversationParticipant.Forge,
                null, "Awaiting local confirmation", null, null, null, null, null, null, occurredAt),

            ConversationEventKind.MissionHandsCancelled => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 14, kind, ConversationParticipant.Forge,
                null, null, "operator cancelled", null, null, null, null, null, occurredAt,
                MissionHandsOutcome: MissionToolOutcome.Cancelled),

            ConversationEventKind.MissionHandsInFlight => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 15, kind, ConversationParticipant.Forge,
                null, "Mission hands request claimed", null, null, null, null, null, null, occurredAt),

            ConversationEventKind.MissionHandsInterrupted => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 16, kind, ConversationParticipant.Forge,
                null, null, "old Bob could not be proven stopped", null, null, null, null, null, occurredAt,
                MissionHandsOutcome: MissionToolOutcome.Interrupted),

            ConversationEventKind.ParticipantDelta => new ConversationEvent(
                Guid.NewGuid(), 1, conversationId, runId, 16, kind, ConversationParticipant.Forge,
                1, "Hello, wor", null, null, null, null, null, null, occurredAt),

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

        foreach (var omitted in new[] { "attempt", "text", "reason", "approval", "toolRequest", "toolResult", "artifact", "runStatus" })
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
        foreach (var omitted in new[] { "attempt", "reason", "approval", "toolRequest", "toolResult", "artifact", "runStatus" })
        {
            Assert.False(root.TryGetProperty(omitted, out _), $"expected '{omitted}' to be omitted from {json}");
        }
    }

    [Fact]
    public void ConversationSnapshot_RoundTrips()
        => AssertRoundTrips(new ConversationSnapshot(
            Guid.NewGuid(), "Janus", Guid.NewGuid(), 12,
            ConversationRunStatus.WaitingForTool, Guid.NewGuid(), DateTimeOffset.UtcNow));

    [Fact]
    public void ConversationCommand_StartMission_RoundTrips()
        => AssertRoundTrips(new ConversationCommand(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Janus", Ref("Refactor the parser"),
            [new ConversationCapabilityDeclaration("read_file", "Read a mission-relative file", SampleJson("""{"type":"object"}"""))],
            null));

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
    public void ConversationMessageNames_ListsEighteenDistinctCommands()
    {
        Assert.Equal(18, ConversationMessageNames.All.Count);
        Assert.Equal(18, ConversationMessageNames.All.Distinct().Count());
    }

    [Fact]
    public void ConversationCommand_ContinueAfterTool_RoundTrips()
        => AssertRoundTrips(new ConversationCommand(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.ContinueAfterTool,
            "Janus", Ref("Refactor the parser"), [],
            new ConversationToolResultWire(Guid.NewGuid(), Ref("done"), false)));

    [Fact]
    public void ConversationProgress_RoundTrips()
        => AssertRoundTrips(new ConversationProgress(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationEventKind.ParticipantMessage,
            ConversationParticipant.Proposer, 1, Ref("proposal text"), null, null, null, null, null, null,
            DateTimeOffset.UtcNow));

    [Fact]
    public void ConversationApproval_RoundTrips()
        => AssertRoundTrips(new ConversationApproval(ConversationApprovalOutcome.RevisionRequested, "needs tests"));

    [Fact]
    public void ConversationToolRequest_RoundTrips()
        => AssertRoundTrips(new ConversationToolRequest(Guid.NewGuid(), "write_file", SampleJson("""{"path":"a.txt","content":"hi"}""")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConversationToolResult_RoundTrips(bool isError)
        => AssertRoundTrips(new ConversationToolResult(Guid.NewGuid(), "result content", isError));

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
    public void StartConversationRequest_RoundTrips()
        => AssertRoundTrips(new StartConversationRequest(
            Guid.NewGuid(), "Janus", "Refactor the parser",
            [new ConversationCapabilityDeclaration("read_file", "Read a mission-relative file", SampleJson("""{"type":"object"}"""))]));

    [Fact]
    public void StartConversationResponse_RoundTrips()
        => AssertRoundTrips(new StartConversationResponse(Guid.NewGuid(), Guid.NewGuid(), 1, ConversationRunStatus.Queued));

    [Fact]
    public void SubmitConversationCommandRequest_RoundTrips()
        => AssertRoundTrips(new SubmitConversationCommandRequest(Guid.NewGuid(), Guid.NewGuid(), "one more thing"));

    [Fact]
    public void SubmitConversationCommandResponse_RoundTrips()
        => AssertRoundTrips(new SubmitConversationCommandResponse(Guid.NewGuid(), Guid.NewGuid(), 2, ConversationRunStatus.Running));

    [Fact]
    public void SubmitToolResultRequest_RoundTrips()
        => AssertRoundTrips(new SubmitToolResultRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "tool output", false));

    [Fact]
    public void SubmitToolResultResponse_RoundTrips()
        => AssertRoundTrips(new SubmitToolResultResponse(Guid.NewGuid(), Guid.NewGuid(), 3, ConversationRunStatus.Running));

    [Fact]
    public void GetConversationRequest_RoundTrips()
        => AssertRoundTrips(new GetConversationRequest(Guid.NewGuid()));

    [Fact]
    public void GetConversationResponse_RoundTrips()
        => AssertRoundTrips(new GetConversationResponse(new ConversationSnapshot(
            Guid.NewGuid(), "Janus", Guid.NewGuid(), 12, ConversationRunStatus.WaitingForTool, Guid.NewGuid(), DateTimeOffset.UtcNow)));

    [Fact]
    public void ReadConversationEventsRequest_RoundTrips()
        => AssertRoundTrips(new ReadConversationEventsRequest(Guid.NewGuid(), 42));

    [Fact]
    public void ListProjectRunsRequest_RoundTrips()
    {
        AssertRoundTrips(new ListProjectRunsRequest(Guid.NewGuid(), 40, 12));
        AssertRoundTrips(new ListProjectRunsRequest(Guid.NewGuid(), null, null));
    }

    [Fact]
    public void GetProjectRunRequest_RoundTrips()
        => AssertRoundTrips(new GetProjectRunRequest(Guid.NewGuid(), Guid.NewGuid()));

    [Fact]
    public void ListProjectRunEventsRequest_RoundTrips()
    {
        AssertRoundTrips(new ListProjectRunEventsRequest(Guid.NewGuid(), Guid.NewGuid(), 3, 9));
        AssertRoundTrips(new ListProjectRunEventsRequest(Guid.NewGuid(), Guid.NewGuid(), 0, null));
    }

    [Fact]
    public void GetProjectCommandRequest_RoundTrips()
        => AssertRoundTrips(new GetProjectCommandRequest(Guid.NewGuid(), Guid.NewGuid()));

    [Fact]
    public void Query_names_are_distinct_from_command_names()
    {
        Assert.Equal(10, ConversationQueryNames.All.Count);
        Assert.Contains(ConversationQueryNames.GetMissionContent, ConversationQueryNames.All);
        Assert.Equal(ConversationQueryNames.All.Count, ConversationQueryNames.All.Distinct().Count());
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

    public static IEnumerable<object[]> AllApprovalOutcomes()
        => Enum.GetValues<ConversationApprovalOutcome>().Select(v => new object[] { v });

    [Theory]
    [MemberData(nameof(AllApprovalOutcomes))]
    public void ConversationApprovalOutcome_RoundTripsForEveryValue(ConversationApprovalOutcome value)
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
        Assert.Equal("\"revisionRequested\"", JsonSerializer.Serialize(ConversationApprovalOutcome.RevisionRequested, typeof(ConversationApprovalOutcome), ConversationContractsJsonContext.Default));
        Assert.Equal("\"continueAfterTool\"", JsonSerializer.Serialize(ConversationCommandKind.ContinueAfterTool, typeof(ConversationCommandKind), ConversationContractsJsonContext.Default));
        Assert.Equal("\"implementer\"", JsonSerializer.Serialize(ConversationParticipant.Implementer, typeof(ConversationParticipant), ConversationContractsJsonContext.Default));
    }

    [Fact]
    public void JsonElement_RoundTripsThroughContext()
        => AssertRoundTrips(SampleJson("""{"path":"mission/notes.md","recursive":true}"""));

    // --- 43.20 task 2 -------------------------------------------------------------------------

    [Fact]
    public void AProjectControlSnapshotAndNullRunFacts_RoundTrip()
    {
        var conversationId = Guid.NewGuid();

        AssertRoundTrips(new ConversationSnapshot(
            conversationId, "MissionControl", null, 2, ConversationRunStatus.Queued, null,
            DateTimeOffset.UtcNow, ConversationPurpose.ProjectControl));

        AssertRoundTrips(new ConversationCommand(
            Guid.NewGuid(), conversationId, null, ConversationCommandKind.StartMission,
            "MissionControl", Ref("narrow the scope"), [], null, Ref("Ship a todos API")));

        AssertRoundTrips(new ConversationProgress(
            Guid.NewGuid(), conversationId, null, ConversationEventKind.ParticipantMessage,
            ConversationParticipant.MissionControl, null, Ref("What would done look like?"), null,
            null, null, null, null, null, DateTimeOffset.UtcNow));
    }

    // The defaults are the backward-compatibility hinge: MissionRun must be ordinal 0 so a
    // checkpoint persisted before the field existed keeps meaning "Janus run", and ProjectGoal must
    // default to null so every existing Janus construction site stays correct without being edited.
    [Fact]
    public void TheAdditiveDefaults_AreMissionRunAndANullProjectGoal()
    {
        Assert.Equal(ConversationPurpose.MissionRun, default(ConversationPurpose));
        Assert.Equal(0, (int)ConversationPurpose.MissionRun);

        var janusCommand = new ConversationCommand(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Janus", Ref("do the work"), [], null);
        Assert.Null(janusCommand.ProjectGoal);
    }

    // The two purposes serialize as exact complements, and the Janus shape is unchanged: it still
    // carries runId and simply omits the new optional projectGoal under WhenWritingNull.
    [Fact]
    public void MissionRunJsonKeepsRunIdAndOmitsProjectGoal_WhileProjectControlJsonIsTheComplement()
    {
        var missionRun = JsonSerializer.Serialize(
            new ConversationCommand(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
                "Janus", Ref("do the work"), [], null),
            ConversationContractsJsonContext.Default.ConversationCommand);

        var projectControl = JsonSerializer.Serialize(
            new ConversationCommand(
                Guid.NewGuid(), Guid.NewGuid(), null, ConversationCommandKind.StartMission,
                "MissionControl", Ref("narrow the scope"), [], null, Ref("Ship a todos API")),
            ConversationContractsJsonContext.Default.ConversationCommand);

        Assert.Contains("\"runId\"", missionRun);
        Assert.DoesNotContain("projectGoal", missionRun);

        Assert.DoesNotContain("\"runId\"", projectControl);
        Assert.Contains("\"projectGoal\"", projectControl);
    }
}
