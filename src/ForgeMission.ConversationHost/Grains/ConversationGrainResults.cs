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
public sealed record ConversationSnapshotResult([property: Id(0)] string SnapshotJson);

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

[GenerateSerializer]
public sealed record MissionConversationCreateInput(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] Guid ProjectId,
    [property: Id(2)] string LaunchJson);

[GenerateSerializer]
public sealed record MissionConversationTurnInput(
    [property: Id(0)] Guid CommandId,
    [property: Id(3)] string? TextBodyJson,
    [property: Id(4)] string? InputsBodyJson = null,
    [property: Id(5)] string? WorkspaceBodyJson = null);

[GenerateSerializer]
public sealed record MissionConversationCancelInput([property: Id(0)] Guid CommandId, [property: Id(1)] Guid TurnId, [property: Id(2)] Guid TurnAttemptId);

/// <summary>Grain-interface wrapper for an ordered <see cref="ConversationEvent"/> range; each
/// element is deserialized individually by the caller with <see cref="ConversationContractsJsonContext"/>.</summary>
[GenerateSerializer]
public sealed record ConversationEventBatch(
    [property: Id(0)] string[] EventJson,
    [property: Id(1)] string?[] BodiesJson);

/// <summary>An accepted Mission Conversation create or turn. For a turn it names the
/// run status event's sequence. <see cref="RunId"/> is null for a
/// conversation create, which starts no run.</summary>
[GenerateSerializer]
public sealed record ConversationCommandAcceptance(
    [property: Id(0)] Guid ConversationId,
    [property: Id(1)] Guid? RunId,
    [property: Id(2)] long AcceptedSequence,
    [property: Id(3)] ConversationRunStatus Status,
    [property: Id(4)] Guid? TurnId = null,
    [property: Id(5)] DateTimeOffset? ExpiresAtUtc = null);

[GenerateSerializer]
public sealed record LocalRunRenewalInput([property: Id(0)] Guid RunId, [property: Id(1)] int RenewalNumber);

[GenerateSerializer]
public sealed record LocalRunLeaseResult([property: Id(0)] ConversationCommandOutcome Outcome,
    [property: Id(1)] DateTimeOffset? ExpiresAtUtc, [property: Id(2)] string? Reason = null);

[GenerateSerializer]
public sealed record LocalRunFactChunkInput([property: Id(0)] string IngressJson, [property: Id(1)] int Index,
    [property: Id(2)] int Count, [property: Id(3)] byte[] Bytes);

public enum LocalRunFactWriteOutcome { Accepted, Invalid, Conflict, NotFound, TooLarge }

/// <summary>An accepted chunk has no receipt until its fact has committed.</summary>
[GenerateSerializer]
public sealed record LocalRunFactWriteResult([property: Id(0)] LocalRunFactWriteOutcome Outcome,
    [property: Id(1)] string? ReceiptJson = null, [property: Id(2)] string? Reason = null);

/// <summary>Distinguishes a newly appended progress fact from an already-recorded equal one from a
/// rejection (wrong run, reused event id with different content, invalid fact). <see cref="Published"/> is a live-only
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

/// <summary>Distinguishes an accepted command from an expected, non-exceptional outcome:
/// <see cref="Conflict"/> (the conversation is pinned differently, or a reused command/event ID
/// carries different content),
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

    /// <summary>The Mission Conversation already has a turn that is queued, running, or waiting
    /// for Hands. Distinct from <see cref="Conflict"/> because it is an ordinary, expected
    /// product state a surface should explain — "one run at a time" — rather than a malformed or
    /// contradictory request. It appends no event and creates no run.</summary>
    RunAlreadyActive,

    /// <summary>The start input's staged chunks are missing or cannot be verified.</summary>
    BodyIncomplete,
}

/// <summary>Result of the grain's Mission Conversation create, turn and cancel calls, and of the
/// transport-neutral message handlers that call them. <see cref="Acceptance"/> is non-null only when
/// <see cref="Outcome"/> is <see cref="ConversationCommandOutcome.Accepted"/>; <see cref="Reason"/>
/// is non-null for every other outcome.</summary>
[GenerateSerializer]
public sealed record ConversationCommandOutcomeResult(
    [property: Id(0)] ConversationCommandOutcome Outcome,
    [property: Id(1)] ConversationCommandAcceptance? Acceptance,
    [property: Id(2)] string? Reason);
