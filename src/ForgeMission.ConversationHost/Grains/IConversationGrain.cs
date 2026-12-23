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
    Task<ConversationCommandOutcomeResult> AcceptMissionConversationTurnAsync(MissionConversationTurnInput input);
    Task<ConversationCommandOutcomeResult> StartLocalMissionTurnAsync(MissionConversationTurnInput input);
    Task<LocalRunLeaseResult> RenewLocalRunAsync(LocalRunRenewalInput input);
    Task<LocalRunFactWriteResult> StageLocalRunFactChunkAsync(LocalRunFactChunkInput input);
    Task<LocalRunFactWriteResult> AppendLocalRunFactAsync(string ingressJson);
    [ReadOnly]
    Task<bool> IsHostedRunEligibleAsync();
    Task<ConversationCommandOutcomeResult> CancelMissionConversationTurnAsync(MissionConversationCancelInput input);

    Task<MissionHandsGrainResult> AttachMissionHandsAsync(MissionHandsJsonInput input);
    Task<MissionHandsGrainResult> DetachMissionHandsAsync(MissionHandsJsonInput input);
    Task<MissionHandsGrainResult> RecordMissionHandsRequestAsync(MissionHandsRequestInput input);
    Task<MissionHandsGrainResult> AcceptMissionHandsResultAsync(MissionHandsJsonInput input);
    // Phase 54 E1: a pure read of confirmed State or the store; overlaps only other ReadOnly calls.
    [ReadOnly]
    Task<string?> ReadContentReferenceAsync(Guid contentId);

    [ReadOnly]
    Task<MissionHandsGrainResult> GetMissionHandsWorkAsync(MissionHandsJsonInput input);
    Task<MissionHandsGrainResult> ClaimMissionHandsWorkAsync(MissionHandsJsonInput input);
    Task<MissionHandsGrainResult> CancelMissionHandsAttemptAsync(MissionHandsJsonInput input);
    Task<MissionHandsGrainResult> RecoverMissionHandsInFlightAsync(MissionHandsJsonInput input);

    // Phase 54 E3: a storage stall must not burn the 10 progress redeliveries at 30 s each; 2 min
    // stays under the 5 min Service Bus lock auto-renewal. Every other method keeps the 30 s default.
    [ResponseTimeout("00:02:00")]
    Task<ConversationProgressAcceptance> RecordProgressAsync(ConversationProgressInput progress);

    /// <summary>Publishes a live-only <c>ParticipantDelta</c> for the active run to this conversation's
    /// observers (Phase 53.8). No event row, no sequence, no state commit: the delta carries the
    /// last confirmed sequence. A delta for another conversation or run is
    /// <see cref="ConversationProgressOutcome.Rejected"/>. AlwaysInterleave (Phase 54 F3): it is
    /// synchronous and reads only confirmed state, so it never waits behind a commit held in
    /// storage; a delta stamped before that commit lands is dropped by the reader's cursor rule.</summary>
    [AlwaysInterleave]
    Task<ConversationProgressAcceptance> PublishDeltaAsync(ConversationProgressInput progress);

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
