using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Grain-level integration tests against real Azurite (Phase 43.16 Task 4). Each test uses a
/// fresh, unique tenant/conversation/run ID and starts a second Host/Silo against the same
/// Azurite endpoint to prove reactivation/replay rather than reading in-memory state.
/// </summary>
[Collection("Azurite")]
public class ConversationGrainTests(AzuriteFixture fixture)
{
    private static ConversationAddress NewAddress() => TestRuns.NewAddress();

    private static List<ConversationEvent> DeserializeEvents(ConversationEventBatch batch)
        => [.. batch.EventJson.Select(json =>
            JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)!)];

    private static ConversationSnapshot DeserializeSnapshot(ConversationSnapshotResult result)
        => JsonSerializer.Deserialize(result.SnapshotJson, ConversationContractsJsonContext.Default.ConversationSnapshot)!;

    // ── 1. Ordered events, fresh-Host replay ────────────────────────────────────

    [Fact]
    public async Task Command_CreatesOrderedEvents_FreshHostReactivatesAndReplaysInOrder()
    {
        var address = NewAddress();
        var commandId = Guid.NewGuid();
        ConversationCommandAcceptance acceptance;

        await using (var host1 = await fixture.StartHostAsync())
            acceptance = await fixture.StartRunAsync(host1, address, "goal text", commandId: commandId);

        Assert.Equal(2, acceptance.AcceptedSequence);
        Assert.Equal(ConversationRunStatus.Running, acceptance.Status);

        await using var host2 = await fixture.StartHostAsync();
        var grain2 = host2.GetConversationGrain(address);
        var events = DeserializeEvents(await grain2.ReadAfterAsync(0));

        Assert.Equal(2, events.Count);
        Assert.Equal(commandId, events[0].EventId); // UserMessage's EventId is the CommandId.
        Assert.Equal(1, events[0].Sequence);
        Assert.Equal(ConversationEventKind.UserMessage, events[0].Kind);
        Assert.Equal(acceptance.RunId, events[0].RunId);
        Assert.Equal(2, events[1].Sequence);
        Assert.Equal(ConversationEventKind.RunStatus, events[1].Kind);
        Assert.Equal(ConversationRunStatus.Running, events[1].RunStatus);
    }

    // ── 2. Duplicate command/event IDs ───────────────────────────────────────────

    [Fact]
    public async Task RepeatingCommandId_ReturnsPriorAcceptance_NoNewEventOrSequence()
    {
        var address = NewAddress();
        var commandId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await TestRuns.CreateAsync(grain);

        var first = await fixture.SubmitTurnAsync(grain, address, commandId);
        var second = await fixture.SubmitTurnAsync(grain, address, commandId);

        Assert.Equal(ConversationCommandOutcome.Accepted, first.Outcome);
        Assert.Equal(ConversationCommandOutcome.Accepted, second.Outcome);
        Assert.Equal(first.Acceptance!.AcceptedSequence, second.Acceptance!.AcceptedSequence);
        Assert.Equal(first.Acceptance.Status, second.Acceptance.Status);
        Assert.Equal(first.Acceptance.RunId, second.Acceptance.RunId);
        Assert.Equal(2, (await grain.ReadAfterAsync(0)).EventJson.Length);
    }

    [Fact]
    public async Task RepeatingCommandId_WithChangedGoal_IsTypedConflict()
    {
        var address = NewAddress();
        var commandId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await fixture.StartRunAsync(grain, address, "original goal", commandId: commandId);

        var changed = await fixture.BodyAsync(address, "different goal");
        var result = await grain.StartLocalMissionTurnAsync(
            new MissionConversationTurnInput(commandId, ConversationBodyJson.Serialize(changed)));

        Assert.Equal(ConversationCommandOutcome.Conflict, result.Outcome);
        Assert.Null(result.Acceptance);
        Assert.NotNull(result.Reason);
        Assert.Equal(2, (await grain.ReadAfterAsync(0)).EventJson.Length); // no new event appended
    }

    [Fact]
    public async Task StaleVersionCommit_FromASecondActivation_IsRevalidated_NotDoubleApplied()
    {
        var address = NewAddress();
        await using var hostA = await fixture.StartHostAsync();
        var grainA = hostA.GetConversationGrain(address);
        await TestRuns.CreateAsync(grainA);

        // A second cluster over the same storage: its own activation of the same grain, the shape
        // of a rolling deployment's overlap. It reads the state now and keeps that view.
        CommitSeamEventStore? seamB = null;
        await using var hostB = await fixture.StartHostAsync(
            store => seamB = new CommitSeamEventStore(store), clusterId: $"stale-{Guid.NewGuid():N}");
        var grainB = hostB.GetConversationGrain(address);
        Assert.Null(DeserializeSnapshot(await grainB.GetSnapshotAsync()).ActiveRunId);

        var winner = await fixture.SubmitTurnAsync(grainA, address, Guid.NewGuid(), "winner");
        var loserCommandId = Guid.NewGuid();
        var loser = await fixture.SubmitTurnAsync(grainB, address, loserCommandId, "loser");

        Assert.Equal(ConversationCommandOutcome.Accepted, winner.Outcome);
        Assert.Equal(ConversationCommandOutcome.Conflict, loser.Outcome);
        Assert.Equal(1, seamB!.Conflicts); // B's commit lost on the stale ETag; the re-decide saw A's run.
        Assert.Equal(winner.Acceptance!.RunId, DeserializeSnapshot(await grainB.GetSnapshotAsync()).ActiveRunId);
        var events = await fixture.HydrateAsync(address, await grainA.ReadAfterAsync(0));
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Sequence));
        Assert.DoesNotContain(events, e => e.EventId == loserCommandId);
        Assert.Single(events, e => e.Kind == ConversationEventKind.UserMessage && e.Text == "winner");
    }

    [Fact]
    public async Task AmbiguousCommit_WriteLandsThenCallThrows_YieldsOneEventPairAndItsOriginalReceipt()
    {
        var address = NewAddress();
        var commandId = Guid.NewGuid();
        CommitSeamEventStore? seam = null;
        // Commit 1 creates the Mission Conversation; commit 2 is the turn, which lands and then throws.
        await using var host = await fixture.StartHostAsync(store => seam = new CommitSeamEventStore(store, throwAfterCommitNumber: 2));
        await using var subscription = await host.EventHub.SubscribeAsync(address, CancellationToken.None);
        var grain = host.GetConversationGrain(address);
        await TestRuns.CreateAsync(grain);

        var result = await fixture.SubmitTurnAsync(grain, address, commandId);

        Assert.Equal(1, seam!.ThrownAfterCommit);
        Assert.Equal(ConversationCommandOutcome.Accepted, result.Outcome);
        Assert.Equal(2, result.Acceptance!.AcceptedSequence);
        var events = DeserializeEvents(await grain.ReadAfterAsync(0));
        Assert.Equal([ConversationEventKind.UserMessage, ConversationEventKind.RunStatus], events.Select(e => e.Kind));
        Assert.Equal(commandId, events[0].EventId);
        Assert.Equal(result, await fixture.SubmitTurnAsync(grain, address, commandId));
        Assert.Empty((await host.EventStore.ReadStateAsync(address, default)).State.OwedDispatches);
        // The ambiguous transition was never confirmed by this call, so it published nothing;
        // a subscriber catches up from the Table.
        Assert.False(subscription.Reader.TryRead(out _));
    }

    private sealed class CommitSeamEventStore(IConversationEventStore inner, int throwAfterCommitNumber = 0) : IConversationEventStore
    {
        private int _commits;
        private int _conflicts;
        private int _thrown;

        public int Conflicts => Volatile.Read(ref _conflicts);
        public int ThrownAfterCommit => Volatile.Read(ref _thrown);

        public Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct)
            => inner.FindByEventIdAsync(address, eventId, ct);

        public Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct)
            => inner.ReadStateAsync(address, ct);

        public async Task<StoredStateToken?> CommitAsync(
            ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
            IReadOnlyList<ConversationTransition> updates, CancellationToken ct)
        {
            var token = await inner.CommitAsync(address, expected, confirmed, updates, ct);
            if (token is null)
                Interlocked.Increment(ref _conflicts);
            if (Interlocked.Increment(ref _commits) != throwAfterCommitNumber)
                return token;
            Interlocked.Increment(ref _thrown);
            throw new TimeoutException("Simulated ambiguous commit: the transaction landed, the response was lost.");
        }

        public IAsyncEnumerable<ConversationEventRow> ReadAfterAsync(ConversationAddress address, long sequence, CancellationToken ct)
            => inner.ReadAfterAsync(address, sequence, ct);

        public Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct)
            => inner.ReadLatestForRunAsync(address, runId, ct);
    }

    // ── 4. Silo restart mid-turn: the runner owns the run outcome ─────────
    // Incident 2026-09-30: a Host restart mid-turn once deadlocked the conversation against a
    // second grain until Orleans' 30 s response timeout, on every retry. ConversationGrain is now
    // the only grain; the test bounds its calls well below that timeout, so a regression fails
    // fast.

    [Fact]
    public async Task MissionTurn_GoalOverTheOldCommandBound_IsAcceptedAsABody()
    {
        var address = NewAddress();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);

        var largeGoal = new string('x', 400_000); // once past the 32 KiB command bound; now a body
        await fixture.StartRunAsync(grain, address, largeGoal);

        Assert.Equal(largeGoal, (await fixture.HydrateAsync(address, await grain.ReadAfterAsync(0)))[0].Text);

    }
}
