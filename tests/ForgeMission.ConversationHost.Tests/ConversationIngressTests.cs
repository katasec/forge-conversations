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
/// a grain call, and every command the Host dispatches to <c>mission-command</c> carries its owner.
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

        // Mission Conversation with hands: create, attach, a turn, the hands lifecycle, cancel.
        var launch = TestLaunches.Launch(MissionHandsProfile.ProjectWorkspace);
        var project = Guid.NewGuid();
        var created = await Send(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(project, Guid.NewGuid(), launch) { ProjectName = "  Original name  " }, Json.CreateMissionConversationRequest);
        Assert.Equal(201, created.Status);
        var missionConversation = InMemoryIngress.Body(created, Json.CreateMissionConversationResponse).ConversationId;
        Assert.Equal(new MissionProjectSummary(project, "Original name"),
            await host.MissionConversationDirectory.ReadProjectNameAsync(TestMembers.Owner, project, default));

        var renamed = await Send(ConversationMessageNames.RenameMissionProject,
            new RenameMissionProjectRequest(project, Guid.NewGuid(), "  Renamed project  "), Json.RenameMissionProjectRequest);
        Assert.Equal(200, renamed.Status);
        Assert.Equal(new MissionProjectSummary(project, "Renamed project"), InMemoryIngress.Body(renamed, Json.MissionProjectSummary));

        var attachment = Guid.NewGuid();
        var session = Guid.NewGuid();
        var attached = await Send(ConversationMessageNames.AttachMissionHands,
            new AttachMissionHandsRequest(missionConversation, attachment, session, launch), Json.AttachMissionHandsRequest);
        Assert.Equal(200, attached.Status);
        Assert.NotNull(InMemoryIngress.Body(attached, Json.MissionHandsResult).AcceptedSequence);

        var turn = await Send(ConversationMessageNames.SubmitMissionTurn,
            new SubmitMissionTurnRequest(missionConversation, Guid.NewGuid(), "hello"), Json.SubmitMissionTurnRequest);
        Assert.Equal(202, turn.Status);
        var accepted = InMemoryIngress.Body(turn, Json.SubmitMissionTurnResponse);
        var blocked = await Send(ConversationMessageNames.SubmitMissionTurn,
            new SubmitMissionTurnRequest(missionConversation, Guid.NewGuid(), "more"), Json.SubmitMissionTurnRequest);
        Assert.Equal(409, blocked.Status);
        Assert.Equal("runAlreadyActive", blocked.Error!.Code);

        var claimed = await Send(ConversationMessageNames.ClaimMissionHandsWork,
            new ClaimMissionHandsWorkRequest(missionConversation, attachment, session), Json.ClaimMissionHandsWorkRequest);
        Assert.Equal(200, claimed.Status);
        Assert.Null(InMemoryIngress.Body(claimed, Json.MissionHandsWorkItem).Request); // Nothing outstanding yet.

        var unknownTool = Guid.NewGuid();
        await AssertHandsConflictAsync(await Send(ConversationMessageNames.SubmitMissionHandsResult,
            new SubmitMissionToolResultRequest(missionConversation, attachment, accepted.TurnAttemptId, Guid.NewGuid(), unknownTool,
                MissionToolOutcome.Succeeded, "x", null), Json.SubmitMissionToolResultRequest));
        await AssertHandsConflictAsync(await Send(ConversationMessageNames.CancelMissionHandsAttempt,
            new CancelMissionHandsAttemptRequest(missionConversation, attachment, accepted.TurnAttemptId, unknownTool, "stop"),
            Json.CancelMissionHandsAttemptRequest));
        await AssertHandsConflictAsync(await Send(ConversationMessageNames.RecoverMissionHandsInFlight,
            new RecoverMissionHandsInFlightRequest(missionConversation, attachment, session), Json.RecoverMissionHandsInFlightRequest));

        var detached = await Send(ConversationMessageNames.DetachMissionHands,
            new DetachMissionHandsRequest(missionConversation, attachment), Json.DetachMissionHandsRequest);
        Assert.Equal(200, detached.Status);

        var cancelled = await Send(ConversationMessageNames.CancelMissionTurn,
            new CancelMissionTurnRequest(missionConversation, accepted.TurnId, accepted.TurnAttemptId, Guid.NewGuid()), Json.CancelMissionTurnRequest);
        Assert.Equal(202, cancelled.Status);
        Assert.Equal(accepted.TurnId, InMemoryIngress.Body(cancelled, Json.CancelMissionTurnResponse).TurnId);

        // Raw AMQP content staging is exercised by MissionInputAdmissionTests, not this JSON DTO path.
        Assert.Equal(ConversationMessageNames.All.Where(name => name != ConversationMessageNames.StageMissionContentChunk)
            .OrderBy(n => n), seen.Distinct().OrderBy(n => n));
        // Exactly one correlated reply per command; chunk acknowledgements (202, no body) are separate.
        Assert.Equal(seen.Count, bus.Replies.Sent.Count(r => r.Reply.BodyJson is not null || r.Reply.Error is not null));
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
    public async Task ARedeliveredCommand_RepliesWithTheSameAcceptanceAndDispatchesOnce()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var request = new SubmitMissionTurnRequest(await host.CreateMissionConversationAsync(), Guid.NewGuid(), "goal");

        var first = await bus.SendAsync(ConversationMessageNames.SubmitMissionTurn, request, Json.SubmitMissionTurnRequest);
        var redelivered = await bus.SendAsync(ConversationMessageNames.SubmitMissionTurn, request, Json.SubmitMissionTurnRequest);

        Assert.Equal(202, first.Status);
        Assert.Equal(first, redelivered);
        Assert.Equal(request.CommandId, Assert.Single(host.Dispatcher.Sent).Command.CommandId);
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

        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task EveryDispatchedMissionCommand_CarriesTheOwningMember()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);

        // A Mission Conversation turn and its hands-result resume (two segments of one run).
        var launch = TestLaunches.Launch(MissionHandsProfile.ProjectWorkspace);
        var conversationId = await host.CreateMissionConversationAsync(launch: launch);
        var address = TestMembers.Address(conversationId);
        var attachment = new AttachMissionHandsRequest(conversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.Equal(200, (await bus.SendAsync(ConversationMessageNames.AttachMissionHands, attachment, Json.AttachMissionHandsRequest)).Status);
        var commandId = Guid.NewGuid();
        var turn = await host.SubmitTurnAsync(conversationId, commandId: commandId);
        var request = new MissionToolRequest(ConversationDeterministicIds.MissionHandsRequest(conversationId, commandId, 0),
            conversationId, commandId, "Durable", "Researcher", "call", "Read", JsonDocument.Parse("{}").RootElement.Clone());
        Assert.Equal(ConversationProgressOutcome.Appended, (await host.GetConversationGrain(address).RecordProgressAsync(
            new ConversationProgressInput(JsonSerializer.Serialize(await fixture.PauseAsync(address, request, turn.TurnAttemptId, "saved"),
                Json.ConversationProgress)))).Outcome);
        Assert.Equal(200, (await bus.SendAsync(ConversationMessageNames.ClaimMissionHandsWork,
            new ClaimMissionHandsWorkRequest(conversationId, attachment.AttachmentId, attachment.ApplicationSessionId), Json.ClaimMissionHandsWorkRequest)).Status);
        Assert.Equal(200, (await bus.SendAsync(ConversationMessageNames.SubmitMissionHandsResult,
            new SubmitMissionToolResultRequest(conversationId, attachment.AttachmentId, commandId, Guid.NewGuid(), request.ToolRequestId,
                MissionToolOutcome.Succeeded, "contents", null), Json.SubmitMissionToolResultRequest)).Status);

        // A turn of a second Mission Conversation.
        await host.StartRunAsync();

        var sent = host.Dispatcher.Sent;
        Assert.Equal(3, sent.Count); // the turn, its hands-result resume, the second conversation's turn.
        Assert.Contains(sent, s => s.Command.Kind == ConversationCommandKind.ContinueAfterTool);
        Assert.All(sent, s =>
        {
            Assert.Equal(TestMembers.Owner, s.Command.MemberId);
            Assert.Equal(TestMembers.Tenant, s.Address.TenantId);
        });
    }

    private static async Task AssertPoisonAsync(InMemoryIngress bus, Azure.Messaging.ServiceBus.ServiceBusReceivedMessage message, string category, string code)
    {
        var (result, reply) = await bus.SendRawAsync(message);
        Assert.Equal(new ConversationIngressResult(ConversationIngressOutcome.DeadLettered, category), result);
        Assert.Equal(400, reply!.Status);
        Assert.Equal(code, reply.Error!.Code);
        Assert.Null(reply.BodyJson);
    }

    private static Task AssertHandsConflictAsync(ConversationReply reply)
    {
        Assert.Equal(409, reply.Status);
        Assert.Equal("missionHandsConflict", reply.Error!.Code);
        return Task.CompletedTask;
    }
}
