using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging;
using ForgeMission.ConversationHost.Messaging.Ingress;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Local start intake through ingress and replay of the stored historical body shapes.
/// </summary>
[Collection("Azurite")]
public class ConversationBodyIntakeTests(AzuriteFixture fixture)
{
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
            var (_, accepted) = await bus.SendRawAsync(CommandMessage(extraction.Command, Json.SubmitMissionTurnIngress, ConversationMessageNames.StartLocalMissionTurn));
            Assert.Equal(202, accepted!.Status);
        }
    }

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
        var (_, accepted) = await bus.SendRawAsync(CommandMessage(extraction.Command, Json.SubmitMissionTurnIngress, ConversationMessageNames.StartLocalMissionTurn));

        Assert.Equal(202, accepted!.Status);
        var address = TestMembers.Address(conversationId);
        var saved = await host.EventStore.FindByEventIdAsync(address, request.CommandId, default);
        var command = JsonSerializer.Deserialize(saved!.AcceptedCommandJson!, Json.ConversationCommand)!;
        Assert.True(ConversationBodies.Same(extraction.Command.Text, command.Goal));
    }

    [Fact]
    public async Task IngressStartWithAMissingChunkIs400BodyIncompleteAndAddsNoRun()
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = await host.CreateMissionConversationAsync(launch:
            TestLaunches.Launch(MissionHandsProfile.NoHands, new("claude-cli", "claude-opus-5-5")));
        var bus = new InMemoryIngress(host);
        var extraction = ConversationIngressBodies.SubmitMissionTurn(new SubmitMissionTurnRequest(conversationId, Guid.NewGuid(), new string('q', 250_000)))!;
        await bus.SendRawAsync(TestBodies.IngressChunks(extraction.Bodies.Single(), conversationId, TestMembers.Owner).First());

        var (result, reply) = await bus.SendRawAsync(CommandMessage(extraction.Command, Json.SubmitMissionTurnIngress, ConversationMessageNames.StartLocalMissionTurn));

        Assert.Equal(ConversationIngressOutcome.Replied, result.Outcome);
        Assert.Equal(400, reply!.Status);
        Assert.Equal("bodyIncomplete", reply.Error!.Code);
        Assert.Empty((await host.GetConversationGrain(TestMembers.Address(conversationId)).ReadAfterAsync(0)).EventJson);
    }

    [Fact]
    public async Task IngressCommand_RetriedWithTheSameBody_IsTheSameAcceptance_AndWithADifferentBodyIs409()
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = await host.CreateMissionConversationAsync();
        var bus = new InMemoryIngress(host);
        var commandId = Guid.NewGuid();
        var request = new SubmitMissionTurnRequest(conversationId, commandId, "hello");

        var first = await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn, request, Json.SubmitMissionTurnRequest);
        var retry = await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn, request, Json.SubmitMissionTurnRequest);
        var changed = await bus.SendAsync(ConversationMessageNames.StartLocalMissionTurn, request with { Text = "goodbye" }, Json.SubmitMissionTurnRequest);

        Assert.Equal(202, first.Status);
        Assert.Equal(first.BodyJson, retry.BodyJson);
        Assert.Equal(409, changed.Status);
        Assert.Equal("commandConflict", changed.Error!.Code);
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
            var (_, reply) = await bus.SendRawAsync(CommandMessage(command, Json.SubmitMissionTurnIngress, ConversationMessageNames.StartLocalMissionTurn));
            Assert.Equal(400, reply!.Status);
            Assert.Equal("invalidRequest", reply.Error!.Code);
        }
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

    [Fact]
    public async Task HistoricalHostedHistoryReplaysHydratedWithoutAllowingANewLocalTurn()
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var runId = await StoreHostedHistoryAsync(host, address);
        using var client = TestMembers.Client(host);

        var served = (await ConversationApiEndpoints.HandleReadConversationEventsAsync(TestMembers.Owner,
            new ReadConversationEventsRequest(address.ConversationId, 0), host.GrainFactory, host.Hydrator)).Events!;
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], served.Select(item => item.Sequence));
        Assert.Equal("legacy goal", served[0].Text);
        Assert.Equal("legacy answer with \"quotes\" and ünïcode", served[2].Text);
        Assert.Equal("notes.md", served[3].MissionHandsRequest!.Arguments.GetProperty("path").GetString());
        Assert.Equal("legacy inline reason", served[4].Reason);
        Assert.Equal(ConversationRunStatus.Failed, served[5].RunStatus);
        Assert.All(served, item => Assert.Equal(runId, item.RunId));
        Assert.Equal(served.Select(Serialize), await ReadSseAsync(client, address.ConversationId, after: 0, count: 6));

        var local = await new InMemoryIngress(host).SendAsync(ConversationMessageNames.StartLocalMissionTurn,
            new SubmitMissionTurnRequest(address.ConversationId, served[0].EventId, "legacy goal"), Json.SubmitMissionTurnRequest);
        Assert.Equal(409, local.Status);
        var checkpoint = (await host.EventStore.ReadStateAsync(address, default)).State;
        Assert.Null(checkpoint.LocalRun);
        Assert.Equal(6, checkpoint.LastSequence);
    }

    private static async Task<Guid> StoreHostedHistoryAsync(ConversationHostInstance host, ConversationAddress address)
    {
        var now = DateTimeOffset.UtcNow;
        var launch = TestLaunches.Launch(MissionHandsProfile.ProjectWorkspace);
        var commandId = Guid.NewGuid();
        var runId = ConversationDeterministicIds.MissionTurnAttempt(commandId);
        var goal = await host.PutAsync(address, commandId, ConversationBodyFields.Text, "legacy goal");
        var answer = await host.PutAsync(address, Guid.NewGuid(), ConversationBodyFields.Text, "legacy answer with \"quotes\" and ünïcode");
        var arguments = await host.PutAsync(address, Guid.NewGuid(), ConversationBodyFields.Arguments, """{"path":"notes.md"}""");
        var command = new ConversationCommand(commandId, address.ConversationId, runId, ConversationCommandKind.StartMission,
            "Durable", goal, [], null, Launch: launch, TurnId: ConversationDeterministicIds.MissionTurn(commandId));
        var accepted = JsonSerializer.Serialize(command, Json.ConversationCommand);
        var hands = new MissionToolRequest(Guid.NewGuid(), address.ConversationId, runId, "Durable", "Researcher", "call", "Read",
            JsonSerializer.Deserialize("null", Json.JsonElement));
        ConversationEvent Event(int sequence, ConversationEventKind kind) =>
            new(Guid.NewGuid(), 1, address.ConversationId, runId, sequence, kind, ConversationParticipant.Forge,
                null, null, null, null, null, now);

        var start = new ConversationTransition([
            new(Serialize(Event(1, ConversationEventKind.UserMessage) with { EventId = commandId, Participant = ConversationParticipant.User }),
                accepted, ConversationBodyJson.Serialize(new ConversationEventBodies(Text: goal))),
            new(Serialize(Event(2, ConversationEventKind.RunStatus) with { RunStatus = ConversationRunStatus.Queued }), null),
        ], [new MissionConversationCreated(address.TenantId, address.ConversationId, Guid.NewGuid(), JsonSerializer.Serialize(launch, Json.DurableMissionLaunch)),
            new RunStarted(accepted, commandId)], now);
        var finish = new ConversationTransition([
            new(Serialize(Event(3, ConversationEventKind.ParticipantMessage)), null,
                ConversationBodyJson.Serialize(new ConversationEventBodies(Text: answer))),
            new(Serialize(Event(4, ConversationEventKind.MissionHandsRequested) with { MissionHandsRequest = hands }), null,
                ConversationBodyJson.Serialize(new ConversationEventBodies(HandsArguments: arguments))),
            new(Serialize(Event(5, ConversationEventKind.Error) with { Reason = "legacy inline reason" }), null),
            new(Serialize(Event(6, ConversationEventKind.RunStatus) with { RunStatus = ConversationRunStatus.Failed }), null),
        ], [], now);
        Assert.NotNull(await host.EventStore.CommitAsync(address, null, new ConversationState(), [start, finish], default));
        return runId;
    }

    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;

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
