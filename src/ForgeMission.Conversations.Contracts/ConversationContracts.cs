using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeMission.Conversations.Contracts;

// Durable conversation wire contracts. Data and project-seam only: no
// endpoint, grain, queue, or MCL-execution behaviour lives here. Shared by ConversationHost (the
// server/Silo) and client runtimes — so every type here must stay
// AOT-safe and free of any Host/Orleans/Azure/provider dependency. See
// mission-control-language docs/design/how-conversations-work.md.

/// <summary>Who produced a <see cref="ConversationEvent"/> or <see cref="ConversationProgress"/> fact.
/// New members are appended so no existing member's ordinal moves.</summary>
public enum ConversationParticipant
{
    [JsonStringEnumMemberName("user")]           User,
    [JsonStringEnumMemberName("proposer")]       Proposer,
    [JsonStringEnumMemberName("approver")]       Approver,
    [JsonStringEnumMemberName("implementer")]    Implementer,
    [JsonStringEnumMemberName("forge")]          Forge,
    // Old Project Control voice; no live writer.
    [JsonStringEnumMemberName("missionControl")] MissionControl,
    // Old Naive mission voice; no live writer.
    [JsonStringEnumMemberName("naive")]          Naive,
}

/// <summary>What a conversation is for. The grain state row (<c>s-state</c>) stores this value as
/// a number, so each member's number is the value saved in the store and must never change; a
/// deleted member's number is never reused.</summary>
public enum ConversationPurpose
{
    /// <summary>Stored value 0, also the default of an empty state. Written by the deleted generic
    /// StartConversation path; no live writer, and no stored conversation uses it.</summary>
    [JsonStringEnumMemberName("missionRun")] MissionRun = 0,

    /// <summary>Stored value 3. Written by <c>CreateMissionConversation</c>: one conversation per
    /// <c>forge run</c>, holding every turn of that run.</summary>
    [JsonStringEnumMemberName("missionConversation")] MissionConversation = 3,
}

/// <summary>The kind of one durable conversation fact. Stored by name in the event rows. Each kind
/// uses at most one payload field on <see cref="ConversationEvent"/>; there is no generic payload.
/// Each member keeps the number it had before 0.15.0, because code compiled against an older
/// Contracts has those numbers built in; a deleted member's number (3, 4, 5, 12) is never reused.</summary>
public enum ConversationEventKind
{
    /// <summary>The user's turn text, written by the Host when it accepts <c>SubmitMissionTurn</c>.</summary>
    [JsonStringEnumMemberName("userMessage")] UserMessage = 0,
    /// <summary>An expert started a step, reported by forge-runner.</summary>
    [JsonStringEnumMemberName("participantStarted")] ParticipantStarted = 1,
    /// <summary>An expert's finished reply, reported by forge-runner.</summary>
    [JsonStringEnumMemberName("participantMessage")] ParticipantMessage = 2,
    /// <summary>A run status change: queued and cancelled by the Host, the rest by forge-runner.</summary>
    [JsonStringEnumMemberName("runStatus")] RunStatus = 6,
    /// <summary>A file a mission step produced, reported by forge-runner with its content stored on the Host.</summary>
    [JsonStringEnumMemberName("artifact")] Artifact = 7,
    /// <summary>A run failure, reported by forge-runner or recorded by the Host when a runner message fails.</summary>
    [JsonStringEnumMemberName("error")] Error = 8,
    /// <summary>The mission asked Hands to run a tool on the client, from a forge-runner pause.</summary>
    [JsonStringEnumMemberName("missionHandsRequested")] MissionHandsRequested = 9,
    /// <summary>A Hands request is waiting because no client is attached, written by the Host.</summary>
    [JsonStringEnumMemberName("missionHandsAwaiting")] MissionHandsAwaiting = 10,
    /// <summary>The client's Hands result, written by the Host on <c>SubmitMissionHandsResult</c>.</summary>
    [JsonStringEnumMemberName("missionHandsResult")] MissionHandsResult = 11,
    /// <summary>The client cancelled a Hands request (<c>CancelMissionHandsAttempt</c>).</summary>
    [JsonStringEnumMemberName("missionHandsCancelled")] MissionHandsCancelled = 13,
    /// <summary>A client claimed a Hands request and is running it (<c>ClaimMissionHandsWork</c>).</summary>
    [JsonStringEnumMemberName("missionHandsInFlight")] MissionHandsInFlight = 14,
    /// <summary>A reconnected client could not prove the earlier Hands work stopped
    /// (<c>RecoverMissionHandsInFlight</c>); the request ends as interrupted.</summary>
    [JsonStringEnumMemberName("missionHandsInterrupted")] MissionHandsInterrupted = 15,

