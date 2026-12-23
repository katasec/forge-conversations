using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;
using Orleans.Concurrency;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 54 Tasks 4+7 (E1–E3): which <see cref="IConversationGrain"/> calls may overlap on one
/// activation, and which call gets the longer response timeout.
/// </summary>
[Collection("Azurite")]
public class ConversationGrainConcurrencyTests(AzuriteFixture fixture)
{
    private static readonly TimeSpan OverlapBound = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SerializedProbe = TimeSpan.FromSeconds(1);

    private static readonly string[] ReadOnlyMethods =
    [
        nameof(IConversationGrain.GetSnapshotAsync),
        nameof(IConversationGrain.ReadAfterAsync),
    ];

    // Phase 54 F1/F3: synchronous, confirmed-state or in-memory only, so they may interleave a commit.
    private static readonly string[] AlwaysInterleaveMethods =
    [
        nameof(IConversationGrain.SubscribeAsync),
        nameof(IConversationGrain.UnsubscribeAsync),
    ];

    [Fact]
    public void ConcurrencyAttributes_MatchLockedDesign()
    {
        var methods = typeof(IConversationGrain).GetMethods();

        var readOnly = methods.Where(m => m.GetCustomAttribute<ReadOnlyAttribute>() is not null).Select(m => m.Name);
        Assert.Equal(ReadOnlyMethods.Order(), readOnly.Order());

        var interleave = methods.Where(m => m.GetCustomAttribute<AlwaysInterleaveAttribute>() is not null).Select(m => m.Name);
        Assert.Equal(AlwaysInterleaveMethods.Order(), interleave.Order());
        Assert.DoesNotContain(methods, m => m.GetCustomAttribute<ResponseTimeoutAttribute>() is not null);
    }

    [Fact]
    public async Task ReadOnlyReads_OverlapOnOneActivation_WhileAnExclusiveCallWaits()
    {
        GatedReadEventStore? gate = null;
        await using var host = await fixture.StartHostAsync(store => gate = new GatedReadEventStore(store));
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        await fixture.StartRunAsync(grain, address);

        gate!.ArmNextRead();
        var held = grain.ReadAfterAsync(0);
        await gate.ReadEntered.WaitAsync(OverlapBound);

        // Two ReadOnly calls finish while the first ReadOnly read is still inside the store.
        await grain.GetSnapshotAsync().WaitAsync(OverlapBound);
        Assert.Single((await grain.ReadAfterAsync(1).WaitAsync(OverlapBound)).EventJson);

        // Non-vacuity: an exclusive call (E2) on the same activation queues behind the held read.
        var exclusive = grain.CancelMissionConversationTurnAsync(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
        await Task.Delay(SerializedProbe);
        Assert.False(exclusive.IsCompleted);
        Assert.False(held.IsCompleted);

        gate.Release();
        Assert.Equal(2, (await held.WaitAsync(OverlapBound)).EventJson.Length);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await exclusive.WaitAsync(OverlapBound)).Outcome);
    }

    /// <summary>Real store whose next <see cref="ReadAfterAsync"/>, once armed, signals that it has
    /// entered and then holds until released — a read kept in flight inside the grain.</summary>
    private sealed class GatedReadEventStore(IConversationEventStore inner) : IConversationEventStore
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task ReadEntered => _entered.Task;

        public void ArmNextRead() => Volatile.Write(ref _armed, 1);

        public void Release() => _released.TrySetResult();

        public async IAsyncEnumerable<ConversationEventRow> ReadAfterAsync(
            ConversationAddress address, long sequence, [EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _entered.TrySetResult();
                await _released.Task;
            }
            await foreach (var item in inner.ReadAfterAsync(address, sequence, ct))
                yield return item;
        }

        public Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct)
            => inner.FindByEventIdAsync(address, eventId, ct);

        public Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct)
            => inner.ReadStateAsync(address, ct);

        public Task<StoredStateToken?> CommitAsync(
            ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
            IReadOnlyList<ConversationTransition> updates, CancellationToken ct)
            => inner.CommitAsync(address, expected, confirmed, updates, ct);

        public Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct)
            => inner.ReadLatestForRunAsync(address, runId, ct);
    }
}
