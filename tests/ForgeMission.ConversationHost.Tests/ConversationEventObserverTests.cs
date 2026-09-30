using System.Net;
using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.Placement;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 54 Tasks 6+3: live fan-out through grain observers, proved with two silos in ONE test
/// cluster (two in-process Hosts sharing a unique cluster id and the Azurite membership table).
/// The grain is placed on silo B; the SSE reader is on silo A, so every live event it receives
/// crossed silos through A's observer. Live reads are bounded well under the 30 s renewal, so a
/// pass cannot come from the renewal's Table catch-up unless a test waits for it on purpose.
/// </summary>
[Collection("Azurite")]
public class ConversationEventObserverTests(AzuriteFixture fixture)
{
    private static readonly TimeSpan LiveBound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RenewalBound = TimeSpan.FromSeconds(50);
    private const int PlacementAttempts = 20;

    [Fact]
    public async Task ReaderOnA_ReceivesEveryCommittedEventOfAGrainOnB_InOrder_WithNoGaps()
    {
        var cluster = NewClusterId();
        await using var hostA = await fixture.StartHostAsync(clusterId: cluster);
        await using var hostB = await fixture.StartHostAsync(clusterId: cluster);
        var (address, runId) = await StartConversationOnAsync(hostB, hostB);
        await using var stream = await OpenStreamAsync(hostA, address, deltas: false);
        var grain = hostB.GetConversationGrain(address);

        for (var i = 0; i < 5; i++)
            await RecordAsync(grain, address, runId, $"message {i}");

        var sequences = new List<long>();
        for (var i = 0; i < 5; i++)
            sequences.Add((await stream.NextEventAsync(LiveBound)).Sequence);
        Assert.Equal([3L, 4L, 5L, 6L, 7L], sequences);
    }

    [Fact]
    public async Task GrainReactivatedElsewhere_MissedFinalEventIsCaughtUpByResubscribe_ThenLiveResumes()
    {
        var cluster = NewClusterId();
        await using var hostA = await fixture.StartHostAsync(clusterId: cluster);
        var hostB = await fixture.StartHostAsync(clusterId: cluster);
        var (address, runId) = await StartConversationOnAsync(hostB, hostB);
        await using var stream = await OpenStreamAsync(hostA, address, deltas: false);
        await RecordAsync(hostB.GetConversationGrain(address), address, runId, "before");
        Assert.Equal(3, (await stream.NextEventAsync(LiveBound)).Sequence);

        // Silo B leaves (a rollover): the grain and its in-memory observer list go with it.
        await hostB.DisposeAsync();
        var grain = hostA.GetConversationGrain(address);
        await RecordAsync(grain, address, runId, "missed");
        Assert.Equal(hostA.SiloAddress, await ActivationSiloAsync(hostA, grain));

        // No observer was on the new activation, so only A's resubscribe + Table catch-up delivers it.
        Assert.Equal(4, (await stream.NextEventAsync(RenewalBound)).Sequence);

        // Resubscribed: the next event arrives live.
        await RecordAsync(grain, address, runId, "after");
        Assert.Equal(5, (await stream.NextEventAsync(LiveBound)).Sequence);
    }

    [Fact]
    public async Task DeadAndHangingObservers_DoNotBlockCommits_OrOtherReaders()
    {
        var cluster = NewClusterId();
        await using var hostA = await fixture.StartHostAsync(clusterId: cluster);
        await using var hostB = await fixture.StartHostAsync(clusterId: cluster);
        var hostC = await fixture.StartHostAsync(clusterId: cluster);
        var (address, runId) = await StartConversationOnAsync(hostB, hostB);
        var grain = hostB.GetConversationGrain(address);

        // A dead observer: subscribed from silo C, which then stops without unsubscribing.
        var dead = new IgnoringObserver();
        await grain.SubscribeAsync(hostC.GrainFactory.CreateObjectReference<IConversationEventObserver>(dead));
        await hostC.DisposeAsync();
        // A hanging observer on A: its call never completes.
        var hanging = new HangingObserver();
        await grain.SubscribeAsync(hostA.GrainFactory.CreateObjectReference<IConversationEventObserver>(hanging));

        await using var stream = await OpenStreamAsync(hostA, address, deltas: false);
        for (var i = 0; i < 3; i++)
            await RecordAsync(grain, address, runId, $"message {i}").WaitAsync(LiveBound);

        Assert.Equal(3, (await stream.NextEventAsync(LiveBound)).Sequence);
        Assert.Equal(4, (await stream.NextEventAsync(LiveBound)).Sequence);
        Assert.Equal(5, (await stream.NextEventAsync(LiveBound)).Sequence);
        GC.KeepAlive(dead);
        GC.KeepAlive(hanging);
    }