    /// <summary>A live-only piece of a participant's reply as it is generated, sent by forge-runner
    /// and published live by the Host (Phase 53.8). Never
    /// stored or replayed; the step's <see cref="ParticipantMessage"/> stays the durable record. Sent
    /// only to a reader that asked for it (<see cref="ReadConversationEventsRequest.IncludeDeltas"/>);
    /// its <see cref="ConversationEvent.Sequence"/> is the conversation's last durable sequence.</summary>
    [JsonStringEnumMemberName("participantDelta")] ParticipantDelta = 16,

    /// <summary>The rendered messages sent to a local step's model, stored in <c>Text</c>.</summary>
    [JsonStringEnumMemberName("modelRequested")] ModelRequested = 17,
    /// <summary>A local step's raw model reply in <c>Text</c> or failure in <c>Reason</c>.</summary>
    [JsonStringEnumMemberName("modelResult")] ModelResult = 18,
}

/// <summary>Terminal or in-flight status of one run (one turn attempt). The Host's <c>s-state</c>
/// row stores it as a number, so each member's number is the value saved in the store and must
/// never change.</summary>
public enum ConversationRunStatus
{
    /// <summary>Accepted by the Host, not yet picked up by forge-runner.</summary>
    [JsonStringEnumMemberName("queued")] Queued = 0,
    /// <summary>The turn is executing. No live writer.</summary>
    [JsonStringEnumMemberName("running")] Running = 1,
    /// <summary>Written only by the deleted generic tool path; no live writer.</summary>
    [JsonStringEnumMemberName("waitingForTool")] WaitingForTool = 2,
    /// <summary>The turn finished normally, reported by forge-runner.</summary>
    [JsonStringEnumMemberName("completed")] Completed = 3,
    /// <summary>The mission rejected the turn. No live writer.</summary>
    [JsonStringEnumMemberName("rejected")] Rejected = 4,
    /// <summary>The turn was cancelled, recorded by the Host on <c>CancelMissionTurn</c>; or
    /// forge-runner could not prove a provider call finished, reported by forge-runner.</summary>
    [JsonStringEnumMemberName("interrupted")] Interrupted = 5,
    /// <summary>The turn failed, reported by forge-runner or recorded by the Host when a runner
    /// message fails.</summary>
    [JsonStringEnumMemberName("failed")] Failed = 6,
}

/// <summary>Outcome of an Approver decision.</summary>
public enum ConversationApprovalOutcome
{
    [JsonStringEnumMemberName("approved")]          Approved,
    [JsonStringEnumMemberName("revisionRequested")] RevisionRequested,
    [JsonStringEnumMemberName("notApproved")]       NotApproved,
}

/// <summary>The two commands the Conversation service can send the Worker.</summary>
public enum ConversationCommandKind
{
    [JsonStringEnumMemberName("startMission")]       StartMission,
    [JsonStringEnumMemberName("continueAfterTool")]  ContinueAfterTool,
}

/// <summary>An old approver payload. Kept only because forge-runner still sends the
/// <see cref="ConversationProgress.Approval"/> field (always null); the Host ignores it.</summary>
public sealed record ConversationApproval(
    ConversationApprovalOutcome Outcome,
    string? Feedback);

/// <summary>Payload for <see cref="ConversationEventKind.Artifact"/> — a reference to Blob-stored
/// content, never the raw bytes.</summary>
[method: System.Text.Json.Serialization.JsonConstructor]
public sealed record ConversationArtifactReference(
    string ArtifactId,
    string ContentType,
    string? FileName,
    MissionContentReference? Content = null,
    string? RelativePath = null)
{
    public ConversationArtifactReference(string ArtifactId, string ContentType, string? FileName)
        : this(ArtifactId, ContentType, FileName, null, null) { }

    public void Deconstruct(out string artifactId, out string contentType, out string? fileName)
    { artifactId = ArtifactId; contentType = ContentType; fileName = FileName; }
}

/// <summary>An old capability declaration. Kept only because <see cref="ConversationCommand.Capabilities"/>
/// is still on the runner wire; the Host always sends it empty.</summary>
public sealed record ConversationCapabilityDeclaration(
    string Name,
    string Description,
    JsonElement InputSchema);

/// <summary>
/// One durable, canonical fact in a conversation's event log. <see cref="Version"/> is <c>1</c>.
/// <see cref="Sequence"/> is assigned only by <c>ConversationGrain</c>; the runner never supplies it.
/// The payload field that is set matches <see cref="Kind"/>: <see cref="Text"/> or
/// <see cref="Reason"/> for messages and errors, <see cref="RunStatus"/> for run status,
/// <see cref="Artifact"/> for produced files, and the <c>MissionHands*</c> fields for Hands facts.
/// </summary>
public sealed record ConversationEvent(
    Guid EventId,
    int Version,
    Guid ConversationId,
    Guid? RunId,
    long Sequence,
    ConversationEventKind Kind,
    ConversationParticipant Participant,
    int? Attempt,
    string? Text,
    string? Reason,
    ConversationArtifactReference? Artifact,
    ConversationRunStatus? RunStatus,
    DateTimeOffset OccurredAtUtc,
    MissionToolRequest? MissionHandsRequest = null,
    MissionToolOutcome? MissionHandsOutcome = null,
    int? StepOrdinal = null,
    StepLocation? StepLocation = null);

