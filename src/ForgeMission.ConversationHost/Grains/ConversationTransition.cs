using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>
/// The journaled event of <see cref="ConversationGrain"/> (Phase 54, D6): everything one grain call
/// changes, decided before it is raised — the public events it appends (0–2, with their sequences,
/// ids and timestamps already allocated), and the closed set of internal facts that have no public
/// event. <see cref="ConversationState.Apply"/> folds it with no other input, so the storage adapter
/// recomputes exactly the state Orleans confirms. Events travel as source-generated Contracts JSON:
/// no Contracts record ever lives in Orleans state or crosses a grain boundary.
/// </summary>
[GenerateSerializer]
public sealed record ConversationTransition(
    [property: Id(0)] ConversationTransitionEvent[] Events,
    [property: Id(1)] ConversationFact[] Facts,
    [property: Id(2)] DateTimeOffset? UpdatedAtUtc);

/// <summary>One public event of a transition. <see cref="AcceptedCommandJson"/> is the full accepted
/// command, recorded on this event's receipt row only for the <c>UserMessage</c> a command produced.
/// <see cref="BodiesJson"/> is the event's body slots (Phase 54 Task 8), written to both rows'
/// <c>Bodies</c> column; null when the event has no body.</summary>
[GenerateSerializer]
public sealed record ConversationTransitionEvent(
    [property: Id(0)] string EventJson,
    [property: Id(1)] string? AcceptedCommandJson,
    [property: Id(2)] string? BodiesJson = null);

/// <summary>The closed set of internal facts a transition may carry.</summary>
[GenerateSerializer]
public abstract record ConversationFact;

/// <summary>A mission-run conversation's first accepted start pins its mission and capabilities.</summary>
[GenerateSerializer]
public sealed record MissionPinned(
    [property: Id(0)] string TenantId,
    [property: Id(1)] Guid ConversationId,
    [property: Id(2)] string MissionRef,
    [property: Id(3)] string CapabilitiesJson) : ConversationFact;

[GenerateSerializer]
public sealed record ProjectMissionContainerCreated(
    [property: Id(0)] string TenantId,
    [property: Id(1)] Guid ConversationId,
    [property: Id(2)] Guid ProjectId,
    [property: Id(3)] string ProjectGoalBodyJson) : ConversationFact;

[GenerateSerializer]
public sealed record MissionConversationCreated(
    [property: Id(0)] string TenantId,
    [property: Id(1)] Guid ConversationId,
    [property: Id(2)] Guid ProjectId,
    [property: Id(3)] string LaunchJson) : ConversationFact;

[GenerateSerializer]
public sealed record EvaluationCreated(
    [property: Id(0)] string TenantId,
    [property: Id(1)] Guid ConversationId,
    [property: Id(2)] Guid ProjectId,
    [property: Id(3)] Guid EvaluationResultId,
    [property: Id(4)] Guid EvaluationCaseId,
    [property: Id(5)] Guid EvaluationTurnId,
    [property: Id(6)] Guid EvaluationTurnAttemptId,
    [property: Id(7)] MissionHandsProfile DeclaredProfile,
    [property: Id(8)] string ExecutionLaunchJson) : ConversationFact;

/// <summary>A new run began: its start command is retained until the run is terminal.</summary>
[GenerateSerializer]
public sealed record RunStarted(
    [property: Id(0)] string StartCommandJson,
    [property: Id(1)] Guid? HandsExpectedCommandId) : ConversationFact;

/// <summary>The transition owes this mission command to the runner (the outbox, D10).
/// <see cref="MissionInputText"/> is the Host-composed memory the command references; it is written
/// to Blob from committed state just before the send (Phase 54 Task 8).</summary>
[GenerateSerializer]
public sealed record DispatchOwed(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] string CommandJson,
    [property: Id(2)] string? MissionInputText = null) : ConversationFact;

/// <summary>Service Bus accepted the owed command.</summary>
[GenerateSerializer]
public sealed record DispatchSent([property: Id(0)] Guid CommandId) : ConversationFact;

/// <summary>An Application attachment registered: pins the approved launch on first use, and
/// becomes the active attachment or, while old Bob may still hold a claim, the pending one.</summary>
[GenerateSerializer]
public sealed record HandsAttached(
    [property: Id(0)] string? PinLaunchJson,
    [property: Id(1)] string AttachmentJson,
    [property: Id(2)] bool AsPending) : ConversationFact;

/// <summary>The active attachment durably detached; a pending attachment, if any, is promoted.</summary>
[GenerateSerializer]
public sealed record HandsDetached([property: Id(0)] string? PromotedAttachmentJson) : ConversationFact;

[GenerateSerializer]
public sealed record HandsRequested(
    [property: Id(0)] string RequestWireJson,
    [property: Id(1)] string ContinuationBodyJson,
    [property: Id(2)] string? ProducedFilesBodyJson = null) : ConversationFact;

[GenerateSerializer]
public sealed record HandsClaimed : ConversationFact;

[GenerateSerializer]
public sealed record HandsConfirmationBegun : ConversationFact;

[GenerateSerializer]
public sealed record HandsResultAccepted(
    [property: Id(0)] Guid ToolRequestId,
    [property: Id(1)] Guid CommandId,
    [property: Id(2)] string ResultJson,
    [property: Id(3)] long ResultSequence,
    [property: Id(4)] Guid ExpectedContinuationCommandId) : ConversationFact;

[GenerateSerializer]
public sealed record HandsCancelled(
    [property: Id(0)] Guid ToolRequestId,
    [property: Id(1)] Guid CommandId,
    [property: Id(2)] string ResultJson,
    [property: Id(3)] long ResultSequence) : ConversationFact;

[GenerateSerializer]
public sealed record HandsInterrupted(
    [property: Id(0)] Guid ToolRequestId,
    [property: Id(1)] Guid CommandId,
    [property: Id(2)] string ResultJson,
    [property: Id(3)] string Reason,
    [property: Id(4)] long ResultSequence,
    [property: Id(5)] string PromotedAttachmentJson) : ConversationFact;