    [Fact]
    public async Task Delta_InterleavesWithACommitHeldInStorage_AndIsPublishedBeforeTheCommitCompletes()
    {
        var cluster = NewClusterId();
        GatedCommitEventStore? gate = null;
        await using var hostA = await fixture.StartHostAsync(clusterId: cluster);
        await using var hostB = await fixture.StartHostAsync(store => gate = new GatedCommitEventStore(store), clusterId: cluster);
        var (address, runId) = await StartConversationOnAsync(hostB, hostB);
        await using var stream = await OpenStreamAsync(hostA, address, deltas: true);
        var grain = hostB.GetConversationGrain(address);
        await RecordAsync(grain, address, runId, "first");
        Assert.Equal(3, (await stream.NextEventAsync(LiveBound)).Sequence);

        gate!.ArmNextCommit();
        var held = RecordAsync(grain, address, runId, "held");
        await gate.CommitEntered.WaitAsync(LiveBound);

        var published = await grain.PublishDeltaAsync(DeltaInput(address, runId, Guid.NewGuid(), "Hel")).WaitAsync(LiveBound);
        Assert.Equal(ConversationProgressOutcome.Published, published.Outcome);
        var delta = await stream.NextFrameAsync(LiveBound);
        Assert.False(held.IsCompleted);
        Assert.False(delta.HasId);
        Assert.Equal((ConversationEventKind.ParticipantDelta, 3L), (delta.Event.Kind, delta.Event.Sequence));

        gate.Release();
        await held.WaitAsync(LiveBound);
        Assert.Equal(4, (await stream.NextEventAsync(LiveBound)).Sequence);
    }

    [Fact]
    public async Task RedeliveredDelta_IsWrittenOnce()
    {
        var cluster = NewClusterId();
        await using var hostA = await fixture.StartHostAsync(clusterId: cluster);
        await using var hostB = await fixture.StartHostAsync(clusterId: cluster);
        var (address, runId) = await StartConversationOnAsync(hostB, hostB);
        await using var stream = await OpenStreamAsync(hostA, address, deltas: true);
        var grain = hostB.GetConversationGrain(address);
        await RecordAsync(grain, address, runId, "first");
        Assert.Equal(3, (await stream.NextEventAsync(LiveBound)).Sequence);

        var redelivered = DeltaInput(address, runId, Guid.NewGuid(), "Hel");
        await grain.PublishDeltaAsync(redelivered);
        await grain.PublishDeltaAsync(redelivered);
        await RecordAsync(grain, address, runId, "Hello");

        var delta = await stream.NextFrameAsync(LiveBound);
        Assert.Equal(ConversationEventKind.ParticipantDelta, delta.Event.Kind);
        var next = await stream.NextFrameAsync(LiveBound);
        Assert.True(next.HasId);
        Assert.Equal((ConversationEventKind.ParticipantMessage, 4L), (next.Event.Kind, next.Event.Sequence));
    }

    // ── Setup ────────────────────────────────────────────────────────────────

    private static string NewClusterId() => $"obs-{Guid.NewGuid():N}";

    /// <summary>Starts a conversation (events 1–2) whose grain is activated on <paramref name="target"/>:
    /// the first call carries a placement hint, and the location is then checked; a conversation
    /// that lands elsewhere is abandoned for a fresh one. Fails loudly if none lands.</summary>
    private async Task<(ConversationAddress Address, Guid RunId)> StartConversationOnAsync(
        ConversationHostInstance caller, ConversationHostInstance target)
    {
        for (var attempt = 0; attempt < PlacementAttempts; attempt++)
        {
            var address = TestMembers.Address(Guid.NewGuid());
            var runId = Guid.NewGuid();
            var grain = caller.GetConversationGrain(address);
            RequestContext.Set(IPlacementDirector.PlacementHintKey, target.SiloAddress);
            try
            {
                var command = new ConversationCommand(Guid.NewGuid(), address.ConversationId, runId,
                    ConversationCommandKind.StartMission, "Janus", await fixture.BodyAsync(address, "goal"), [], null);
                var result = await grain.AcceptCommandAsync(new ConversationCommandInput(
                    JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand)));
                Assert.Equal(ConversationCommandOutcome.Accepted, result.Outcome);
            }
            finally
            {
                RequestContext.Remove(IPlacementDirector.PlacementHintKey);
            }

            if (await ActivationSiloAsync(caller, grain) == target.SiloAddress)
                return (address, runId);
        }

