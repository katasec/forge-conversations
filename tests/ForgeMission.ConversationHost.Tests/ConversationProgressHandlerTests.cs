using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Phase 43.16 Task 8c: unaddressable poison input must never invoke a grain call, and
/// addressable-message behavior (Applied/Rejected) must be provably unchanged.</summary>
[Collection("Azurite")]
public class ConversationProgressHandlerTests(AzuriteFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunnerBlobOperationsRequireAnAdmittedHostedRun(bool local)
    {
        await using var host = await fixture.StartHostAsync();
        var address = new ConversationAddress("dev", Guid.NewGuid());
        var grain = host.GetConversationGrain(address);
        var launch = TestLaunches.Launch(MissionHandsProfile.NoHands, new("claude-cli", "claude-opus-5-5"));
        await TestRuns.CreateAsync(grain, launch);
        var start = Guid.NewGuid();
        var runId = ConversationDeterministicIds.MissionTurnAttempt(start);
        if (local)
        {
            var input = await fixture.BodyAsync(address, "goal", start);
            var result = await grain.StartLocalMissionTurnAsync(new(start, ConversationBodyJson.Serialize(input)));
            Assert.Equal(ConversationCommandOutcome.Accepted, result.Outcome);
        }

        var eventId = Guid.NewGuid();
        var text = ConversationBodies.Create(eventId, ConversationBodyFields.Text, "runner text");
        var chunk = Assert.Single(TestBodies.ProgressChunks(text, address.ConversationId, address.TenantId));
        var content = ConversationProgressMessageClassifierTests.OutputChunk(address.ConversationId, runId, [1]);
        var progress = ValidProgress(address.ConversationId, eventId) with
        {
            Kind = ConversationEventKind.ParticipantMessage, RunId = runId, Text = text.Reference, RunStatus = null,
        };
        var handler = new ConversationProgressHandler(host.GrainFactory,
            System.Reflection.DispatchProxy.Create<IConversationBodyStore, RejectingBlobStoreProxy>());
        foreach (var message in new[] { chunk, ConversationProgressMessageClassifierTests.ContentMessage(content), Message(progress) })
        {
            var result = await handler.HandleAsync(message, default);
            Assert.Equal(ConversationProgressHandlingOutcome.Rejected, result.Outcome);
            Assert.Equal("Runner progress requires an admitted hosted run.", result.Reason);
        }
    }

    [Fact]
    public async Task Output_chunks_reject_filenames_over_the_shared_utf8_bound()
    {
        await using var host = await fixture.StartHostAsync();
        var address = new ConversationAddress("dev", Guid.NewGuid());
        var run = await StartRunAsync(host, address);
        var chunk = ConversationProgressMessageClassifierTests.OutputChunk(address.ConversationId, run, [1]);
        var slot = chunk.Slot.Replace("result.bin", new string('é', 65), StringComparison.Ordinal);
        chunk = chunk with { Slot = slot, Reference = chunk.Reference with {
            ContentId = ConversationDeterministicIds.Body(run, "mission-content/" + slot) } };
        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, (await new ConversationProgressHandler(host.GrainFactory,
            host.Bodies).HandleAsync(ConversationProgressMessageClassifierTests.ContentMessage(chunk), default)).Outcome);
        Assert.Equal(run, (await SnapshotAsync(host.GetConversationGrain(address))).ActiveRunId);
    }

    [Fact]
    public async Task Output_chunks_reject_foreign_runs_and_the_33rd_artifact_fails_the_run()
    {
        await using var host = await fixture.StartHostAsync();
        var address = new ConversationAddress("dev", Guid.NewGuid());
        var run = await StartRunAsync(host, address);
        var handler = new ConversationProgressHandler(host.GrainFactory, fixture.BodyStore());
        var foreign = ConversationProgressMessageClassifierTests.OutputChunk(address.ConversationId, Guid.NewGuid(), [1]);
        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, (await handler.HandleAsync(
            ConversationProgressMessageClassifierTests.ContentMessage(foreign), default)).Outcome);
        for (var index = 0; index < 33; index++)
        {
            var chunk = ConversationProgressMessageClassifierTests.OutputChunk(address.ConversationId, run, [1]);
            var slot = chunk.Slot.Replace("result.bin", $"result{index}.bin", StringComparison.Ordinal);
            chunk = chunk with { Slot = slot, Reference = chunk.Reference with {
                ContentId = ConversationDeterministicIds.Body(run, "mission-content/" + slot) } };
            Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(
                ConversationProgressMessageClassifierTests.ContentMessage(chunk), default)).Outcome);
            var fact = new ConversationProgress(Guid.NewGuid(), address.ConversationId, run, ConversationEventKind.Artifact,
                ConversationParticipant.Forge, 1, null, null, null, null, null,
                new(chunk.Reference.ContentId.ToString("N"), chunk.Reference.ContentType, $"result{index}.bin", chunk.Reference,
                    "outputs/" + slot["output/".Length..]), null, DateTimeOffset.UtcNow);
            Assert.Equal(index < 32 ? ConversationProgressHandlingOutcome.Applied : ConversationProgressHandlingOutcome.Rejected,
                (await handler.HandleAsync(Message(fact), default)).Outcome);
        }
        Assert.Null((await SnapshotAsync(host.GetConversationGrain(address))).ActiveRunId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Output_artifact_requires_verified_chunks_before_canonical_membership(bool stage)
    {
        await using var host = await fixture.StartHostAsync();
        var address = new ConversationAddress("dev", Guid.NewGuid());
        var run = await StartRunAsync(host, address);
        var handler = new ConversationProgressHandler(host.GrainFactory, fixture.BodyStore());
        var chunk = ConversationProgressMessageClassifierTests.OutputChunk(address.ConversationId, run, [0, 255, 128]);
        if (stage)
            Assert.Equal(ConversationProgressHandlingOutcome.Applied,
                (await handler.HandleAsync(ConversationProgressMessageClassifierTests.ContentMessage(chunk), CancellationToken.None)).Outcome);
        var progress = new ConversationProgress(Guid.NewGuid(), address.ConversationId, run, ConversationEventKind.Artifact,
            ConversationParticipant.Forge, 1, null, null, null, null, null,
            new(chunk.Reference.ContentId.ToString("N"), chunk.Reference.ContentType, "result.bin", chunk.Reference,
                "outputs/" + chunk.Slot["output/".Length..]), null, DateTimeOffset.UtcNow);
        var result = await handler.HandleAsync(Message(progress), CancellationToken.None);
        Assert.Equal(stage ? ConversationProgressHandlingOutcome.Applied : ConversationProgressHandlingOutcome.Rejected, result.Outcome);
        var grain = host.GetConversationGrain(address);
        var reference = await grain.ReadContentReferenceAsync(chunk.Reference.ContentId);
        if (stage)
        {
            Assert.NotNull(reference);
            Assert.Equal(chunk.Bytes.ToArray(), await fixture.BodyStore().ReadContentAsync(address, chunk.Reference, CancellationToken.None));
            Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(Message(progress), CancellationToken.None)).Outcome);
        }
        else
        {
            Assert.Null(reference);
            Assert.Null((await SnapshotAsync(grain)).ActiveRunId);
        }
    }

    private static ServiceBusReceivedMessage RawMessage(string body, string? sessionId = null, string? messageId = null, IDictionary<string, object>? properties = null) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(body),
            messageId: messageId ?? Guid.NewGuid().ToString("N"),
            sessionId: sessionId ?? "kind-verifier-00000000-0000-0000-0000-000000000000",
            properties: properties ?? new Dictionary<string, object> { ["tenant_id"] = "dev" });

    // ── Poison input: never reaches IGrainFactory ──────────────────────────────

    [Fact]
    public async Task InvalidJsonBody_DiscardsWithoutInvokingGrain()
    {
        var handler = new ConversationProgressHandler(new ThrowingGrainFactory(), fixture.BodyStore());
        var message = RawMessage("kind-verifier-8b6b3a8e-3f2b-4a9f-8f7b-2f7c1a2b3c4d");

        var result = await handler.HandleAsync(message, CancellationToken.None);

        Assert.Equal(ConversationProgressHandlingOutcome.Discarded, result.Outcome);
        Assert.Equal(nameof(ConversationProgressUnaddressableCategory.InvalidJson), result.Reason);
    }

    [Fact]
    public async Task MissingTenantId_DiscardsWithoutInvokingGrain()
    {
        var handler = new ConversationProgressHandler(new ThrowingGrainFactory(), fixture.BodyStore());
        var conversationId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var progress = ValidProgress(conversationId, eventId);
        var body = System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        var message = RawMessage(body, sessionId: conversationId.ToString("N"), messageId: eventId.ToString("N"), properties: new Dictionary<string, object>());

        var result = await handler.HandleAsync(message, CancellationToken.None);

        Assert.Equal(ConversationProgressHandlingOutcome.Discarded, result.Outcome);
        Assert.Equal(nameof(ConversationProgressUnaddressableCategory.MissingTenantProperty), result.Reason);
    }

    [Fact]
    public async Task SessionIdMismatch_DiscardsWithoutInvokingGrain()
    {
        var handler = new ConversationProgressHandler(new ThrowingGrainFactory(), fixture.BodyStore());
        var conversationId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var progress = ValidProgress(conversationId, eventId);
        var body = System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        var message = RawMessage(body, sessionId: Guid.NewGuid().ToString("N"), messageId: eventId.ToString("N"));

        var result = await handler.HandleAsync(message, CancellationToken.None);

        Assert.Equal(ConversationProgressHandlingOutcome.Discarded, result.Outcome);
        Assert.Equal(nameof(ConversationProgressUnaddressableCategory.SessionIdMismatch), result.Reason);
    }

    // ── Addressable input: real grain, unchanged behavior ──────────────────────

    [Fact]
    public async Task AddressableMessage_StillCallsGrain_AppliedOutcomeUnchanged()
    {
        await using var host = await fixture.StartHostAsync();
        var handler = new ConversationProgressHandler(host.GrainFactory, fixture.BodyStore());

        var address = new ConversationAddress("dev", Guid.NewGuid());
        var runId = await StartRunAsync(host, address);

        var eventId = Guid.NewGuid();
        var progress = new ConversationProgress(
            eventId, address.ConversationId, runId, ConversationEventKind.ParticipantStarted, ConversationParticipant.Proposer,
            1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
        var body = System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        var message = RawMessage(body, sessionId: address.ConversationId.ToString("N"), messageId: eventId.ToString("N"));

        var result = await handler.HandleAsync(message, CancellationToken.None);

        Assert.Equal(ConversationProgressHandlingOutcome.Applied, result.Outcome);
        Assert.Null(result.Reason);
    }

    [Fact]
    public async Task TransientFailureAfterClassification_StillPropagates_ForBrokerRetry()
    {
        var handler = new ConversationProgressHandler(new ThrowingGrainFactory(), fixture.BodyStore());

        var conversationId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var progress = ValidProgress(conversationId, eventId);
        var body = System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        // A VALID envelope reaches the (throwing) grain factory — proves a genuine
        // post-classification failure is not swallowed, unlike the poison-discard path above.
        var message = RawMessage(body, sessionId: conversationId.ToString("N"), messageId: eventId.ToString("N"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(message, CancellationToken.None));
    }

    // ── Live-only deltas (Phase 53.8) ─────────────────────────────────────────

    [Fact]
    public async Task Delta_IsPublishedAtTheLastSequence_AndNeverStored()
    {
        await using var host = await fixture.StartHostAsync();
        var handler = new ConversationProgressHandler(host.GrainFactory, fixture.BodyStore());
        var address = new ConversationAddress("dev", Guid.NewGuid());
        var runId = await StartRunAsync(host, address);
        var grain = host.GetConversationGrain(address);
        var before = await SnapshotAsync(grain);
        await using var subscription = await host.EventHub.SubscribeAsync(address, CancellationToken.None);

        var delta = Delta(address.ConversationId, runId, "Hello, wor");
        var result = await handler.HandleAsync(Message(delta), CancellationToken.None);

        Assert.Equal(ConversationProgressHandlingOutcome.Applied, result.Outcome);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var live = await subscription.Reader.ReadAsync(wait.Token);
        Assert.Equal(ConversationEventKind.ParticipantDelta, live.Row!.Event.Kind);
        Assert.Equal("Hello, wor", live.Row!.Event.Text);
        Assert.Equal(before.LastSequence, live.Row!.Event.Sequence);

        // Not stored: no row by its id, no row after the last sequence, no checkpoint change.
        Assert.Null(await host.EventStore.FindByEventIdAsync(address, delta.EventId, CancellationToken.None));
        await foreach (var _ in host.EventStore.ReadAfterAsync(address, before.LastSequence, CancellationToken.None))
            Assert.Fail("A delta must not append an event row.");
        var after = await SnapshotAsync(grain);
        Assert.Equal(before.LastSequence, after.LastSequence);
        Assert.Equal(before.UpdatedAtUtc, after.UpdatedAtUtc);
    }

    [Fact]
    public async Task Delta_ForAnotherRun_IsRejected_AndNotPublished()
    {
        await using var host = await fixture.StartHostAsync();
        var handler = new ConversationProgressHandler(host.GrainFactory, fixture.BodyStore());
        var address = new ConversationAddress("dev", Guid.NewGuid());
        await StartRunAsync(host, address);
        await using var subscription = await host.EventHub.SubscribeAsync(address, CancellationToken.None);

        var result = await handler.HandleAsync(Message(Delta(address.ConversationId, Guid.NewGuid(), "stale")), CancellationToken.None);

        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, result.Outcome);
        Assert.False(subscription.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Delta_WhoseGrainCallFails_IsRejected_NeverThrown()
    {
        var handler = new ConversationProgressHandler(DeltaThrowingGrainFactory(), fixture.BodyStore());
        var conversationId = Guid.NewGuid();

        var result = await handler.HandleAsync(Message(Delta(conversationId, Guid.NewGuid(), "x")), CancellationToken.None);

        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, result.Outcome);
        Assert.StartsWith("Delta publish failed", result.Reason);
    }

    [Fact]
    public async Task RecordProgress_RejectsADelta_SoItCanNeverBeStored()
    {
        await using var host = await fixture.StartHostAsync();
        var address = new ConversationAddress("dev", Guid.NewGuid());
        var runId = await StartRunAsync(host, address);
        var grain = host.GetConversationGrain(address);
        var before = await SnapshotAsync(grain);
        var delta = Delta(address.ConversationId, runId, "text");

        var acceptance = await grain.RecordProgressAsync(new ConversationProgressInput(
            System.Text.Json.JsonSerializer.Serialize(delta, ConversationContractsJsonContext.Default.ConversationProgress)));

        Assert.Equal(ConversationProgressOutcome.Rejected, acceptance.Outcome);
        Assert.Null(await host.EventStore.FindByEventIdAsync(address, delta.EventId, CancellationToken.None));
        Assert.Equal(before.LastSequence, (await SnapshotAsync(grain)).LastSequence);
    }

    private static ConversationProgress Delta(Guid conversationId, Guid runId, string text) => new(
        Guid.NewGuid(), conversationId, runId, ConversationEventKind.ParticipantDelta, ConversationParticipant.Forge,
        1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow, DeltaText: text);

    private static ServiceBusReceivedMessage Message(ConversationProgress progress) => RawMessage(
        System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress),
        sessionId: progress.ConversationId.ToString("N"), messageId: progress.EventId.ToString("N"));

    private static async Task<ConversationSnapshot> SnapshotAsync(IConversationGrain grain) =>
        System.Text.Json.JsonSerializer.Deserialize((await grain.GetSnapshotAsync()).SnapshotJson,
            ConversationContractsJsonContext.Default.ConversationSnapshot)!;

    /// <summary>A grain factory whose conversation grain throws on every call, as a transient Orleans
    /// failure would.</summary>
    private static Orleans.IGrainFactory DeltaThrowingGrainFactory() =>
        System.Reflection.DispatchProxy.Create<Orleans.IGrainFactory, ThrowingGrainFactoryProxy>();

    public class ThrowingGrainFactoryProxy : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            System.Reflection.DispatchProxy.Create<IConversationGrain, ThrowingGrainProxy>();
    }

    public class ThrowingGrainProxy : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            throw new TimeoutException("Orleans call timed out.");
    }

    public class RejectingBlobStoreProxy : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException($"Unexpected Blob call {targetMethod?.Name}.");
    }

    private static ConversationProgress ValidProgress(Guid conversationId, Guid eventId) => new(
        eventId, conversationId, Guid.NewGuid(), ConversationEventKind.RunStatus, ConversationParticipant.Forge,
        null, null, null, null, null, null, null, ConversationRunStatus.Completed, DateTimeOffset.UtcNow);

    /// <summary>Starts a Mission Conversation run at <paramref name="address"/>; returns its run id.</summary>
    private async Task<Guid> StartRunAsync(ConversationHostInstance host, ConversationAddress address) =>
        (await fixture.StartRunAsync(host, address)).RunId!.Value;
}