/// <summary>Compact operational checkpoint for a conversation, returned by
/// <c>GET /conversations/{conversationId}</c>. The event log, not this snapshot, is canonical.</summary>
/// <param name="PinnedLaunch">The mission launch the conversation was created with.</param>
public sealed record ConversationSnapshot(
    Guid ConversationId,
    Guid? ActiveRunId,
    long LastSequence,
    ConversationRunStatus Status,
    DateTimeOffset UpdatedAtUtc,
    ConversationPurpose Purpose,
    Guid? ProjectId,
    DurableMissionLaunch? PinnedLaunch);

/// <summary>
/// Command queue body sent from the Conversation service to the Worker over the
/// <c>mission-command</c> queue. <see cref="CommandId"/> is generated by the submitting client and
/// is the queue's <c>MessageId</c>; <see cref="ConversationId"/> is the queue's <c>SessionId</c>.
/// Carries mission, goal/continuation, and capability declarations so the Worker needs no
/// conversation-store read. Contains neither credentials nor local workspace paths.
/// </summary>
/// <param name="RunId">The turn attempt this command runs. The Host always sets it.</param>
/// <param name="MissionRef">Always <c>"Durable"</c>: the mission travels in <see cref="Launch"/>.</param>
/// <param name="Capabilities">Always empty. <see cref="Capabilities"/> and <see cref="ProjectGoal"/>
/// are left from deleted features and stay on the runner wire until forge-runner drops them.</param>
/// <param name="MemberId">The platform member that owns the conversation (Phase 52.1). Set by the
/// Host from the conversation's owner; forge-runner settles each command's run segment to it. Null
/// only on historic bodies, which the runner logs as unsettled.</param>
/// <param name="MissionInput">The earlier turns of a Mission Conversation, as a
/// <see cref="MissionHistory"/> body written by <see cref="MissionHistoryJson"/> (Phase 58). It never
/// holds this turn's message: <see cref="Goal"/> keeps its one meaning — what the user typed. A
/// continuation of the turn carries the same reference as its start command. Null means there is no
/// history to send.</param>
/// <remarks>Phase 54 Task 8: every body field (<see cref="Goal"/>, the tool result content,
/// <see cref="ProjectGoal"/>, <see cref="OpaqueContinuation"/>, <see cref="MissionInput"/>) is a
/// <see cref="ConversationBodyReference"/>; the runner reads each through the Host body route.</remarks>
public sealed record ConversationCommand(
    Guid CommandId,
    Guid ConversationId,
    Guid? RunId,
    ConversationCommandKind Kind,
    string MissionRef,
    ConversationBodyReference Goal,
    ConversationCapabilityDeclaration[] Capabilities,
    ConversationToolResultWire? ToolResult,
    ConversationBodyReference? ProjectGoal = null,
    DurableMissionLaunch? Launch = null,
    ConversationBodyReference? OpaqueContinuation = null,
    string? ProviderToolCallId = null,
    Guid? TurnId = null,
    Guid? MemberId = null,
    ConversationBodyReference? MissionInput = null,
    ConversationBodyReference? NamedInputs = null,
    ConversationBodyReference? Workspace = null,
    ConversationBodyReference? ProducedFiles = null);

/// <summary>
/// Progress queue body sent from the Worker to the Conversation service over the
/// <c>conversation-progress</c> queue. <see cref="EventId"/> is generated once by the Worker and is
/// the queue's <c>MessageId</c>; <see cref="ConversationId"/> is the queue's <c>SessionId</c>.
/// Deliberately has no sequence — the Conversation service assigns it when converting this fact
/// into the canonical <see cref="ConversationEvent"/> through the grain.
/// </summary>
/// <param name="RunId">The run the fact belongs to; the Host rejects a fact for any other run.</param>
/// <param name="Approval">Left from deleted features with <see cref="ToolRequest"/> and
/// <see cref="ToolResult"/>; forge-runner always sends them null and the Host ignores them. They
/// stay on the runner wire until forge-runner drops them.</param>
/// <remarks>Phase 54 Task 8: every body field is a <see cref="ConversationBodyReference"/> whose
/// chunks precede this fact in the same session. <see cref="DeltaText"/> is the only inline text,
/// and only on a live <see cref="ConversationEventKind.ParticipantDelta"/>.</remarks>
public sealed record ConversationProgress(
    Guid EventId,
    Guid ConversationId,
    Guid? RunId,
    ConversationEventKind Kind,
    ConversationParticipant Participant,
    int? Attempt,
    ConversationBodyReference? Text,
    ConversationBodyReference? Reason,
    ConversationApproval? Approval,
    ConversationToolRequestWire? ToolRequest,
    ConversationToolResultWire? ToolResult,
    ConversationArtifactReference? Artifact,
    ConversationRunStatus? RunStatus,
    DateTimeOffset OccurredAtUtc,
    MissionToolRequestWire? MissionHandsRequest = null,
    // Internal work-queue field, set only on MissionHandsRequested: the runner's saved Core
    // continuation. The Host keeps it in its checkpoint and never copies it into any
    // client-facing event, snapshot, or work item (Phase 52.1).
    ConversationBodyReference? OpaqueContinuation = null,
    string? DeltaText = null,
    ConversationBodyReference? ProducedFiles = null);

