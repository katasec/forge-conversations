using System.Net;
using System.Text;
using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging.Ingress;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 52.1 Task 5: every Conversation command round-trips over <c>conversation-ingress</c> →
/// <c>conversation-reply</c> (in memory, against a live test Host), poison is dead-lettered without
/// a grain call, and replies stay correlated to the request.
/// </summary>
[Collection("Azurite")]
public class ConversationIngressTests(AzuriteFixture fixture)
{
    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;

    [Fact]
    public async Task EveryJsonDtoCommand_RoundTripsOverTheBus_WithItsUnchangedResponseDto()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var seen = new List<string>();

        async Task<ConversationReply> Send<T>(string name, T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        {
            seen.Add(name);
            return await bus.SendAsync(name, body, type);
        }

        var launch = TestLaunches.LocalLaunch();
        var project = Guid.NewGuid();
        var created = await Send(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(project, Guid.NewGuid(), launch) { ProjectName = "  Original name  " }, Json.CreateMissionConversationRequest);
        Assert.Equal(201, created.Status);
        var localConversation = InMemoryIngress.Body(created, Json.CreateMissionConversationResponse).ConversationId;
        Assert.Equal(new MissionProjectSummary(project, "Original name"),
            await host.MissionConversationDirectory.ReadProjectNameAsync(TestMembers.Owner, project, default));

        var renamed = await Send(ConversationMessageNames.RenameMissionProject,
            new RenameMissionProjectRequest(project, Guid.NewGuid(), "  Renamed project  "), Json.RenameMissionProjectRequest);
        Assert.Equal(200, renamed.Status);
        Assert.Equal(new MissionProjectSummary(project, "Renamed project"), InMemoryIngress.Body(renamed, Json.MissionProjectSummary));

        var start = new SubmitMissionTurnRequest(localConversation, Guid.NewGuid(), "local goal");
        var localReply = await Send(ConversationMessageNames.StartLocalMissionTurn, start, Json.SubmitMissionTurnRequest);
        Assert.Equal(202, localReply.Status);
        var local = InMemoryIngress.Body(localReply, Json.StartLocalMissionTurnResponse);
        Assert.Equal(ConversationRunStatus.Running, local.Status);
        Assert.Equal(localReply, await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn, start, Json.SubmitMissionTurnRequest));
        var renewal = new RenewLocalRunRequest(localConversation, local.TurnAttemptId, 1);
        var renewed = await Send(ConversationMessageNames.RenewLocalRun, renewal, Json.RenewLocalRunRequest);
        Assert.Equal(200, renewed.Status);
        Assert.Equal(1, InMemoryIngress.Body(renewed, Json.LocalRunLease).RenewalNumber);
        var localAnswer = new string('x', ConversationBodyLimits.ChunkBytes + 1);
        var fact = new AppendLocalRunFactRequest(localConversation, local.TurnAttemptId, 1, new LocalRunSucceeded(localAnswer));
        var completed = await Send(ConversationMessageNames.AppendLocalRunFact, fact, Json.AppendLocalRunFactRequest);
        Assert.Equal(200, completed.Status);
        Assert.Equal(ConversationRunStatus.Completed, InMemoryIngress.Body(completed, Json.LocalRunFactReceipt).Status);
        var beforeReplay = bus.Replies.Sent.Count;
        Assert.Equal(completed, await bus.SendAsync(ConversationMessageNames.AppendLocalRunFact, fact, Json.AppendLocalRunFactRequest));
        Assert.Equal(beforeReplay + 1, bus.Replies.Sent.Count);
        var address = TestMembers.Address(localConversation);
        var events = await fixture.HydrateAsync(address, await host.GetConversationGrain(address).ReadAfterAsync(0));
        Assert.Equal(localAnswer, events[^2].Text);
        var cancel = new CancelMissionTurnRequest(localConversation, local.TurnId, local.TurnAttemptId, Guid.NewGuid());
        var cancelled = await Send(ConversationMessageNames.CancelMissionTurn, cancel, Json.CancelMissionTurnRequest);
        Assert.Equal(202, cancelled.Status);
        Assert.Equal(ConversationRunStatus.Completed, InMemoryIngress.Body(cancelled, Json.CancelMissionTurnResponse).Status);

