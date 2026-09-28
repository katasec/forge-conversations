using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;

namespace ForgeMission.ConversationHost.Api;

/// <summary>A command's transport-neutral reply plus the HTTP-only presentation hints the
/// temporary HTTP command routes still honour. The ingress consumer sends only <see cref="Reply"/>.</summary>
/// <param name="Location">The <c>Location</c> header of a 201/202 HTTP answer.</param>
/// <param name="RetryAfter">Whether the HTTP answer carries <c>Retry-After: 1</c>.</param>
/// <param name="PlainTextErrors">Whether the route's established HTTP error shape is plain text
/// (the three legacy <c>/conversations</c> routes) rather than <see cref="ConversationApiError"/> JSON.</param>
public sealed record ConversationCommandReply(
    ConversationReply Reply, string? Location = null, bool RetryAfter = false, bool PlainTextErrors = false);

/// <summary>
/// The one place each of the 17 Conversation commands is validated, applied, and answered
/// (Phase 52.1). Both transports use it: the <c>conversation-ingress</c> consumer and, until the
/// edge moves every command onto the bus, the HTTP command routes. Every command runs as the
/// platform member the trusted edge resolved; a conversation another member owns is not found.
/// Response bodies are the existing Contracts DTOs, unchanged.
/// </summary>
public sealed class ConversationCommandMessages(IGrainFactory grains, IProjectMissionConversationDirectoryStore directory)
{
    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;

    /// <summary>Deserializes <paramref name="body"/> as the request <paramref name="messageName"/>
    /// names and applies it. Null when the name is not a command; throws <see cref="JsonException"/>
    /// for a body that is not that request.</summary>
    public Task<ConversationCommandReply>? DispatchAsync(string messageName, Guid memberId, BinaryData body) => messageName switch
    {
        ConversationMessageNames.StartConversation => StartConversationAsync(memberId, Read(body, Json.StartConversationRequest)),
        ConversationMessageNames.SubmitConversationCommand => SubmitConversationCommandAsync(memberId, Read(body, Json.SubmitConversationCommandRequest)),
        ConversationMessageNames.SubmitToolResult => SubmitToolResultAsync(memberId, Read(body, Json.SubmitToolResultRequest)),
        ConversationMessageNames.CreateProjectMissionContainer => CreateProjectMissionContainerAsync(memberId, Read(body, Json.CreateProjectMissionContainerRequest)),
        ConversationMessageNames.StartProjectMissionRun => StartProjectMissionRunAsync(memberId, Read(body, Json.StartProjectMissionRunRequest)),
        ConversationMessageNames.CreateMissionConversation => CreateMissionConversationAsync(memberId, Read(body, Json.CreateMissionConversationRequest)),
        ConversationMessageNames.SubmitMissionTurn => SubmitMissionTurnAsync(memberId, Read(body, Json.SubmitMissionTurnRequest)),
        ConversationMessageNames.RetryMissionTurn => RetryMissionTurnAsync(memberId, Read(body, Json.RetryMissionTurnRequest)),
        ConversationMessageNames.CancelMissionTurn => CancelMissionTurnAsync(memberId, Read(body, Json.CancelMissionTurnRequest)),
        ConversationMessageNames.StartEvaluation => StartEvaluationAsync(memberId, Read(body, Json.StartEvaluationRequest)),
        ConversationMessageNames.AttachMissionHands => AttachMissionHandsAsync(memberId, Read(body, Json.AttachMissionHandsRequest)),
        ConversationMessageNames.DetachMissionHands => DetachMissionHandsAsync(memberId, Read(body, Json.DetachMissionHandsRequest)),
        ConversationMessageNames.SubmitMissionHandsResult => SubmitMissionHandsResultAsync(memberId, Read(body, Json.SubmitMissionToolResultRequest)),
        ConversationMessageNames.ClaimMissionHandsWork => ClaimMissionHandsWorkAsync(memberId, Read(body, Json.ClaimMissionHandsWorkRequest)),
        ConversationMessageNames.BeginMissionHandsConfirmation => BeginMissionHandsConfirmationAsync(memberId, Read(body, Json.BeginMissionHandsConfirmationRequest)),
        ConversationMessageNames.CancelMissionHandsAttempt => CancelMissionHandsAttemptAsync(memberId, Read(body, Json.CancelMissionHandsAttemptRequest)),
        ConversationMessageNames.RecoverMissionHandsInFlight => RecoverMissionHandsInFlightAsync(memberId, Read(body, Json.RecoverMissionHandsInFlightRequest)),
        _ => null,
    };