/// <summary>An old tool request shape, referenced only by <see cref="ConversationProgress.ToolRequest"/>
/// (always null) until forge-runner drops that field.</summary>
public sealed record ConversationToolRequestWire(
    Guid RequestId,
    string ToolName,
    ConversationBodyReference Arguments);

/// <summary>The client's Hands result as the Host passes it to forge-runner on a
/// <see cref="ConversationCommandKind.ContinueAfterTool"/> command. A null <see cref="Content"/> is
/// empty content.</summary>
public sealed record ConversationToolResultWire(
    Guid RequestId,
    ConversationBodyReference? Content,
    bool IsError);

// --- HTTP request/response contract -------------------------------------------------------
// Tenant/user identity is authenticated at Tier 1 (a later ForgeUI/ForgeAPI adapter) and is
// therefore deliberately absent from every request below — it is never a client-supplied field.

/// <summary><c>GET /conversations/{conversationId}</c> request.</summary>
public sealed record GetConversationRequest(Guid ConversationId);

/// <summary><c>GET /conversations/{conversationId}</c> response (<c>200 OK</c>).</summary>
public sealed record GetConversationResponse(ConversationSnapshot Snapshot);

/// <summary><c>GET /conversations/{conversationId}/events?after={sequence}</c> request. Projected
/// as an SSE stream by the HTTP adapter; the message itself carries no transport framing.</summary>
/// <param name="IncludeDeltas">Also stream live <see cref="ConversationEventKind.ParticipantDelta"/>
/// events (Phase 53.8). Off by default: a reader on an older Contracts version fails on the unknown
/// kind, so it must opt in.</param>
public sealed record ReadConversationEventsRequest(Guid ConversationId, long After, bool IncludeDeltas = false);

/// <summary>Stable, machine-readable failure returned by Host routes.</summary>
public sealed record ConversationApiError(string Code, string Message);

// --- Phase 45 Mission Conversation contracts -----------------------------------------------

public sealed record CreateMissionConversationRequest(Guid ProjectId, Guid CommandId, DurableMissionLaunch Launch)
{
    public string? ProjectName { get; init; }
}

public sealed record CreateMissionConversationResponse(Guid ConversationId, long AcceptedSequence, DurableMissionLaunch Launch);

/// <summary>Changes the project display name for the authenticated member.</summary>
public sealed record RenameMissionProjectRequest(Guid ProjectId, Guid CommandId, string Name);

/// <summary>A member's project identity and its optional hosted display name.</summary>
public sealed record MissionProjectSummary(Guid ProjectId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Name);
public sealed record MissionConversationSummary(Guid ConversationId, Guid ProjectId, DurableMissionLaunch Launch,
    ConversationRunStatus Status, long LastSequence, DateTimeOffset UpdatedAtUtc);
public sealed record ListMissionConversationsRequest(Guid ProjectId);
public sealed record ListMissionConversationsResponse(MissionConversationSummary[] Conversations);
[method: System.Text.Json.Serialization.JsonConstructor]
public sealed record SubmitMissionTurnRequest(
    Guid ConversationId, Guid CommandId, string? Text,
    MissionNamedInputs? Inputs, MissionWorkspaceDescription? Workspace)
{
    public SubmitMissionTurnRequest(Guid ConversationId, Guid CommandId, string Text)
        : this(ConversationId, CommandId, Text, null, null) { }
}
public sealed record SubmitMissionTurnResponse(Guid ConversationId, Guid TurnId, Guid TurnAttemptId, long AcceptedSequence, ConversationRunStatus Status);
public sealed record CancelMissionTurnRequest(Guid ConversationId, Guid TurnId, Guid TurnAttemptId, Guid CommandId);
public sealed record CancelMissionTurnResponse(Guid ConversationId, Guid TurnId, Guid TurnAttemptId,
    long AcceptedSequence, ConversationRunStatus Status);
