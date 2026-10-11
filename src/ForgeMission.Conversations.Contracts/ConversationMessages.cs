namespace ForgeMission.Conversations.Contracts;

/// <summary>
/// The command messages a trusted edge sends to the Conversation Host over the
/// <c>conversation-ingress</c> queue (Phase 52.1). Each name is the edge's public message name
/// (<c>POST /api/{MessageName}</c>) and selects the request DTO carried as the message body.
/// Queries are not listed: they stay direct HTTP reads on the Host.
/// </summary>
public static class ConversationMessageNames
{
    public const string StartConversation = nameof(StartConversation);
    public const string SubmitConversationCommand = nameof(SubmitConversationCommand);
    public const string SubmitToolResult = nameof(SubmitToolResult);
    public const string CreateProjectMissionContainer = nameof(CreateProjectMissionContainer);
    public const string StartProjectMissionRun = nameof(StartProjectMissionRun);
    public const string CreateMissionConversation = nameof(CreateMissionConversation);
    public const string SubmitMissionTurn = nameof(SubmitMissionTurn);
    public const string StageMissionContentChunk = nameof(StageMissionContentChunk);
    public const string RetryMissionTurn = nameof(RetryMissionTurn);
    public const string CancelMissionTurn = nameof(CancelMissionTurn);
    public const string StartEvaluation = nameof(StartEvaluation);
    public const string AttachMissionHands = nameof(AttachMissionHands);
    public const string DetachMissionHands = nameof(DetachMissionHands);
    public const string SubmitMissionHandsResult = nameof(SubmitMissionHandsResult);
    public const string ClaimMissionHandsWork = nameof(ClaimMissionHandsWork);
    public const string BeginMissionHandsConfirmation = nameof(BeginMissionHandsConfirmation);
    public const string CancelMissionHandsAttempt = nameof(CancelMissionHandsAttempt);
    public const string RecoverMissionHandsInFlight = nameof(RecoverMissionHandsInFlight);

    /// <summary>Every command message name, in declaration order.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        StartConversation, SubmitConversationCommand, SubmitToolResult, CreateProjectMissionContainer,
        StartProjectMissionRun, CreateMissionConversation, SubmitMissionTurn, RetryMissionTurn,
        CancelMissionTurn, StartEvaluation, AttachMissionHands, DetachMissionHands,
        SubmitMissionHandsResult, ClaimMissionHandsWork, BeginMissionHandsConfirmation,
        CancelMissionHandsAttempt, RecoverMissionHandsInFlight, StageMissionContentChunk,
    ];
}

/// <summary>
/// The query messages a trusted edge serves as <c>POST /api/{MessageName}</c> (Phase 52.1 Task 7).
/// Unlike commands they do not travel over the bus: the edge reads them directly from the Host's
/// HTTP read routes as the platform-resolved member. <see cref="StreamConversationEvents"/> is the
/// event stream, carried by <see cref="ReadConversationEventsRequest"/> and answered as SSE.
/// </summary>
public static class ConversationQueryNames
{
    public const string GetConversation = nameof(GetConversation);
    public const string ListMissionConversations = nameof(ListMissionConversations);
    public const string GetEvaluation = nameof(GetEvaluation);
    public const string GetMissionHandsWork = nameof(GetMissionHandsWork);
    public const string GetMissionContent = nameof(GetMissionContent);
    public const string ListProjectRuns = nameof(ListProjectRuns);
    public const string GetProjectRun = nameof(GetProjectRun);
    public const string ListProjectRunEvents = nameof(ListProjectRunEvents);
    public const string GetProjectCommand = nameof(GetProjectCommand);
    public const string StreamConversationEvents = nameof(StreamConversationEvents);

    /// <summary>Every query message name, in declaration order.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        GetConversation, ListMissionConversations, GetEvaluation, GetMissionHandsWork, ListProjectRuns,
        GetProjectRun, ListProjectRunEvents, GetProjectCommand, StreamConversationEvents, GetMissionContent,
    ];
}

/// <summary>Application-property names on a <c>conversation-ingress</c> message. Only the trusted
/// edge sets <see cref="MemberId"/>, after resolving the caller's platform key.</summary>
public static class ConversationBusProperties
{
    public const string MessageName = "message_name";
    public const string MemberId = "member_id";
}

/// <summary>The HTTP header that carries the platform-resolved member on a direct Host query.
/// Only the trusted edge sets it; the Host has internal ingress only.</summary>
public static class ConversationMemberHeader
{
    public const string Name = "X-Forge-Member-Id";
}

/// <summary>
/// The Host's answer to one ingress command, sent on the session-enabled <c>conversation-reply</c>
/// queue with <c>SessionId</c> = the request's <c>ReplyToSessionId</c> and <c>CorrelationId</c> =
/// the request's <c>MessageId</c>. <see cref="Status"/> is the HTTP-equivalent status the edge
/// returns. <see cref="BodyJson"/> is the unchanged response DTO for that message; otherwise
/// <see cref="Error"/> explains the failure.
/// </summary>
public sealed record ConversationReply(int Status, string? BodyJson, ConversationApiError? Error);
