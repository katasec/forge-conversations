using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging;
using ForgeMission.ConversationHost.Messaging.Ingress;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 54 Task 8a end to end inside the Host: body chunks on both queues, intake before any grain
/// call, typed rejections, hydration back to the unchanged client JSON, and the member-scoped body
/// route (B6, B7, B10, B11).
/// </summary>
[Collection("Azurite")]
public class ConversationBodyIntakeTests(AzuriteFixture fixture)
{
    private static readonly string Tenant = TestMembers.Tenant;

    // ── Progress queue ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ProgressChunks_OutOfOrderAndRedelivered_ThenTheFact_AppendsTheHydratedMessage()
    {
        await using var host = await fixture.StartHostAsync();
        var (address, runId) = await StartRunAsync(host);
        var handler = new ConversationProgressHandler(host.GrainFactory, host.Bodies);
        var eventId = Guid.NewGuid();
        var answer = string.Concat(Enumerable.Repeat("answer-", 60_000)); // ~420 KB: three chunks
        var body = ConversationBodies.Create(eventId, ConversationBodyFields.Text, answer);
        var chunks = TestBodies.ProgressChunks(body, address.ConversationId, Tenant).ToArray();

        foreach (var chunk in chunks.Reverse().Append(chunks[2]))
            Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(chunk, default)).Outcome);
        var fact = Progress(eventId, address, runId, ConversationEventKind.ParticipantMessage, body.Reference);
        Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(Message(fact), default)).Outcome);
        // The identical fact redelivered is already recorded.
        Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(Message(fact), default)).Outcome);

        var events = await fixture.HydrateAsync(address, await host.GetConversationGrain(address).ReadAfterAsync(0));
        Assert.Equal(answer, Assert.Single(events, e => e.Kind == ConversationEventKind.ParticipantMessage).Text);
    }

    [Fact]
    public async Task ProgressFact_WithAMissingChunk_FailsTheRunWithAnError_AndIsRejected()
    {
        await using var host = await fixture.StartHostAsync();
        var (address, runId) = await StartRunAsync(host);
        var handler = new ConversationProgressHandler(host.GrainFactory, host.Bodies);
        var eventId = Guid.NewGuid();
        var body = ConversationBodies.Create(eventId, ConversationBodyFields.Text, new string('m', 300_000));
        await handler.HandleAsync(TestBodies.ProgressChunks(body, address.ConversationId, Tenant).First(), default);

        var result = await handler.HandleAsync(Message(Progress(eventId, address, runId, ConversationEventKind.ParticipantMessage, body.Reference)), default);

        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, result.Outcome);
        var events = await fixture.HydrateAsync(address, await host.GetConversationGrain(address).ReadAfterAsync(0));
        Assert.DoesNotContain(events, e => e.EventId == eventId);
        var error = Assert.Single(events, e => e.Kind == ConversationEventKind.Error);
        Assert.Contains("incomplete", error.Reason, StringComparison.Ordinal);
        Assert.Equal(ConversationRunStatus.Failed, events[^1].RunStatus);
    }

    [Fact]
    public async Task ProgressFact_ReusingAnEventIdWithADifferentBody_IsRejected_WithoutFailingTheRun()
    {
        await using var host = await fixture.StartHostAsync();
        var (address, runId) = await StartRunAsync(host);
        var handler = new ConversationProgressHandler(host.GrainFactory, host.Bodies);
        var eventId = Guid.NewGuid();
        var first = ConversationBodies.Create(eventId, ConversationBodyFields.Text, "first answer");
        var second = ConversationBodies.Create(eventId, ConversationBodyFields.Text, "a different answer");
        foreach (var chunk in TestBodies.ProgressChunks(first, address.ConversationId, Tenant))
            await handler.HandleAsync(chunk, default);
        await handler.HandleAsync(Message(Progress(eventId, address, runId, ConversationEventKind.ParticipantMessage, first.Reference)), default);

        foreach (var chunk in TestBodies.ProgressChunks(second, address.ConversationId, Tenant))
            await handler.HandleAsync(chunk, default);
        var result = await handler.HandleAsync(Message(Progress(eventId, address, runId, ConversationEventKind.ParticipantMessage, second.Reference)), default);

        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, result.Outcome);
        var events = await fixture.HydrateAsync(address, await host.GetConversationGrain(address).ReadAfterAsync(0));
        Assert.Equal("first answer", Assert.Single(events, e => e.EventId == eventId).Text);
        Assert.DoesNotContain(events, e => e.Kind == ConversationEventKind.Error);
    }

    [Fact]
    public async Task ProgressFact_WhoseBodyIsNotOwnedByIt_OrIsOverFourMiB_FailsTheRun()
    {
        await using var host = await fixture.StartHostAsync();
        var (address, runId) = await StartRunAsync(host);
        var handler = new ConversationProgressHandler(host.GrainFactory, host.Bodies);
        var foreign = await fixture.BodyAsync(address, "someone else's body"); // a random owner

        var result = await handler.HandleAsync(Message(Progress(Guid.NewGuid(), address, runId, ConversationEventKind.ParticipantMessage, foreign)), default);

        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, result.Outcome);
        Assert.Contains("does not belong", result.Reason, StringComparison.Ordinal);
        var eventId = Guid.NewGuid();
        var oversized = ConversationBodies.Create(eventId, ConversationBodyFields.Text, "x").Reference with { Utf8Bytes = ConversationBodyLimits.MaxBodyBytes + 1 };
        Assert.Equal(ConversationProgressHandlingOutcome.Rejected,
            (await handler.HandleAsync(Message(Progress(eventId, address, runId, ConversationEventKind.ParticipantMessage, oversized)), default)).Outcome);
    }

    /// <summary>B6 (amended): the producer chooses a chunk's MessageId and the Host never checks it
    /// — the edge sends a fresh id per chunk so ingress duplicate detection cannot drop a retry.</summary>
    [Fact]
    public async Task ProgressChunksWithArbitraryMessageIds_AreStaged_AndTheFactApplies()
    {
        await using var host = await fixture.StartHostAsync();
        var (address, runId) = await StartRunAsync(host);
        var handler = new ConversationProgressHandler(host.GrainFactory, host.Bodies);
        var eventId = Guid.NewGuid();
        var text = new string('p', 300_000);
        var body = ConversationBodies.Create(eventId, ConversationBodyFields.Text, text);

        foreach (var chunk in TestBodies.ProgressChunks(body, address.ConversationId, Tenant))
            Assert.Equal(ConversationProgressHandlingOutcome.Applied,
                (await handler.HandleAsync(Rebuild(chunk, messageId: Guid.NewGuid().ToString()), default)).Outcome);
        Assert.Equal(ConversationProgressHandlingOutcome.Applied,
            (await handler.HandleAsync(Message(Progress(eventId, address, runId, ConversationEventKind.ParticipantMessage, body.Reference)), default)).Outcome);

        var events = await fixture.HydrateAsync(address, await host.GetConversationGrain(address).ReadAfterAsync(0));
        Assert.Equal(text, events.Single(e => e.EventId == eventId).Text);
    }

    [Fact]
    public async Task IngressChunksWithFreshMessageIds_AreStaged_EvenWhenAClientRetryResendsThem()
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = await host.CreateMissionConversationAsync();
        var bus = new InMemoryIngress(host);
        var extraction = ConversationIngressBodies.SubmitMissionTurn(new SubmitMissionTurnRequest(conversationId, Guid.NewGuid(), new string('q', 250_000)))!;

        // The edge's first attempt and a client retry: the same chunks, each time under fresh ids.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            foreach (var chunk in TestBodies.IngressChunks(extraction.Bodies.Single(), conversationId, TestMembers.Owner))
            {
                var fresh = ServiceBusModelFactory.ServiceBusReceivedMessage(body: chunk.Body, messageId: Guid.NewGuid().ToString(),
                    replyToSessionId: chunk.ReplyToSessionId, properties: chunk.ApplicationProperties.ToDictionary());
                var (result, reply) = await bus.SendRawAsync(fresh);
                Assert.Equal(ConversationIngressOutcome.Replied, result.Outcome);
                Assert.Equal(202, reply!.Status);
            }
            var (_, accepted) = await bus.SendRawAsync(CommandMessage(extraction.Command, Json.SubmitMissionTurnIngress, ConversationMessageNames.SubmitMissionTurn));
            Assert.Equal(202, accepted!.Status);
        }
        Assert.Single(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task InvalidChunkEnvelopes_AreDiscarded_AndADeadLetteredChunkRecordsNothing()
    {
        var handler = new ConversationProgressHandler(new ThrowingGrainFactory(), fixture.BodyStore());
        var conversationId = Guid.NewGuid();
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, "chunked");
        var valid = TestBodies.ProgressChunks(body, conversationId, Tenant).Single();

        var wrongLength = Rebuild(valid, bytes: Encoding.UTF8.GetBytes("chunk"));
        var tooLarge = Rebuild(valid, bodyBytes: ConversationBodyLimits.MaxBodyBytes + 1);
        var badIndex = Rebuild(valid, chunkIndex: 1);
        foreach (var poison in new[] { wrongLength, tooLarge, badIndex })
        {
            var result = await handler.HandleAsync(poison, default);
            Assert.Equal(ConversationProgressHandlingOutcome.Discarded, result.Outcome);
            Assert.Equal(nameof(ConversationProgressUnaddressableCategory.InvalidChunk), result.Reason);
        }

        var deadLetter = await new ConversationProgressDeadLetterHandler(new ThrowingGrainFactory()).HandleAsync(valid, default);
        Assert.True(deadLetter.WasAddressable);
        Assert.Null(deadLetter.ErrorFactOutcome);
    }

    // ── Ingress queue ───────────────────────────────────────────────────────────

    [Fact]
    public async Task IngressChunks_AreEachAcknowledged_ThenTheCommandCarriesReferences()
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = await host.CreateMissionConversationAsync();
        var bus = new InMemoryIngress(host);
        var request = new SubmitMissionTurnRequest(conversationId, Guid.NewGuid(), new string('q', 250_000));
        var extraction = ConversationIngressBodies.SubmitMissionTurn(request)!;

        var chunks = TestBodies.IngressChunks(extraction.Bodies.Single(), conversationId, TestMembers.Owner).ToArray();
        Assert.Equal(2, chunks.Length);
        foreach (var chunk in chunks.Reverse())
        {
            var (result, reply) = await bus.SendRawAsync(chunk);
            Assert.Equal(ConversationIngressOutcome.Replied, result.Outcome);
            Assert.Equal(new ConversationReply(202, null, null), reply);
        }
        var (_, accepted) = await bus.SendRawAsync(CommandMessage(extraction.Command, Json.SubmitMissionTurnIngress, ConversationMessageNames.SubmitMissionTurn));

        Assert.Equal(202, accepted!.Status);
        var sent = Assert.Single(host.Dispatcher.Sent, s => s.Command.Kind == ConversationCommandKind.StartMission).Command;
        Assert.True(ConversationBodies.Same(extraction.Command.Text, sent.Goal));
    }

    [Theory]
    [InlineData(ConversationMessageNames.SubmitMissionTurn, false)]
    [InlineData(ConversationMessageNames.SubmitMissionTurn, true)]
    [InlineData(ConversationMessageNames.StartLocalMissionTurn, false)]
    public async Task IngressStartWithAMissingChunkIs400BodyIncompleteAndAddsNoRun(string name, bool hostedActive)
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = await host.CreateMissionConversationAsync(launch:
            TestLaunches.Launch(MissionHandsProfile.NoHands, new("claude-cli", "claude-opus-5-5")));
        if (hostedActive)
            await host.SubmitTurnAsync(conversationId);
        var bus = new InMemoryIngress(host);
        var extraction = ConversationIngressBodies.SubmitMissionTurn(new SubmitMissionTurnRequest(conversationId, Guid.NewGuid(), new string('q', 250_000)))!;
        await bus.SendRawAsync(TestBodies.IngressChunks(extraction.Bodies.Single(), conversationId, TestMembers.Owner).First());

        var (result, reply) = await bus.SendRawAsync(CommandMessage(extraction.Command, Json.SubmitMissionTurnIngress, name));

        Assert.Equal(ConversationIngressOutcome.Replied, result.Outcome);
        Assert.Equal(400, reply!.Status);
        Assert.Equal("bodyIncomplete", reply.Error!.Code);
        Assert.Equal(hostedActive ? 2 : 0,
            (await host.GetConversationGrain(TestMembers.Address(conversationId)).ReadAfterAsync(0)).EventJson.Length);
        Assert.Equal(hostedActive ? 1 : 0, host.Dispatcher.Sent.Count);
    }

    [Fact]
    public async Task IngressCommand_RetriedWithTheSameBody_IsTheSameAcceptance_AndWithADifferentBodyIs409()
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = await host.CreateMissionConversationAsync();
        var bus = new InMemoryIngress(host);
        var commandId = Guid.NewGuid();
        var request = new SubmitMissionTurnRequest(conversationId, commandId, "hello");

        var first = await bus.SendAsync(ConversationMessageNames.SubmitMissionTurn, request, Json.SubmitMissionTurnRequest);
        var retry = await bus.SendAsync(ConversationMessageNames.SubmitMissionTurn, request, Json.SubmitMissionTurnRequest);
        var changed = await bus.SendAsync(ConversationMessageNames.SubmitMissionTurn, request with { Text = "goodbye" }, Json.SubmitMissionTurnRequest);

        Assert.Equal(202, first.Status);
        Assert.Equal(first.BodyJson, retry.BodyJson);
        Assert.Equal(409, changed.Status);
        Assert.Equal("commandConflict", changed.Error!.Code);
        Assert.Single(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task IngressCommand_WithAForeignOrOversizedOrBlankBody_Is400()
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = await host.CreateMissionConversationAsync();
        var bus = new InMemoryIngress(host);
        var address = TestMembers.Address(conversationId);

        var foreign = new SubmitMissionTurnIngress(conversationId, Guid.NewGuid(), await fixture.BodyAsync(address, "not owned"));
        var oversizedCommand = Guid.NewGuid();
        var oversized = new SubmitMissionTurnIngress(conversationId, oversizedCommand,
            ConversationBodies.Create(oversizedCommand, ConversationBodyFields.Text, "x").Reference with { Utf8Bytes = ConversationBodyLimits.MaxBodyBytes + 1 });
        var blank = ConversationIngressBodies.SubmitMissionTurn(new SubmitMissionTurnRequest(conversationId, Guid.NewGuid(), "   "))!;
        foreach (var body in blank.Bodies)
            await fixture.StoreAsync(address, body);

        foreach (var command in new[] { foreign, oversized, blank.Command })
        {
            var (_, reply) = await bus.SendRawAsync(CommandMessage(command, Json.SubmitMissionTurnIngress, ConversationMessageNames.SubmitMissionTurn));
            Assert.Equal(400, reply!.Status);
            Assert.Equal("invalidRequest", reply.Error!.Code);
        }
        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task IngressChunk_WithABadEnvelope_Is400AndDeadLettered()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, "chunk");
        var valid = TestBodies.IngressChunks(body, Guid.NewGuid(), TestMembers.Owner).Single();
        var properties = valid.ApplicationProperties.ToDictionary();
        properties.Remove(ConversationBodyChunkProperties.ConversationId);
        var noConversation = ServiceBusModelFactory.ServiceBusReceivedMessage(body: valid.Body, messageId: valid.MessageId,
            replyToSessionId: valid.ReplyToSessionId, properties: properties);

        var (result, reply) = await bus.SendRawAsync(noConversation);

        Assert.Equal(ConversationIngressOutcome.DeadLettered, result.Outcome);
        Assert.Equal(400, reply!.Status);
    }

    // ── Hydration and the body route ──────────────────────────────────────────

    [Fact]
    public async Task HydratedSseAndEvents_EqualThePreChangeInlineJson()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = TestMembers.Client(host);
        var (address, runId) = await StartRunAsync(host);
        var eventId = Guid.NewGuid();
        var text = "a reply with \"quotes\" and ünïcode " + new string('r', 40_000);
        var errorId = Guid.NewGuid();
        await host.GetConversationGrain(address).RecordProgressAsync(new ConversationProgressInput(Serialize(
            Progress(eventId, address, runId, ConversationEventKind.ParticipantMessage, await host.TextAsync(address, eventId, text)))));
        await host.GetConversationGrain(address).RecordProgressAsync(new ConversationProgressInput(Serialize(
            Progress(errorId, address, runId, ConversationEventKind.Error, null) with
            {
                Reason = await host.PutAsync(address, errorId, ConversationBodyFields.Reason, "provider said no"),
            })));

        var served = (await ConversationApiEndpoints.HandleReadConversationEventsAsync(TestMembers.Owner,
            new ReadConversationEventsRequest(address.ConversationId, 2), host.GrainFactory, host.Hydrator)).Events!;
        var sse = await ReadSseAsync(client, address.ConversationId, after: 2, count: 2);

        // What 0.6.0 stored inline: the same event with the body text in place.
        var message = served[0];
        var expected = new ConversationEvent(eventId, 1, address.ConversationId, runId, message.Sequence,
            ConversationEventKind.ParticipantMessage, ConversationParticipant.Naive, 1, text, null, null, null,
            message.OccurredAtUtc);
        Assert.Equal(Serialize(expected), Serialize(message));
        Assert.Equal(Serialize(expected), sse[0]);
        Assert.Equal("provider said no", served[1].Reason);
        Assert.Equal(Serialize(served[1]), sse[1]);
    }

    [Fact]
    public async Task BodyRoute_ServesTheMembersOwnCommittedBody_AndNothingElse()
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = Guid.NewGuid();
        var address = TestMembers.Address(conversationId);
        var grain = host.GetConversationGrain(address);
        var accepted = await fixture.StartRunAsync(grain, address);
        var cancel = new MissionConversationCancelInput(Guid.NewGuid(), accepted.TurnId!.Value, accepted.RunId!.Value);
        Assert.Equal(ConversationRunStatus.Interrupted, (await grain.CancelMissionConversationTurnAsync(cancel)).Acceptance?.Status);
        var reference = await host.PutAsync(address, Guid.NewGuid(), ConversationBodyFields.Goal, "the goal ✓");
        var staged = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Goal, "staged only");
        await TestBodies.StageAsync(host.Bodies, address, staged);

        using var owner = TestMembers.Client(host, caller: TestConversationReadAuth.Runner);
        using var other = TestMembers.Client(host, TestMembers.Other, TestConversationReadAuth.Runner);
        var read = await owner.GetAsync(ConversationBodies.Route(conversationId, reference.BodyId));

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(Encoding.UTF8.GetBytes("the goal ✓"), await read.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(ConversationBodies.Route(conversationId, reference.BodyId))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(ConversationBodies.Route(conversationId, Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(ConversationBodies.Route(conversationId, staged.Reference.BodyId))).StatusCode);
        using var anonymous = new HttpClient { BaseAddress = host.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(ConversationBodies.Route(conversationId, reference.BodyId))).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunnerBodyRouteRequiresAnAdmittedHostedRun(bool local)
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        await TestRuns.CreateAsync(grain, TestLaunches.Launch(MissionHandsProfile.NoHands, new("claude-cli", "claude-opus-5-5")));
        var start = Guid.NewGuid();
        var reference = await host.PutAsync(address, start, ConversationBodyFields.Text, "goal");
        if (local)
        {
            var result = await grain.StartLocalMissionTurnAsync(new(start,
                ForgeMission.ConversationHost.Persistence.ConversationBodyJson.Serialize(reference)));
            Assert.Equal(ConversationCommandOutcome.Accepted, result.Outcome);
        }

        using var runner = TestMembers.Client(host, caller: TestConversationReadAuth.Runner);
        Assert.Equal(HttpStatusCode.NotFound, (await runner.GetAsync(ConversationBodies.Route(address.ConversationId, reference.BodyId))).StatusCode);
    }

    [Fact]
    public async Task HandsClaim_RepliesStatusOnly_AndTheWorkQueryServesTheHydratedArguments()
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var launch = TestLaunches.Launch(MissionHandsProfile.ProjectWorkspace);
        var commandId = Guid.NewGuid();
        var runId = (await fixture.StartRunAsync(grain, address, launch: launch, commandId: commandId)).RunId;
        var attachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        var bus = new InMemoryIngress(host);
        Assert.Equal(200, (await bus.SendAsync(ConversationMessageNames.AttachMissionHands, attachment, Json.AttachMissionHandsRequest)).Status);
        var arguments = """{"file_path":"notes.md","content":"large"}""";
        var request = new MissionToolRequest(ConversationDeterministicIds.MissionHandsRequest(address.ConversationId, commandId, 0),
            address.ConversationId, commandId, "Durable", "Researcher", "call", "Write", JsonDocument.Parse(arguments).RootElement.Clone());
        Assert.Equal(ConversationProgressOutcome.Appended, (await grain.RecordProgressAsync(new ConversationProgressInput(
            Serialize(await fixture.PauseAsync(address, request, runId, "saved"))))).Outcome);

        var claimed = await bus.SendAsync(ConversationMessageNames.ClaimMissionHandsWork,
            new ClaimMissionHandsWorkRequest(address.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId), Json.ClaimMissionHandsWorkRequest);

        var claim = InMemoryIngress.Body(claimed, Json.ClaimMissionHandsWorkResponse);
        Assert.Equal(new ClaimMissionHandsWorkResponse(MissionHandsStatus.InFlight, null, request.ToolRequestId), claim);
        Assert.DoesNotContain("notes.md", claimed.BodyJson, StringComparison.Ordinal);
        using var client = TestMembers.Client(host);
        var work = await (await client.PostAsJsonAsync("/mission-hands/work",
            new GetMissionHandsWorkRequest(address.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId),
            Json.GetMissionHandsWorkRequest)).Content.ReadFromJsonAsync(Json.MissionHandsWorkItem);
        Assert.Equal(MissionHandsStatus.InFlight, work!.Status);
        Assert.True(JsonElement.DeepEquals(request.Arguments, work.Request!.Arguments));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;

    private async Task<(ConversationAddress Address, Guid RunId)> StartRunAsync(ConversationHostInstance host)
    {
        var address = TestRuns.NewAddress();
        return (address, (await fixture.StartRunAsync(host, address)).RunId!.Value);
    }

    private static ConversationProgress Progress(Guid eventId, ConversationAddress address, Guid runId, ConversationEventKind kind,
        ConversationBodyReference? text) =>
        new(eventId, address.ConversationId, runId, kind, ConversationParticipant.Naive, 1, text, null, null, null, null, null, null,
            DateTimeOffset.UtcNow);

    private static ServiceBusReceivedMessage Message(ConversationProgress progress) => ServiceBusModelFactory.ServiceBusReceivedMessage(
        body: BinaryData.FromString(Serialize(progress)), messageId: progress.EventId.ToString("N"),
        sessionId: progress.ConversationId.ToString("N"), properties: new Dictionary<string, object> { ["tenant_id"] = Tenant });

    private static ServiceBusReceivedMessage CommandMessage<T>(T command, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string name) =>
        InMemoryIngress.Message(BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(command, type)), name, TestMembers.Owner);

    private static ServiceBusReceivedMessage Rebuild(ServiceBusReceivedMessage chunk, string? messageId = null, byte[]? bytes = null,
        int? bodyBytes = null, int? chunkIndex = null)
    {
        var properties = chunk.ApplicationProperties.ToDictionary();
        if (bodyBytes is { } size)
            properties[ConversationBodyChunkProperties.BodyBytes] = size;
        if (chunkIndex is { } index)
            properties[ConversationBodyChunkProperties.ChunkIndex] = index;
        return ServiceBusModelFactory.ServiceBusReceivedMessage(body: bytes is null ? chunk.Body : BinaryData.FromBytes(bytes),
            messageId: messageId ?? chunk.MessageId, sessionId: chunk.SessionId, properties: properties);
    }

    private static string Serialize(ConversationProgress progress) => JsonSerializer.Serialize(progress, Json.ConversationProgress);

    private static string Serialize(ConversationEvent @event) => JsonSerializer.Serialize(@event, Json.ConversationEvent);

    /// <summary>The data lines of the first <paramref name="count"/> SSE events after <paramref name="after"/>.</summary>
    private static async Task<List<string>> ReadSseAsync(HttpClient client, Guid conversationId, long after, int count)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/conversations/{conversationId}/events?after={after}"),
            HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var data = new List<string>();
        while (data.Count < count && await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
                data.Add(line["data: ".Length..]);
        }
        return data;
    }
}
