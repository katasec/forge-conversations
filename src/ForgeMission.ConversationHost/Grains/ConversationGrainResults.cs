using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Grains;

// Host-local Orleans grain-interface DTOs (Phase 43.16 Task 4). Contracts intentionally stays free
// of Orleans attributes/packages, and JsonElement must not rely on an unverified fallback
// serializer, so no Contracts record ever crosses a grain-interface boundary or lives in Orleans
// persistent state. Every type here is [GenerateSerializer]/[Id]-annotated and carries only
// primitives/enums plus source-generated JSON strings; the caller/grain (de)serializes real
// Contracts values with ConversationContractsJsonContext at the boundary.

/// <summary>Grain-interface wrapper for a <see cref="ConversationCommand"/>, serialized by the
/// caller with <see cref="ConversationContractsJsonContext"/>.</summary>
[GenerateSerializer]
public sealed record ConversationCommandInput([property: Id(0)] string CommandJson);

/// <summary>Grain-interface wrapper for a <see cref="ConversationProgress"/>, serialized by the
/// caller with <see cref="ConversationContractsJsonContext"/>. <see cref="ForgeReason"/> is set only
/// by the Host itself (dead-letter and missing-body failures): Forge-authored fixed text is not a
/// body, and no queue message can carry it (Phase 54 Task 8).</summary>
[GenerateSerializer]
public sealed record ConversationProgressInput(
    [property: Id(0)] string ProgressJson,
    [property: Id(1)] string? ForgeReason = null,
    [property: Id(2)] string? IntakeFailureReason = null);

/// <summary>Grain-interface wrapper for a <see cref="ConversationSnapshot"/>; the caller
/// deserializes it with <see cref="ConversationContractsJsonContext"/>.</summary>
[GenerateSerializer]
public sealed record ConversationSnapshotResult(
    [property: Id(0)] string SnapshotJson,
    [property: Id(1)] string? BodiesJson = null);

/// <summary>Grain-interface wrapper for a follow-up submission on an existing conversation's
/// pinned mission (Task 6). The grain — never the caller — reconstructs the full
/// <see cref="ConversationCommand"/> from <see cref="ConversationState.MissionRef"/> and
/// <see cref="ConversationState.PinnedCapabilitiesJson"/>, so a follow-up can never select a
/// different mission or replace capabilities.</summary>
[GenerateSerializer]
public sealed record ConversationFollowupCommandInput(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] string TextBodyJson);

/// <summary>Grain-interface wrapper for a client-submitted tool result (Task 6). The grain
/// constructs the matching <see cref="ConversationProgress"/> itself from its active run.</summary>
[GenerateSerializer]
public sealed record ConversationToolResultInput(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] Guid ToolRequestId,
    [property: Id(2)] string ContentBodyJson,
    [property: Id(3)] bool IsError);

/// <summary>Source-generated generic hands input retained at the canonical Conversation grain boundary.</summary>
[GenerateSerializer]
public sealed record MissionHandsJsonInput([property: Id(0)] string Json);

/// <summary>A runner hands request plus its saved continuation, which the Host stores apart from
/// the client-facing request.</summary>
[GenerateSerializer]
public sealed record MissionHandsRequestInput(
    [property: Id(0)] string RequestWireJson,
    [property: Id(1)] string? ContinuationBodyJson,
    [property: Id(2)] string? ProducedFilesBodyJson = null);

/// <summary><see cref="ArgumentsBodyJson"/> is the work item request's arguments reference, which the
/// query adapter hydrates (Phase 54 Task 8); null for every other result.</summary>
[GenerateSerializer]
public sealed record MissionHandsGrainResult(
    [property: Id(0)] string ResultJson,
    [property: Id(1)] bool Accepted,
    [property: Id(2)] string? ArgumentsBodyJson = null);

/// <summary>Grain-interface wrapper for creating a Project's Mission container (43.21 task 1).
/// It compares the pinned Project identity and goal on an exact retry and omits any mission or
/// capability member because a container pins neither.</summary>
[GenerateSerializer]
public sealed record ConversationProjectMissionCreateInput(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] Guid ProjectId,
    [property: Id(2)] string ProjectGoalBodyJson);

/// <summary>Grain-interface wrapper for starting one child Mission Run under a Project's Mission
/// container (43.21 task 1). Unlike <see cref="ConversationFollowupCommandInput"/>, the mission
/// travels WITH the command rather than being reconstructed from the container — that is precisely
/// what lets one Project alternate between Janus and Naive. It is allow-listed before it reaches
/// here and again by the Worker's closed catalog.
///
/// There is no capability member, by the same reasoning as the wire request: a Project Mission Run
/// grants no local tool authority, and the grain declares zero capabilities for every run on this
/// route. There is likewise no member able to carry a project goal, path, provider, or run id.</summary>
[GenerateSerializer]
public sealed record ConversationProjectMissionRunInput(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] string Mission,
    [property: Id(2)] string InputBodyJson,
    [property: Id(3)] string? LaunchJson = null);

