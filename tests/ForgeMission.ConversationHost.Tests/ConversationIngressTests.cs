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

        // Legacy conversation: start, a follow-up blocked by the active run, a tool result it awaits.
        var start = await Send(ConversationMessageNames.StartConversation,
            new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), Json.StartConversationRequest);
        Assert.Equal(201, start.Status);
        var conversation = InMemoryIngress.Body(start, Json.StartConversationResponse);
        var toolRequestId = await RequestToolAsync(host, conversation.ConversationId, conversation.RunId);

        var toolResult = await Send(ConversationMessageNames.SubmitToolResult,
            new SubmitToolResultRequest(conversation.ConversationId, Guid.NewGuid(), toolRequestId, "contents", false), Json.SubmitToolResultRequest);
        Assert.Equal(202, toolResult.Status);
        Assert.Equal(ConversationRunStatus.WaitingForTool, InMemoryIngress.Body(toolResult, Json.SubmitToolResultResponse).Status);

        var followup = await Send(ConversationMessageNames.SubmitConversationCommand,
            new SubmitConversationCommandRequest(conversation.ConversationId, Guid.NewGuid(), "more"), Json.SubmitConversationCommandRequest);
        Assert.Equal(409, followup.Status);
        Assert.Equal("commandConflict", followup.Error!.Code);

        // Project Mission: container, then one run.
        var projectId = Guid.NewGuid();
        var container = await Send(ConversationMessageNames.CreateProjectMissionContainer,
            new CreateProjectMissionContainerRequest(projectId, ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "goal"),
            Json.CreateProjectMissionContainerRequest);
        Assert.Equal(201, container.Status);
        var containerId = InMemoryIngress.Body(container, Json.CreateProjectMissionContainerResponse).ContainerId;
        var run = await Send(ConversationMessageNames.StartProjectMissionRun,
            new StartProjectMissionRunRequest(containerId, Guid.NewGuid(), ProjectMissionNames.Naive, "task"), Json.StartProjectMissionRunRequest);
        Assert.Equal(202, run.Status);
        Assert.Equal(containerId, InMemoryIngress.Body(run, Json.StartProjectMissionRunResponse).ContainerId);

        // Mission Conversation with hands: create, attach, a turn, the hands lifecycle, cancel, retry.
        var launch = TestLaunches.Launch(MissionHandsProfile.ProjectWorkspace);
        var created = await Send(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(projectId, Guid.NewGuid(), launch), Json.CreateMissionConversationRequest);
        Assert.Equal(201, created.Status);
        var missionConversation = InMemoryIngress.Body(created, Json.CreateMissionConversationResponse).ConversationId;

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

        var claimed = await Send(ConversationMessageNames.ClaimMissionHandsWork,
            new ClaimMissionHandsWorkRequest(missionConversation, attachment, session), Json.ClaimMissionHandsWorkRequest);
        Assert.Equal(200, claimed.Status);
        Assert.Null(InMemoryIngress.Body(claimed, Json.MissionHandsWorkItem).Request); // Nothing outstanding yet.

        var unknownTool = Guid.NewGuid();
        await AssertHandsConflictAsync(await Send(ConversationMessageNames.BeginMissionHandsConfirmation,
            new BeginMissionHandsConfirmationRequest(missionConversation, attachment, unknownTool), Json.BeginMissionHandsConfirmationRequest));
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

        var retried = await Send(ConversationMessageNames.RetryMissionTurn,
            new RetryMissionTurnRequest(missionConversation, accepted.TurnId, Guid.NewGuid()), Json.RetryMissionTurnRequest);
        Assert.Equal(202, retried.Status);
        Assert.Equal(accepted.TurnId, InMemoryIngress.Body(retried, Json.SubmitMissionTurnResponse).TurnId);

        // Hidden evaluation.
        var evaluation = TestLaunches.Evaluation(projectId);
        var evaluated = await Send(ConversationMessageNames.StartEvaluation, evaluation, Json.StartEvaluationRequest);
        Assert.Equal(202, evaluated.Status);
        // B13: the reply carries ids and status only; the projection is a query.
        var evaluationReply = InMemoryIngress.Body(evaluated, Json.StartEvaluationResponse);
        Assert.Equal(evaluation.EvaluationResultId, evaluationReply.EvaluationResultId);
        Assert.Equal(ConversationDeterministicIds.EvaluationConversation(evaluation.EvaluationResultId), evaluationReply.ConversationId);

        // Raw AMQP content staging is exercised by MissionInputAdmissionTests, not this JSON DTO path.
        Assert.Equal(ConversationMessageNames.All.Where(name => name != ConversationMessageNames.StageMissionContentChunk)
            .OrderBy(n => n), seen.Distinct().OrderBy(n => n));
        // Exactly one correlated reply per command; chunk acknowledgements (202, no body) are separate.
        Assert.Equal(seen.Count, bus.Replies.Sent.Count(r => r.Reply.BodyJson is not null || r.Reply.Error is not null));
    }

    [Fact]
    public async Task ARedeliveredCommand_RepliesWithTheSameAcceptanceAndDispatchesOnce()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var request = new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []);

        var first = await bus.SendAsync(ConversationMessageNames.StartConversation, request, Json.StartConversationRequest);
        var redelivered = await bus.SendAsync(ConversationMessageNames.StartConversation, request, Json.StartConversationRequest);

        Assert.Equal(first, redelivered);
        Assert.Single(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task PoisonMessages_AreDeadLetteredWithoutAGrainCall_AndTheEdgeGetsA400()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var valid = BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(
            new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), Json.StartConversationRequest));

        await AssertPoisonAsync(bus, InMemoryIngress.Message(valid, ConversationMessageNames.StartConversation, member: null), "missingMember", "memberRequired");
        await AssertPoisonAsync(bus, InMemoryIngress.Message(valid, ConversationMessageNames.StartConversation, Guid.Empty), "missingMember", "memberRequired");
        await AssertPoisonAsync(bus, InMemoryIngress.Message(valid, "DropDatabase", TestMembers.Owner), "unknownMessage", "unknownMessage");
        await AssertPoisonAsync(bus, InMemoryIngress.Message(valid, messageName: null, TestMembers.Owner), "unknownMessage", "unknownMessage");
        await AssertPoisonAsync(bus, InMemoryIngress.Message(BinaryData.FromString("not json"), ConversationMessageNames.StartConversation, TestMembers.Owner),
            "invalidBody", "invalidRequest");

        var (noSession, reply) = await bus.SendRawAsync(
            InMemoryIngress.Message(valid, ConversationMessageNames.StartConversation, TestMembers.Owner, replySession: null));
        Assert.Equal(new ConversationIngressResult(ConversationIngressOutcome.DeadLettered, "missingReplySession"), noSession);
        Assert.Null(reply);

        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task EveryDispatchedMissionCommand_CarriesTheOwningMember()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);

        // A legacy start and its tool-result resume (two segments of one run).
        var start = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.StartConversation,
            new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), Json.StartConversationRequest), Json.StartConversationResponse);
        var toolRequestId = await RequestToolAsync(host, start.ConversationId, start.RunId);
        Assert.Equal(202, (await bus.SendAsync(ConversationMessageNames.SubmitToolResult,
            new SubmitToolResultRequest(start.ConversationId, Guid.NewGuid(), toolRequestId, "contents", false), Json.SubmitToolResultRequest)).Status);

        // A Project run, a Mission Conversation turn, and an evaluation.
        var projectId = Guid.NewGuid();
        var container = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.CreateProjectMissionContainer,
            new CreateProjectMissionContainerRequest(projectId, ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "goal"),
            Json.CreateProjectMissionContainerRequest), Json.CreateProjectMissionContainerResponse);
        Assert.Equal(202, (await bus.SendAsync(ConversationMessageNames.StartProjectMissionRun,
            new StartProjectMissionRunRequest(container.ContainerId, Guid.NewGuid(), ProjectMissionNames.Janus, "task"),
            Json.StartProjectMissionRunRequest)).Status);
        var missionConversation = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(projectId, Guid.NewGuid(), TestLaunches.Launch(MissionHandsProfile.NoHands)),
            Json.CreateMissionConversationRequest), Json.CreateMissionConversationResponse);
        Assert.Equal(202, (await bus.SendAsync(ConversationMessageNames.SubmitMissionTurn,
            new SubmitMissionTurnRequest(missionConversation.ConversationId, Guid.NewGuid(), "hello"), Json.SubmitMissionTurnRequest)).Status);
        Assert.Equal(202, (await bus.SendAsync(ConversationMessageNames.StartEvaluation,
            TestLaunches.Evaluation(projectId), Json.StartEvaluationRequest)).Status);

        var sent = host.Dispatcher.Sent;
        Assert.Equal(5, sent.Count); // start, its tool-result resume, the Project run, the turn, the evaluation.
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

    /// <summary>Records a runner tool request on the owner's conversation, as the progress queue would.</summary>
    internal static async Task<Guid> RequestToolAsync(ConversationHostInstance host, Guid conversationId, Guid runId)
    {
        var toolRequestId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var arguments = await host.PutAsync(TestMembers.Address(conversationId), eventId, ConversationBodyFields.Arguments,
            """{"path":"mission/notes.md"}""");
        var requested = new ConversationProgress(
            eventId, conversationId, runId, ConversationEventKind.ToolRequested,
            ConversationParticipant.Implementer, 1, null, null, null,
            new ConversationToolRequestWire(toolRequestId, "read_file", arguments), null, null, null, DateTimeOffset.UtcNow);
        await host.GetConversationGrain(TestMembers.Address(conversationId))
            .RecordProgressAsync(new ConversationProgressInput(JsonSerializer.Serialize(requested, Json.ConversationProgress)));
        return toolRequestId;
    }
}
