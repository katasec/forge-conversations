using Orleans;
using Orleans.Concurrency;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>
/// The sole allocator of conversation event sequence and appender to <c>forgeconversationevents</c>
/// for its <see cref="ConversationAddress"/> (its string grain key). Internal to ConversationHost —
/// later API adapters/queue consumers reach it only through <c>IGrainFactory</c>, never direct
/// storage. Result/acceptance records are internal Host DTOs, not public wire contracts.
/// </summary>
public interface IConversationGrain : Orleans.IGrainWithStringKey
{
    Task<ConversationCommandOutcomeResult> AcceptMissionConversationCreateAsync(MissionConversationCreateInput input);
    Task<ConversationCommandOutcomeResult> StartLocalMissionTurnAsync(MissionConversationTurnInput input);
    Task<LocalRunLeaseResult> RenewLocalRunAsync(LocalRunRenewalInput input);
    Task<LocalRunFactWriteResult> StageLocalRunFactChunkAsync(LocalRunFactChunkInput input);
    Task<LocalRunFactWriteResult> AppendLocalRunFactAsync(string ingressJson);
    Task<ConversationCommandOutcomeResult> CancelMissionConversationTurnAsync(MissionConversationCancelInput input);

    /// <summary>Adds or renews one Host's observer (Phase 54 F1/F2) for the 2-minute lease.
    /// Synchronous and in memory only, so it interleaves with a commit.</summary>
    [AlwaysInterleave]
    Task SubscribeAsync(IConversationEventObserver observer);

    /// <summary>Removes one Host's observer (Phase 54 F1). Synchronous and in memory only.</summary>
    [AlwaysInterleave]
    Task UnsubscribeAsync(IConversationEventObserver observer);

    // Phase 54 E1: a pure read of confirmed State or the store; overlaps only other ReadOnly calls.
    [ReadOnly]
    Task<ConversationSnapshotResult> GetSnapshotAsync();

    // Phase 54 E1: a pure read of confirmed State or the store; overlaps only other ReadOnly calls.
    [ReadOnly]
    Task<ConversationEventBatch> ReadAfterAsync(long sequence);

}