        Assert.Equal(ConversationMessageNames.All.Where(name => name is not
                (ConversationMessageNames.StageMissionContentChunk or ConversationMessageNames.StageLocalRunFactChunk))
            .OrderBy(n => n), seen.Distinct().OrderBy(n => n));
        // Exactly one correlated reply per command; chunk acknowledgements (202, no body) are separate.
        Assert.Equal(seen.Count + 2, bus.Replies.Sent.Count(r => r.Reply.BodyJson is not null || r.Reply.Error is not null));
    }

    [Fact]
    public async Task LocalIngressRejectsMissingMemberInvalidHeaderAndOrdinalAndCrossMemberAccess()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var conversation = await host.CreateMissionConversationAsync(launch:
            TestLaunches.Launch(MissionHandsProfile.NoHands, new("codex-cli", "gpt-6.3-astra")));
        var start = await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn,
            new SubmitMissionTurnRequest(conversation, Guid.NewGuid(), "goal"), Json.SubmitMissionTurnRequest);
        var accepted = InMemoryIngress.Body(start, Json.StartLocalMissionTurnResponse);
        var request = new AppendLocalRunFactRequest(conversation, accepted.TurnAttemptId, 1, new LocalRunSucceeded("answer"));
        var extracted = ConversationIngressBodies.AppendLocalRunFact(request)!;
        var body = Assert.Single(extracted.Bodies);
        var chunk = new StageLocalRunFactChunk(conversation, accepted.TurnAttemptId, 1, extracted.Command.FactHeader, 0, 1, body.Utf8);

        var missing = await bus.SendRawAsync(TestBodies.LocalFactChunkMessage(chunk, null));
        Assert.Equal("memberRequired", missing.Reply?.Error?.Code);
        var invalid = await bus.SendRawAsync(TestBodies.LocalFactChunkMessage(chunk, TestMembers.Owner,
            properties => properties[LocalRunFactChunkProperties.FactHeader] = """{"kind":"runSucceeded","unexpected":1}"""));
        Assert.Equal(ConversationIngressOutcome.DeadLettered, invalid.Result.Outcome);
        Assert.Equal(400, invalid.Reply?.Status);
        var oversized = await bus.SendRawAsync(TestBodies.LocalFactChunkMessage(chunk, TestMembers.Owner,
            properties => properties[LocalRunFactChunkProperties.FactHeader] = new string('x', LocalRunFactChunkProperties.MaxPropertyBytes + 1)));
        Assert.Equal(413, oversized.Reply?.Status);
        var empty = await bus.SendRawAsync(TestBodies.LocalFactChunkMessage(chunk with { ConversationId = Guid.Empty }, TestMembers.Owner));
        Assert.Equal(400, empty.Reply?.Status);
        var zero = await bus.SendRawAsync(TestBodies.LocalFactChunkMessage(chunk with { Ordinal = 0 }, TestMembers.Owner));
        Assert.Equal(400, zero.Reply?.Status);
        var gap = await bus.SendRawAsync(TestBodies.LocalFactChunkMessage(chunk with { Ordinal = 2 }, TestMembers.Owner));
        Assert.Equal(409, gap.Reply?.Status);
        var other = await bus.SendRawAsync(TestBodies.LocalFactChunkMessage(chunk, TestMembers.Other));
        Assert.Equal(404, other.Reply?.Status);
        var noConversation = await bus.SendAsync(ConversationMessageNames.RenewLocalRun,
            new RenewLocalRunRequest(Guid.Empty, accepted.TurnAttemptId, 1), Json.RenewLocalRunRequest);
        Assert.Equal(400, noConversation.Status);
        Assert.Null(await host.Bodies.ReadRawAsync(TestMembers.Address(conversation), body.Reference.BodyId, default));
    }

    [Fact]
    public async Task RetiredHostedStartIsDeadLetteredAndLeavesThePendingLocalFactIntact()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var conversation = await host.CreateMissionConversationAsync(launch:
            TestLaunches.Launch(MissionHandsProfile.NoHands, new("claude-cli", "claude-opus-5-5")));
        var start = await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn,
            new SubmitMissionTurnRequest(conversation, Guid.NewGuid(), "goal"), Json.SubmitMissionTurnRequest);
        var accepted = InMemoryIngress.Body(start, Json.StartLocalMissionTurnResponse);
        var fact = new AppendLocalRunFactRequest(conversation, accepted.TurnAttemptId, 1, new LocalRunSucceeded("local text"));
        var extraction = ConversationIngressBodies.AppendLocalRunFact(fact)!;
        var local = Assert.Single(extraction.Bodies);
        var chunk = Assert.Single(TestBodies.LocalFactChunks(local, extraction.Command, TestMembers.Owner));
        Assert.Equal(202, (await bus.SendRawAsync(chunk)).Reply?.Status);

        var factId = ConversationDeterministicIds.LocalRunFact(accepted.TurnAttemptId, 1);
        var legacy = new SubmitMissionTurnRequest(conversation, factId, "legacy text");
        var legacyBody = Assert.Single(ConversationIngressBodies.SubmitMissionTurn(legacy)!.Bodies);
        Assert.NotEqual(local.Reference.BodyId, legacyBody.Reference.BodyId);
        var hostedBody = BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(
            ConversationIngressBodies.SubmitMissionTurn(legacy)!.Command, Json.SubmitMissionTurnIngress));
        await AssertPoisonAsync(bus, InMemoryIngress.Message(hostedBody, ConversationMessageNames.SubmitMissionTurn, TestMembers.Owner),
            "unknownMessage", "unknownMessage");
        var address = TestMembers.Address(conversation);
        Assert.Null(await host.Bodies.ReadRawAsync(address, legacyBody.Reference.BodyId, default));

        var payload = BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(extraction.Command, Json.AppendLocalRunFactIngress));
        var (_, completion) = await bus.SendRawAsync(InMemoryIngress.Message(payload, ConversationMessageNames.AppendLocalRunFact, TestMembers.Owner));
        Assert.Equal(200, completion?.Status);
        Assert.Equal("local text", await host.Bodies.ReadAsync(address, local.Reference, default));
    }

    [Fact]
    public async Task LocalStartAfterAnAcceptedTurnDoesNotCommitTheSecondInput()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var conversation = await host.CreateMissionConversationAsync(launch:
            TestLaunches.Launch(MissionHandsProfile.NoHands, new("claude-cli", "claude-opus-5-5")));
        var first = new SubmitMissionTurnRequest(conversation, Guid.NewGuid(), "first");
        Assert.Equal(202, (await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn, first, Json.SubmitMissionTurnRequest)).Status);

        var second = new SubmitMissionTurnRequest(conversation, Guid.NewGuid(), "second");
        var staged = Assert.Single(ConversationIngressBodies.SubmitMissionTurn(second)!.Bodies);
        var rejected = await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn, second, Json.SubmitMissionTurnRequest);
        Assert.Equal(409, rejected.Status);
        Assert.Equal("commandConflict", rejected.Error?.Code);
        Assert.Null(await host.Bodies.ReadRawAsync(TestMembers.Address(conversation), staged.Reference.BodyId, default));
    }

    [Fact]
    public async Task ProjectNames_RejectInvalidCreateBeforeAdmissionAndScopeRenameToItsMember()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var project = Guid.NewGuid();
        var request = new CreateMissionConversationRequest(project, Guid.NewGuid(), TestLaunches.Launch(MissionHandsProfile.NoHands));

        var invalid = await bus.SendAsync(ConversationMessageNames.CreateMissionConversation, request with { ProjectName = " " },
            Json.CreateMissionConversationRequest);
        Assert.Equal(400, invalid.Status);
        Assert.Equal(new ConversationApiError("invalidRequest", MissionProjectName.InvalidMessage), invalid.Error);
        var id = ConversationDeterministicIds.MissionConversation(request.CommandId);
        using var owner = TestMembers.Client(host, TestMembers.Owner, TestConversationReadAuth.Viewer);
        using var response = await owner.GetAsync($"/conversations/{id}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        var legacy = await bus.SendAsync(ConversationMessageNames.CreateMissionConversation, request, Json.CreateMissionConversationRequest);
        Assert.Equal(201, legacy.Status);
        Assert.Null((await host.MissionConversationDirectory.ReadProjectNameAsync(TestMembers.Owner, project, default)).Name);
        var seeded = await bus.SendAsync(ConversationMessageNames.CreateMissionConversation,
            request with { CommandId = Guid.NewGuid(), ProjectName = "  Seeded name  " }, Json.CreateMissionConversationRequest);
        Assert.Equal(201, seeded.Status);

        var rename = new RenameMissionProjectRequest(project, Guid.NewGuid(), "Other member");
        var foreign = await bus.SendAsync(ConversationMessageNames.RenameMissionProject, rename, Json.RenameMissionProjectRequest, Guid.NewGuid());
        Assert.Equal(404, foreign.Status);
        Assert.Equal("notFound", foreign.Error!.Code);
        var invalidRename = await bus.SendAsync(ConversationMessageNames.RenameMissionProject, rename with { Name = "Line\nbreak" },
            Json.RenameMissionProjectRequest);
        Assert.Equal(400, invalidRename.Status);
        Assert.Equal(new ConversationApiError("invalidRequest", MissionProjectName.InvalidMessage), invalidRename.Error);
        Assert.Equal(new MissionProjectSummary(project, "Seeded name"),
            await host.MissionConversationDirectory.ReadProjectNameAsync(TestMembers.Owner, project, default));
    }

    [Fact]
    public async Task ProjectRename_ConflictingReplayReturns409AndKeepsTheAcceptedName()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var project = Guid.NewGuid();
        await host.CreateMissionConversationAsync(projectId: project);
        var request = new RenameMissionProjectRequest(project, Guid.NewGuid(), "First");

        var accepted = await bus.SendAsync(ConversationMessageNames.RenameMissionProject, request, Json.RenameMissionProjectRequest);
        Assert.Equal(200, accepted.Status);
        var replay = await bus.SendAsync(ConversationMessageNames.RenameMissionProject,
            request with { Name = " First " }, Json.RenameMissionProjectRequest);
        Assert.Equal(accepted, replay);
        var conflict = await bus.SendAsync(ConversationMessageNames.RenameMissionProject,
            request with { Name = "Second" }, Json.RenameMissionProjectRequest);
        Assert.Equal(409, conflict.Status);
        Assert.Equal("commandConflict", conflict.Error!.Code);
        Assert.Equal(new MissionProjectSummary(project, "First"),
            await host.MissionConversationDirectory.ReadProjectNameAsync(TestMembers.Owner, project, default));
    }

    [Fact]
    public async Task ARedeliveredCommand_RepliesWithTheSameAcceptance()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var request = new SubmitMissionTurnRequest(await host.CreateMissionConversationAsync(), Guid.NewGuid(), "goal");

        var first = await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn, request, Json.SubmitMissionTurnRequest);
        var redelivered = await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn, request, Json.SubmitMissionTurnRequest);

        Assert.Equal(202, first.Status);
        Assert.Equal(first, redelivered);
    }

    [Fact]
    public async Task RetiredHandsCommands_AreDeadLetteredAsUnknown()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        string[] retired = [
            ConversationMessageNames.AttachMissionHands, ConversationMessageNames.DetachMissionHands,
            ConversationMessageNames.SubmitMissionHandsResult, ConversationMessageNames.ClaimMissionHandsWork,
            ConversationMessageNames.CancelMissionHandsAttempt, ConversationMessageNames.RecoverMissionHandsInFlight,
        ];

        foreach (var name in retired)
            await AssertPoisonAsync(bus, InMemoryIngress.Message(BinaryData.FromString("{}"), name, TestMembers.Owner),
                "unknownMessage", "unknownMessage");
    }

    [Fact]
    public async Task PoisonMessages_AreDeadLetteredWithoutAGrainCall_AndTheEdgeGetsA400()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var valid = BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(
            new CancelMissionTurnRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), Json.CancelMissionTurnRequest));

        await AssertPoisonAsync(bus, InMemoryIngress.Message(valid, ConversationMessageNames.CancelMissionTurn, member: null), "missingMember", "memberRequired");
        await AssertPoisonAsync(bus, InMemoryIngress.Message(valid, ConversationMessageNames.CancelMissionTurn, Guid.Empty), "missingMember", "memberRequired");
        await AssertPoisonAsync(bus, InMemoryIngress.Message(valid, "DropDatabase", TestMembers.Owner), "unknownMessage", "unknownMessage");
        await AssertPoisonAsync(bus, InMemoryIngress.Message(valid, messageName: null, TestMembers.Owner), "unknownMessage", "unknownMessage");
        await AssertPoisonAsync(bus, InMemoryIngress.Message(BinaryData.FromString("not json"), ConversationMessageNames.CancelMissionTurn, TestMembers.Owner),
            "invalidBody", "invalidRequest");

        var (noSession, reply) = await bus.SendRawAsync(
            InMemoryIngress.Message(valid, ConversationMessageNames.CancelMissionTurn, TestMembers.Owner, replySession: null));
        Assert.Equal(new ConversationIngressResult(ConversationIngressOutcome.DeadLettered, "missingReplySession"), noSession);
        Assert.Null(reply);

    }

    private static async Task AssertPoisonAsync(InMemoryIngress bus, Azure.Messaging.ServiceBus.ServiceBusReceivedMessage message, string category, string code)
    {
        var (result, reply) = await bus.SendRawAsync(message);
        Assert.Equal(new ConversationIngressResult(ConversationIngressOutcome.DeadLettered, category), result);
        Assert.Equal(400, reply!.Status);
        Assert.Equal(code, reply.Error!.Code);
        Assert.Null(reply.BodyJson);
    }
}
