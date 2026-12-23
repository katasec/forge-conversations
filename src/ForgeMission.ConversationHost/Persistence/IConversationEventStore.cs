using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>
/// The only application-level reader/writer of a conversation's event partition in
/// <c>forgeconversationevents</c>, and <c>ConversationGrain</c>'s CustomStorage adapter (Phase 54,
/// D4). Does not generate IDs, sequences, or timestamps — those are grain-owned; this store only
/// persists and replays what the grain already decided. A plain Host-internal service: every method here takes
/// and returns real Contracts types directly, because a call to this interface never crosses an
/// Orleans grain boundary.
/// </summary>
public interface IConversationEventStore
{
    /// <summary>Resolves one event by its stable ID together with whatever
    /// <see cref="ConversationCommand"/> JSON was recorded alongside it (non-null only for the
    /// deterministic <c>UserMessage</c> a start/follow-up command produced) or local run fact
    /// receipt JSON, so a caller can classify an idempotent retry.</summary>
    Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct);

    /// <summary>Point-reads the conversation's <c>s-state</c> row. A conversation that has never
    /// committed returns version 0, a fresh <see cref="ConversationState"/>, and no token.</summary>
    Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct);

    /// <summary>
    /// Commits <paramref name="updates"/> on top of <paramref name="confirmed"/> in ONE entity-group
    /// transaction: the <c>s-state</c> row (Add when <paramref name="expected"/> is null, otherwise
    /// Replace with its ETag) plus every transition event's <c>0-{sequence}</c> row and
    /// <c>1-{eventId}</c> receipt row (Add). The new state is recomputed here with the same
    /// <see cref="ConversationState.Apply"/> Orleans confirms. Returns the new token, or null when the
    /// stored state moved (a stale ETag, or a concurrent first write) — nothing was written. Any other
    /// failure throws: a duplicate event or receipt row under a matching state is an integrity
    /// violation, never a conflict.
    /// </summary>
    Task<StoredStateToken?> CommitAsync(
        ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
        IReadOnlyList<ConversationTransition> updates, CancellationToken ct);

    /// <summary>Ascending order, only <c>Sequence &gt; after</c>. Idempotency rows are never transcript data.</summary>
    IAsyncEnumerable<ConversationEventRow> ReadAfterAsync(ConversationAddress address, long sequence, CancellationToken ct);

    /// <summary>Bounded, contiguous canonical-event range. Implementations must not return
    /// idempotency or derived-index rows. The default keeps decorators source-compatible while
    /// preserving the range contract; the Azure implementation owns the efficient Table query.</summary>
    async Task<ConversationEventRow[]> ReadRangeAsync(
        ConversationAddress address, long after, long through, int count, CancellationToken ct)
    {
        if (after < 0 || through < after || count <= 0)
            throw new ArgumentOutOfRangeException();

        var result = new List<ConversationEventRow>(count);
        await foreach (var item in ReadAfterAsync(address, after, ct))
        {
            if (item.Event.Sequence > through) break;
            result.Add(item);
            if (result.Count == count) break;
        }
        return [.. result];
    }

    /// <summary>Enumerates the ordered conversation range and retains the last event for
    /// <paramref name="runId"/> whose <c>Kind</c> is <see cref="ConversationEventKind.RunStatus"/>.</summary>
    Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct);
}

/// <summary>Host-local pairing of one durable event with its idempotency row's accepted command or
/// local run fact receipt JSON. Never crosses an Orleans grain-interface boundary — this is a plain
/// Host-internal service return type, not a wire contract.</summary>
public sealed record StoredConversationEvent(ConversationEvent Event, string? AcceptedCommandJson,
    ConversationEventBodies? Bodies = null, string? LocalRunFactReceiptJson = null);

/// <summary>The journal version the <c>s-state</c> row holds and the row ETag that proves it.</summary>
public sealed record StoredStateToken(int Version, string ETag);

/// <summary>One read of the <c>s-state</c> row; <see cref="Token"/> is null when no row exists.</summary>
public sealed record StoredConversationState(int Version, ConversationState State, StoredStateToken? Token);