[GenerateSerializer]
public sealed record MissionConversationCreateInput(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] Guid ProjectId,
    [property: Id(2)] string LaunchJson);

[GenerateSerializer]
public sealed record MissionConversationTurnInput(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] Guid? TurnId,
    [property: Id(2)] bool Retry,
    [property: Id(3)] string? TextBodyJson,
    [property: Id(4)] string? InputsBodyJson = null,
    [property: Id(5)] string? WorkspaceBodyJson = null);

[GenerateSerializer]
public sealed record MissionConversationCancelInput([property: Id(0)] Guid CommandId, [property: Id(1)] Guid TurnId, [property: Id(2)] Guid TurnAttemptId);

[GenerateSerializer]
public sealed record EvaluationCreateInput([property: Id(0)] string RequestJson);

/// <summary>Grain-interface wrapper for an ordered <see cref="ConversationEvent"/> range; each
/// element is deserialized individually by the caller with <see cref="ConversationContractsJsonContext"/>.</summary>
[GenerateSerializer]
public sealed record ConversationEventBatch(
    [property: Id(0)] string[] EventJson,
    [property: Id(1)] string?[] BodiesJson);

/// <summary>Task-2 read outcome across the Orleans boundary. JSON remains Host-contract JSON so
/// Contracts stays free of Orleans annotations and the adapter owns response decoding.</summary>
[GenerateSerializer]
public sealed record ConversationProjectReadResult(
    [property: Id(0)] string? PayloadJson,
    [property: Id(1)] string? ErrorCode,
    [property: Id(2)] string? ErrorMessage);

/// <summary>Result of <c>ConversationGrain.AcceptCommandAsync</c> — names the second (
/// <c>RunStatus(Queued)</c>) planned event's sequence. <see cref="RunId"/> is null for a
/// Project-control acceptance, which starts no run (43.20 task 2).</summary>
[GenerateSerializer]
public sealed record ConversationCommandAcceptance(
    [property: Id(0)] Guid ConversationId,
    [property: Id(1)] Guid? RunId,
    [property: Id(2)] long AcceptedSequence,
    [property: Id(3)] ConversationRunStatus Status,
    [property: Id(4)] Guid? TurnId = null);

/// <summary>Distinguishes a newly appended progress fact from an already-recorded equal one from a
/// rejection (unknown/mismatched/already-completed tool result). <see cref="Published"/> is a live-only
/// delta sent to subscribers and never stored (Phase 53.8).</summary>
public enum ConversationProgressOutcome
{
    Appended,
    AlreadyRecorded,
    Rejected,
    Published,
    InvalidMissionPause,
}

/// <summary>Result of <c>ConversationGrain.RecordProgressAsync</c>.</summary>
[GenerateSerializer]
public sealed record ConversationProgressAcceptance(
    [property: Id(0)] ConversationProgressOutcome Outcome,
    [property: Id(1)] long? Sequence,
    [property: Id(2)] string? RejectionReason);

/// <summary>Distinguishes an accepted start/follow-up/tool-result command from an expected,
/// non-exceptional outcome: <see cref="Conflict"/> (an active run already exists, a tool request is
/// unknown/mismatched/already completed, or a reused command/event ID carries different content),
/// <see cref="Invalid"/> (malformed/missing required fields, or a payload exceeding a fixed size
/// bound), or <see cref="NotFound"/> (the message names a conversation that does not exist). None of
/// these is ever thrown as an exception — the message handlers below classify every expected
/// outcome explicitly and return this typed result, so the HTTP adapter maps it directly to
/// 202/400/404/409 without inspecting any exception.</summary>
public enum ConversationCommandOutcome
{
    Accepted,
    Conflict,
    Invalid,
    NotFound,

    /// <summary>A Project already has a Mission Run that is queued, running, or awaiting a tool
    /// (43.21 task 1). Distinct from <see cref="Conflict"/> because it is an ordinary, expected
    /// product state a surface should explain — "one run at a time" — rather than a malformed or
    /// contradictory request. It appends no event and creates no run.</summary>
    RunAlreadyActive,
}

/// <summary>Result of <c>ConversationGrain.AcceptCommandAsync</c>,
/// <c>AcceptFollowupCommandAsync</c>, and <c>AcceptToolResultAsync</c>, and of the transport-neutral
/// message handlers that call them. <see cref="Acceptance"/> is non-null only when
/// <see cref="Outcome"/> is <see cref="ConversationCommandOutcome.Accepted"/>; <see cref="Reason"/>
/// is non-null for every other outcome.</summary>
[GenerateSerializer]
public sealed record ConversationCommandOutcomeResult(
    [property: Id(0)] ConversationCommandOutcome Outcome,
    [property: Id(1)] ConversationCommandAcceptance? Acceptance,
    [property: Id(2)] string? Reason);