    // ═══════════════════════════════ Legacy conversation commands ═══════════════════════════════

    public async Task<ConversationCommandReply> StartConversationAsync(Guid memberId, StartConversationRequest request)
    {
        var result = await ConversationApiEndpoints.HandleStartConversationAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(201, new StartConversationResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.RunId!.Value, result.Acceptance.AcceptedSequence, result.Acceptance.Status),
                Json.StartConversationResponse, ConversationLocation(result.Acceptance.ConversationId)) with { PlainTextErrors = true },
            _ => LegacyError(result),
        };
    }

    public async Task<ConversationCommandReply> SubmitConversationCommandAsync(Guid memberId, SubmitConversationCommandRequest request)
    {
        var result = await ConversationApiEndpoints.HandleSubmitCommandAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(202, new SubmitConversationCommandResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.RunId!.Value, result.Acceptance.AcceptedSequence, result.Acceptance.Status),
                Json.SubmitConversationCommandResponse, ConversationLocation(result.Acceptance.ConversationId), retryAfter: true) with { PlainTextErrors = true },
            _ => LegacyError(result),
        };
    }

    public async Task<ConversationCommandReply> SubmitToolResultAsync(Guid memberId, SubmitToolResultRequest request)
    {
        var result = await ConversationApiEndpoints.HandleSubmitToolResultAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(202, new SubmitToolResultResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.RunId!.Value, result.Acceptance.AcceptedSequence, result.Acceptance.Status),
                Json.SubmitToolResultResponse, ConversationLocation(result.Acceptance.ConversationId), retryAfter: true) with { PlainTextErrors = true },
            _ => LegacyError(result),
        };
    }

    // ═══════════════════════════════════ Project Mission runs ═══════════════════════════════════

    public async Task<ConversationCommandReply> CreateProjectMissionContainerAsync(Guid memberId, CreateProjectMissionContainerRequest request)
    {
        var result = await ConversationApiEndpoints.HandleCreateProjectMissionContainerAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(201, new CreateProjectMissionContainerResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.AcceptedSequence),
                Json.CreateProjectMissionContainerResponse, ConversationLocation(result.Acceptance.ConversationId)),
            ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", result.Reason ?? "Invalid Project Mission create."),
            _ => Error(409, "commandConflict", result.Reason ?? "Project Mission create conflicts."),
        };
    }

    public async Task<ConversationCommandReply> StartProjectMissionRunAsync(Guid memberId, StartProjectMissionRunRequest request)
    {
        if (RejectProjectMissionRun(request) is { } rejected)
            return rejected;

        var result = await ConversationApiEndpoints.HandleStartProjectMissionRunAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(202, new StartProjectMissionRunResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.RunId!.Value, result.Acceptance.AcceptedSequence, result.Acceptance.Status),
                Json.StartProjectMissionRunResponse, ConversationLocation(result.Acceptance.ConversationId), retryAfter: true),
            ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", result.Reason ?? "Invalid Project Mission run."),
            ConversationCommandOutcome.NotFound => Error(404, "notFound", "The Project Mission container was not found."),
            // Kept apart from Conflict: a surface must tell "one run at a time" from a contradictory request.
            ConversationCommandOutcome.RunAlreadyActive => Error(409, "runAlreadyActive", result.Reason ?? "A run is active."),
            _ => Error(409, "commandConflict", result.Reason ?? "Project Mission run conflicts."),
        };
    }

    /// <summary>The Project run checks whose error codes a surface distinguishes (an unknown
    /// mission is not the same failure as a malformed package or oversized input).</summary>
    private static ConversationCommandReply? RejectProjectMissionRun(StartProjectMissionRunRequest request)
    {
        string? packageReason = null;
        if (request.Launch is null && !ProjectMissionNames.IsKnown(request.Mission))
            return Error(400, "unknownMission", "The selected mission is not supported.");
        if (request.Launch is not null && (!string.Equals(request.Mission, "Durable", StringComparison.Ordinal) ||
            !DurableMissionPackageAdmission.TryValidate(request.Launch, out packageReason)))
            return Error(400, "invalidRequest", packageReason ?? "The immutable durable package is invalid.");
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 32_000 || Encoding.UTF8.GetByteCount(request.Input) > 16_384)
            return Error(400, "invalidRequest", "Project Mission input is invalid.");
        return null;
    }

    // ═════════════════════════════════ Mission Conversations ═════════════════════════════════

    public async Task<ConversationCommandReply> CreateMissionConversationAsync(Guid memberId, CreateMissionConversationRequest request)
    {
        var result = await ConversationApiEndpoints.HandleCreateMissionConversationAsync(memberId, request, grains);
        if (result.Outcome != ConversationCommandOutcome.Accepted)
            return result.Outcome == ConversationCommandOutcome.Invalid
                ? Error(400, "invalidRequest", result.Reason ?? "Invalid Mission Conversation.")
                : Error(409, "commandConflict", result.Reason ?? "Mission Conversation conflicts.");

        var snapshot = (await ConversationApiEndpoints.HandleGetConversationAsync(
            memberId, new GetConversationRequest(result.Acceptance!.ConversationId), grains)).Response!.Snapshot;
        var summary = new MissionConversationSummary(snapshot.ConversationId, request.ProjectId, snapshot.PinnedLaunch!, snapshot.Status,
            snapshot.LastSequence, snapshot.UpdatedAtUtc);
        await directory.UpsertAsync(ConversationAddress.MemberTenant(memberId), summary, CancellationToken.None);
        return Body(201, new CreateMissionConversationResponse(summary.ConversationId, summary.LastSequence, summary.Launch),
            Json.CreateMissionConversationResponse, ConversationLocation(summary.ConversationId));
    }

    public async Task<ConversationCommandReply> SubmitMissionTurnAsync(Guid memberId, SubmitMissionTurnRequest request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;

        var result = await Grain(memberId, request.ConversationId).AcceptMissionConversationTurnAsync(
            new MissionConversationTurnInput(request.CommandId, null, false, request.Text));
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => TurnAccepted(request.ConversationId, result.Acceptance!),
            ConversationCommandOutcome.RunAlreadyActive => Error(409, "runAlreadyActive", result.Reason ?? "A turn is active."),
            ConversationCommandOutcome.NotFound => Error(404, "notFound", result.Reason ?? "Conversation not found."),
            _ => Error(409, "commandConflict", result.Reason ?? "Turn conflicts."),
        };
    }

    public async Task<ConversationCommandReply> RetryMissionTurnAsync(Guid memberId, RetryMissionTurnRequest request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;

        var result = await Grain(memberId, request.ConversationId).AcceptMissionConversationTurnAsync(
            new MissionConversationTurnInput(request.CommandId, request.TurnId, true, null));
        return result.Outcome == ConversationCommandOutcome.Accepted
            ? TurnAccepted(request.ConversationId, result.Acceptance!)
            : Error(409, "commandConflict", result.Reason ?? "Retry conflicts.");
    }

    public async Task<ConversationCommandReply> CancelMissionTurnAsync(Guid memberId, CancelMissionTurnRequest request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;

        var result = await Grain(memberId, request.ConversationId).CancelMissionConversationTurnAsync(
            new MissionConversationCancelInput(request.CommandId, request.TurnId, request.TurnAttemptId));
        return result.Outcome == ConversationCommandOutcome.Accepted
            ? Body(202, new CancelMissionTurnResponse(request.ConversationId, request.TurnId, request.TurnAttemptId,
                    result.Acceptance!.AcceptedSequence, result.Acceptance.Status),
                Json.CancelMissionTurnResponse, ConversationLocation(request.ConversationId))
            : Error(409, "commandConflict", result.Reason ?? "Cancel conflicts.");
    }

    public async Task<ConversationCommandReply> StartEvaluationAsync(Guid memberId, StartEvaluationRequest request)
    {
        var result = await ConversationApiEndpoints.HandleStartEvaluationAsync(memberId, request, grains);
        if (result.Outcome != ConversationCommandOutcome.Accepted)
            return Error(400, "invalidRequest", result.Reason ?? "Evaluation rejected.");
        var projection = await ConversationApiEndpoints.EvaluationProjectionAsync(memberId, request.EvaluationResultId, grains);
        return Body(202, new StartEvaluationResponse(projection), Json.StartEvaluationResponse, $"/evaluations/{request.EvaluationResultId}");
    }

    // ═══════════════════════════════════════ Mission hands ═══════════════════════════════════════

    public Task<ConversationCommandReply> AttachMissionHandsAsync(Guid memberId, AttachMissionHandsRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleAttachMissionHandsAsync(memberId, request, grains));

    public Task<ConversationCommandReply> DetachMissionHandsAsync(Guid memberId, DetachMissionHandsRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleDetachMissionHandsAsync(memberId, request, grains));

    public Task<ConversationCommandReply> SubmitMissionHandsResultAsync(Guid memberId, SubmitMissionToolResultRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleSubmitMissionHandsResultAsync(memberId, request, grains));

    public Task<ConversationCommandReply> BeginMissionHandsConfirmationAsync(Guid memberId, BeginMissionHandsConfirmationRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleBeginMissionHandsConfirmationAsync(memberId, request, grains));

    public Task<ConversationCommandReply> CancelMissionHandsAttemptAsync(Guid memberId, CancelMissionHandsAttemptRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleCancelMissionHandsAttemptAsync(memberId, request, grains));

    public Task<ConversationCommandReply> RecoverMissionHandsInFlightAsync(Guid memberId, RecoverMissionHandsInFlightRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleRecoverMissionHandsInFlightAsync(memberId, request, grains));

    /// <summary>A claim answers with the work item, even when it carries no payload: a missing or
    /// stale lease is an ordinary result the Application rejects before Bob admission.</summary>
    public async Task<ConversationCommandReply> ClaimMissionHandsWorkAsync(Guid memberId, ClaimMissionHandsWorkRequest request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;
        return Body(200, await ConversationApiEndpoints.HandleClaimMissionHandsWorkAsync(memberId, request, grains), Json.MissionHandsWorkItem);
    }

    private async Task<ConversationCommandReply> HandsAsync(Guid memberId, Guid conversationId, Func<Task<MissionHandsResult>> operation)
    {
        if (await NotOwnedAsync(memberId, conversationId) is { } notFound)
            return notFound;
        var result = await operation();
        return result.AcceptedSequence is null && result.Reason is not null
            ? Error(409, "missionHandsConflict", result.Reason)
            : Body(200, result, Json.MissionHandsResult);
    }

    // ═══════════════════════════════════════════ Helpers ═══════════════════════════════════════════

    /// <summary>Not found when <paramref name="conversationId"/> has no conversation owned by
    /// <paramref name="memberId"/>. An empty id is left to the handler's own validation.</summary>
    private async Task<ConversationCommandReply?> NotOwnedAsync(Guid memberId, Guid conversationId)
    {
        if (conversationId == Guid.Empty)
            return null;
        return await ConversationApiEndpoints.TryGetExistingSnapshotAsync(Grain(memberId, conversationId)) is null
            ? Error(404, "notFound", "Conversation not found.")
            : null;
    }

    private IConversationGrain Grain(Guid memberId, Guid conversationId) =>
        ConversationApiEndpoints.MemberGrain(memberId, conversationId, grains);

    private static ConversationCommandReply TurnAccepted(Guid conversationId, ConversationCommandAcceptance acceptance) =>
        Body(202, new SubmitMissionTurnResponse(conversationId, acceptance.TurnId!.Value, acceptance.RunId!.Value,
            acceptance.AcceptedSequence, acceptance.Status), Json.SubmitMissionTurnResponse, ConversationLocation(conversationId));

    private static ConversationCommandReply LegacyError(ConversationCommandOutcomeResult result) => result.Outcome switch
    {
        ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", result.Reason ?? "Bad request."),
        ConversationCommandOutcome.NotFound => Error(404, "notFound", "Conversation not found."),
        _ => Error(409, "commandConflict", result.Reason ?? "Conflict."),
    } with { PlainTextErrors = true };

    private static string ConversationLocation(Guid conversationId) => $"/conversations/{conversationId}";

    private static ConversationCommandReply Body<T>(int status, T body, JsonTypeInfo<T> type, string? location = null, bool retryAfter = false) =>
        new(new ConversationReply(status, JsonSerializer.Serialize(body, type), null), location, retryAfter);

    private static ConversationCommandReply Error(int status, string code, string message) =>
        new(new ConversationReply(status, null, new ConversationApiError(code, message)));

    private static T Read<T>(BinaryData body, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(body.ToMemory().Span, type) ?? throw new JsonException("The message body is null.");
}