        throw new InvalidOperationException($"No conversation activated on {target.SiloAddress} in {PlacementAttempts} attempts.");
    }

    private static async Task<SiloAddress?> ActivationSiloAsync(ConversationHostInstance host, IConversationGrain grain) =>
        await host.GrainFactory.GetGrain<IManagementGrain>(0).GetActivationAddress(grain);

    private static async Task<SseStream> OpenStreamAsync(ConversationHostInstance host, ConversationAddress address, bool deltas)
    {
        var client = TestMembers.Client(host);
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"/conversations/{address.ConversationId}/events?after=0{(deltas ? "&deltas=true" : "")}"),
            HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stream = new SseStream(client, response, new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token)), cts);
        Assert.Equal(1, (await stream.NextEventAsync(LiveBound)).Sequence);
        Assert.Equal(2, (await stream.NextEventAsync(LiveBound)).Sequence);
        return stream;
    }

    private async Task RecordAsync(IConversationGrain grain, ConversationAddress address, Guid runId, string text)
    {
        var eventId = Guid.NewGuid();
        var progress = new ConversationProgress(eventId, address.ConversationId, runId, ConversationEventKind.ParticipantMessage,
            ConversationParticipant.Forge, 1, await fixture.BodyAsync(address, text, eventId),
            null, null, null, null, null, null, DateTimeOffset.UtcNow);
        var acceptance = await grain.RecordProgressAsync(new ConversationProgressInput(
            JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress)));
        Assert.Equal(ConversationProgressOutcome.Appended, acceptance.Outcome);
    }

    private static ConversationProgressInput DeltaInput(ConversationAddress address, Guid runId, Guid eventId, string text) =>
        new(JsonSerializer.Serialize(
            new ConversationProgress(eventId, address.ConversationId, runId, ConversationEventKind.ParticipantDelta,
                ConversationParticipant.Forge, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow, DeltaText: text),
            ConversationContractsJsonContext.Default.ConversationProgress));

    /// <summary>An open SSE response on one Host, read frame by frame.</summary>
    private sealed class SseStream(HttpClient client, HttpResponseMessage response, StreamReader reader, CancellationTokenSource cts)
        : IAsyncDisposable
    {
        public async Task<ConversationEvent> NextEventAsync(TimeSpan bound)
        {
            var frame = await NextFrameAsync(bound);
            Assert.True(frame.HasId, $"Expected a durable event, got {frame.Event.Kind}.");
            return frame.Event;
        }

        public async Task<(ConversationEvent Event, bool HasId)> NextFrameAsync(TimeSpan bound)
        {
            var lines = new List<string>();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeout.CancelAfter(bound);
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.Length > 0)
                {
                    lines.Add(line);
                    continue;
                }
                if (lines.Count == 0)
                    continue;

                var json = lines.Single(l => l.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
                return (JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)!,
                    lines.Any(l => l.StartsWith("id:", StringComparison.Ordinal)));
            }
            throw new InvalidOperationException("The stream ended before a frame.");
        }

        public ValueTask DisposeAsync()
        {
            cts.Cancel();
            reader.Dispose();
            response.Dispose();
            client.Dispose();
            cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class IgnoringObserver : IConversationEventObserver
    {
        public Task OnEventsAsync(ConversationEventBatch batch) => Task.CompletedTask;
    }

    private sealed class HangingObserver : IConversationEventObserver
    {
        private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task OnEventsAsync(ConversationEventBatch batch) => _never.Task;
    }

    /// <summary>Real store whose next <see cref="CommitAsync"/>, once armed, signals that it has
    /// entered and then holds until released — a commit kept in flight in storage.</summary>
    private sealed class GatedCommitEventStore(IConversationEventStore inner) : IConversationEventStore
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task CommitEntered => _entered.Task;

        public void ArmNextCommit() => Volatile.Write(ref _armed, 1);

        public void Release() => _released.TrySetResult();

        public async Task<StoredStateToken?> CommitAsync(
            ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
            IReadOnlyList<ConversationTransition> updates, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _entered.TrySetResult();
                await _released.Task;
            }
            return await inner.CommitAsync(address, expected, confirmed, updates, ct);
        }

        public Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct)
            => inner.FindByEventIdAsync(address, eventId, ct);

        public Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct)
            => inner.ReadStateAsync(address, ct);

        public IAsyncEnumerable<ConversationEventRow> ReadAfterAsync(ConversationAddress address, long sequence, CancellationToken ct)
            => inner.ReadAfterAsync(address, sequence, ct);

        public Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct)
            => inner.ReadLatestForRunAsync(address, runId, ct);
    }
}
