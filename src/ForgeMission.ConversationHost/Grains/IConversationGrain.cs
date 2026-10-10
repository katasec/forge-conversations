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
    /// <summary>Starts a new conversation (its first-ever run) or, for an exact retry of an
    /// already-accepted <c>CommandId</c>, returns that original acceptance. An active run already
    /// existing, or the same <c>CommandId</c> reused with different content, is a typed
    /// <see cref="ConversationCommandOutcome.Conflict"/> — never a thrown exception.</summary>
    Task<ConversationCommandOutcomeResult> AcceptCommandAsync(ConversationCommandInput command);

    /// <summary>Starts a new run on an existing conversation's pinned mission/capabilities (Task 6).
    /// Same conflict/duplicate semantics as <see cref="AcceptCommandAsync"/>.</summary>
    Task<ConversationCommandOutcomeResult> AcceptFollowupCommandAsync(ConversationFollowupCommandInput input);

    /// <summary>Records a client-submitted tool result for the active run's outstanding tool
    /// request (Task 6). Same conflict/duplicate semantics as <see cref="AcceptCommandAsync"/>.</summary>
    Task<ConversationCommandOutcomeResult> AcceptToolResultAsync(ConversationToolResultInput input);

    /// <summary>Creates this conversation as a Project's Mission container (43.21 task 1), pinning
    /// its purpose, Project ID and goal in ONE state-only commit and appending NO event, so a newly
    /// created container's accepted sequence is <c>0</c>. Unlike a control conversation it pins NO
    /// mission and NO capabilities — each child run carries its own — so
    /// <see cref="ConversationPurpose.ProjectMission"/> plus a non-null Project ID is what makes it
    /// exist. An exact retry (same Project and goal) returns the same answer; a create naming a
    /// different Project or goal, or one against a conversation already pinned to another purpose,
    /// is a typed <see cref="ConversationCommandOutcome.Conflict"/>.</summary>
    Task<ConversationCommandOutcomeResult> AcceptProjectMissionContainerCreateAsync(ConversationProjectMissionCreateInput input);

    /// <summary>Starts one child Mission Run under this Project's Mission container (43.21 task 1).
    /// The mission and capabilities come from <paramref name="input"/> rather than from pinned
    /// state, which is what lets one Project alternate between Janus and Naive; everything else —
    /// run identity, the UserMessage/RunStatus(Queued) pair, the
    /// outbox dispatch — goes through the SAME run-start planning a Janus start uses, so both
    /// missions produce an identically shaped run. An equal retry returns the original run; the
    /// same command ID with a different mission or input is a
    /// <see cref="ConversationCommandOutcome.Conflict"/>; a second submission while a run is still
    /// active is <see cref="ConversationCommandOutcome.RunAlreadyActive"/> and appends nothing.</summary>
    Task<ConversationCommandOutcomeResult> AcceptProjectMissionRunAsync(ConversationProjectMissionRunInput input);

    Task<ConversationCommandOutcomeResult> AcceptMissionConversationCreateAsync(MissionConversationCreateInput input);
    Task<ConversationCommandOutcomeResult> AcceptMissionConversationTurnAsync(MissionConversationTurnInput input);
    Task<ConversationCommandOutcomeResult> CancelMissionConversationTurnAsync(MissionConversationCancelInput input);
    Task<ConversationCommandOutcomeResult> AcceptEvaluationCreateAsync(EvaluationCreateInput input);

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
    Task<MissionHandsGrainResult> BeginMissionHandsConfirmationAsync(MissionHandsJsonInput input);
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

    // ReadProjectRun* stay exclusive (Phase 54 E2): they advance the ETag-guarded run index.
    Task<ConversationProjectReadResult> ReadProjectRunsAsync(long? anchor, long? before);
    Task<ConversationProjectReadResult> ReadProjectRunAsync(Guid runId);
    Task<ConversationProjectReadResult> ReadProjectRunEventsAsync(Guid runId, long after, long? through);
    // Phase 54 E1: a pure read of confirmed State or the store; overlaps only other ReadOnly calls.
    [ReadOnly]
    Task<ConversationProjectReadResult> ReadProjectCommandAsync(Guid commandId);
}
