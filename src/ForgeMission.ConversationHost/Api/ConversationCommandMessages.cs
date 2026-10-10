using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;

namespace ForgeMission.ConversationHost.Api;

/// <summary>
/// The one place each of the 17 Conversation commands is validated, applied, and answered
/// (Phase 52.1). Commands arrive only over <c>conversation-ingress</c>; each answer is the
/// <see cref="ConversationReply"/> sent on <c>conversation-reply</c>. Every command runs as the
/// platform member the trusted edge resolved; a conversation another member owns is not found.
/// Response bodies are the existing Contracts DTOs, and never carry a body (B13).
///
/// Bodies (Phase 54 Task 8): the nine body-bearing commands arrive as <c>*Ingress</c> records whose
/// body fields are references to chunks this Host already staged. Each body is committed and
/// verified by <see cref="ConversationBodyIntake"/> before the grain call: invalid → 400
/// <c>invalidRequest</c>, incomplete → 400 <c>bodyIncomplete</c>, a different body under a reused id →
/// 409 <c>commandConflict</c>.
/// </summary>
public sealed class ConversationCommandMessages(
    IGrainFactory grains, IProjectMissionConversationDirectoryStore directory, IConversationBodyStore bodies)
{
    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;

    /// <summary>Deserializes <paramref name="body"/> as the request <paramref name="messageName"/>
    /// names and applies it. Null when the name is not a command; throws <see cref="JsonException"/>
    /// for a body that is not that request.</summary>
    public Task<ConversationReply>? DispatchAsync(string messageName, Guid memberId, BinaryData body) => messageName switch
    {
        ConversationMessageNames.StartConversation => StartConversationAsync(memberId, Read(body, Json.StartConversationIngress)),
        ConversationMessageNames.SubmitConversationCommand => SubmitConversationCommandAsync(memberId, Read(body, Json.SubmitConversationCommandIngress)),
        ConversationMessageNames.SubmitToolResult => SubmitToolResultAsync(memberId, Read(body, Json.SubmitToolResultIngress)),
        ConversationMessageNames.CreateProjectMissionContainer => CreateProjectMissionContainerAsync(memberId, Read(body, Json.CreateProjectMissionContainerIngress)),
        ConversationMessageNames.StartProjectMissionRun => StartProjectMissionRunAsync(memberId, Read(body, Json.StartProjectMissionRunIngress)),
        ConversationMessageNames.CreateMissionConversation => CreateMissionConversationAsync(memberId, Read(body, Json.CreateMissionConversationRequest)),
        ConversationMessageNames.SubmitMissionTurn => SubmitMissionTurnAsync(memberId, Read(body, Json.SubmitMissionTurnIngress)),
        ConversationMessageNames.RetryMissionTurn => RetryMissionTurnAsync(memberId, Read(body, Json.RetryMissionTurnRequest)),
        ConversationMessageNames.CancelMissionTurn => CancelMissionTurnAsync(memberId, Read(body, Json.CancelMissionTurnRequest)),
        ConversationMessageNames.StartEvaluation => StartEvaluationAsync(memberId, Read(body, Json.StartEvaluationIngress)),
        ConversationMessageNames.AttachMissionHands => AttachMissionHandsAsync(memberId, Read(body, Json.AttachMissionHandsRequest)),
        ConversationMessageNames.DetachMissionHands => DetachMissionHandsAsync(memberId, Read(body, Json.DetachMissionHandsRequest)),
        ConversationMessageNames.SubmitMissionHandsResult => SubmitMissionHandsResultAsync(memberId, Read(body, Json.SubmitMissionToolResultIngress)),
        ConversationMessageNames.ClaimMissionHandsWork => ClaimMissionHandsWorkAsync(memberId, Read(body, Json.ClaimMissionHandsWorkRequest)),
        ConversationMessageNames.BeginMissionHandsConfirmation => BeginMissionHandsConfirmationAsync(memberId, Read(body, Json.BeginMissionHandsConfirmationRequest)),
        ConversationMessageNames.CancelMissionHandsAttempt => CancelMissionHandsAttemptAsync(memberId, Read(body, Json.CancelMissionHandsAttemptIngress)),
        ConversationMessageNames.RecoverMissionHandsInFlight => RecoverMissionHandsInFlightAsync(memberId, Read(body, Json.RecoverMissionHandsInFlightRequest)),
        _ => null,
    };

    // ═══════════════════════════════ Legacy conversation commands ═══════════════════════════════

    public async Task<ConversationReply> StartConversationAsync(Guid memberId, StartConversationIngress request)
    {
        if (await AdmitAsync(memberId, ConversationDeterministicIds.Conversation(request.CommandId),
                [new(request.Goal, request.CommandId, ConversationBodyFields.Goal)], request.Goal) is { } rejected)
            return rejected;
        var result = await ConversationApiEndpoints.HandleStartConversationAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(201, new StartConversationResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.RunId!.Value, result.Acceptance.AcceptedSequence, result.Acceptance.Status),
                Json.StartConversationResponse),
            _ => LegacyError(result),
        };
    }

    public async Task<ConversationReply> SubmitConversationCommandAsync(Guid memberId, SubmitConversationCommandIngress request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;
        if (await AdmitAsync(memberId, request.ConversationId,
                [new(request.Text, request.CommandId, ConversationBodyFields.Text)], request.Text) is { } rejected)
            return rejected;
        var result = await ConversationApiEndpoints.HandleSubmitCommandAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(202, new SubmitConversationCommandResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.RunId!.Value, result.Acceptance.AcceptedSequence, result.Acceptance.Status),
                Json.SubmitConversationCommandResponse),
            _ => LegacyError(result),
        };
    }

    public async Task<ConversationReply> SubmitToolResultAsync(Guid memberId, SubmitToolResultIngress request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;
        if (await AdmitAsync(memberId, request.ConversationId, [new(request.Content, request.CommandId, ConversationBodyFields.Content)]) is { } rejected)
            return rejected;
        var result = await ConversationApiEndpoints.HandleSubmitToolResultAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(202, new SubmitToolResultResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.RunId!.Value, result.Acceptance.AcceptedSequence, result.Acceptance.Status),
                Json.SubmitToolResultResponse),
            _ => LegacyError(result),
        };
    }

    // ═══════════════════════════════════ Project Mission runs ═══════════════════════════════════

    public async Task<ConversationReply> CreateProjectMissionContainerAsync(Guid memberId, CreateProjectMissionContainerIngress request)
    {
        if (await AdmitAsync(memberId, ConversationDeterministicIds.Conversation(request.CommandId),
                [new(request.ProjectGoal, request.CommandId, ConversationBodyFields.ProjectGoal)], request.ProjectGoal) is { } rejected)
            return rejected;
        var result = await ConversationApiEndpoints.HandleCreateProjectMissionContainerAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(201, new CreateProjectMissionContainerResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.AcceptedSequence),
                Json.CreateProjectMissionContainerResponse),
            ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", result.Reason ?? "Invalid Project Mission create."),
            _ => Error(409, "commandConflict", result.Reason ?? "Project Mission create conflicts."),
        };
    }

    public async Task<ConversationReply> StartProjectMissionRunAsync(Guid memberId, StartProjectMissionRunIngress request)
    {
        if (RejectProjectMissionRun(request) is { } rejected)
            return rejected;
        if (await AdmitAsync(memberId, request.ContainerId, [new(request.Input, request.CommandId, ConversationBodyFields.Input)]) is { } bodyRejected)
            return bodyRejected;
        if (string.IsNullOrWhiteSpace(await bodies.ReadAsync(ConversationAddress.ForMember(memberId, request.ContainerId), request.Input, CancellationToken.None)))
            return Error(400, "invalidRequest", "Project Mission input is invalid.");

        var result = await ConversationApiEndpoints.HandleStartProjectMissionRunAsync(memberId, request, grains);
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => Body(202, new StartProjectMissionRunResponse(
                    result.Acceptance!.ConversationId, result.Acceptance.RunId!.Value, result.Acceptance.AcceptedSequence, result.Acceptance.Status),
                Json.StartProjectMissionRunResponse),
            ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", result.Reason ?? "Invalid Project Mission run."),
            ConversationCommandOutcome.NotFound => Error(404, "notFound", "The Project Mission container was not found."),
            // Kept apart from Conflict: a surface must tell "one run at a time" from a contradictory request.
            ConversationCommandOutcome.RunAlreadyActive => Error(409, "runAlreadyActive", result.Reason ?? "A run is active."),
            _ => Error(409, "commandConflict", result.Reason ?? "Project Mission run conflicts."),
        };
    }

    /// <summary>The Project run checks whose error codes a surface distinguishes (an unknown
    /// mission is not the same failure as a malformed package or a missing input).</summary>
    private static ConversationReply? RejectProjectMissionRun(StartProjectMissionRunIngress request)
    {
        string? packageReason = null;
        if (request.Launch is null && !ProjectMissionNames.IsKnown(request.Mission))
            return Error(400, "unknownMission", "The selected mission is not supported.");
        if (request.Launch is not null && (!string.Equals(request.Mission, "Durable", StringComparison.Ordinal) ||
            !DurableMissionPackageAdmission.TryValidate(request.Launch, out packageReason)))
            return Error(400, "invalidRequest", packageReason ?? "The immutable durable package is invalid.");
        if (request.Input is null)
            return Error(400, "invalidRequest", "Project Mission input is invalid.");
        return null;
    }

    // ═════════════════════════════════ Mission Conversations ═════════════════════════════════

    public async Task<ConversationReply> StageMissionContentChunkAsync(Guid memberId, MissionContentChunkEnvelope chunk,
        CancellationToken ct)
    {
        if (RejectContentChunk(chunk) is { } invalid)
            return invalid;
        if (await NotOwnedAsync(memberId, chunk.ConversationId) is { } notFound)
            return notFound;
        try
        {
            var outcome = await bodies.StageContentAsync(ConversationAddress.ForMember(memberId, chunk.ConversationId),
                chunk.Reference, chunk.Index, chunk.Bytes, ct);
            return outcome == BodyCommitOutcome.Committed ? new ConversationReply(202, null, null)
                : Error(409, "contentConflict", "Different content is already staged for this identity.");
        }
        catch (ArgumentException)
        {
            return Error(400, "invalidRequest", "The content descriptor or chunk is invalid.");
        }
    }

    public async Task<ConversationReply> CreateMissionConversationAsync(Guid memberId, CreateMissionConversationRequest request)
    {
        var result = await ConversationApiEndpoints.HandleCreateMissionConversationAsync(memberId, request, grains);
        if (result.Outcome != ConversationCommandOutcome.Accepted)
            return result.Outcome == ConversationCommandOutcome.Invalid
                ? Error(400, "invalidRequest", result.Reason ?? "Invalid Mission Conversation.")
                : Error(409, "commandConflict", result.Reason ?? "Mission Conversation conflicts.");

        var snapshot = await ConversationApiEndpoints.TryGetExistingSnapshotAsync(Grain(memberId, result.Acceptance!.ConversationId))
            ?? throw new InvalidOperationException("An accepted Mission Conversation has no snapshot.");
        var summary = new MissionConversationSummary(snapshot.ConversationId, request.ProjectId, snapshot.PinnedLaunch!, snapshot.Status,
            snapshot.LastSequence, snapshot.UpdatedAtUtc);
        await directory.UpsertAsync(ConversationAddress.MemberTenant(memberId), summary, CancellationToken.None);
        return Body(201, new CreateMissionConversationResponse(summary.ConversationId, summary.LastSequence, summary.Launch),
            Json.CreateMissionConversationResponse);
    }

    public async Task<ConversationReply> SubmitMissionTurnAsync(Guid memberId, SubmitMissionTurnIngress request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;
        if ((request.Text is null) == (request.Inputs is null) || request.Workspace is not null)
            return Error(400, "invalidRequest", "A turn requires exactly one text or named-input body and no workspace.");
        var expected = request.Text is not null
            ? new ExpectedBody(request.Text, request.CommandId, ConversationBodyFields.Text)
            : new ExpectedBody(request.Inputs, request.CommandId, ConversationBodyFields.MissionInputs);
        if (await AdmitAsync(memberId, request.ConversationId, [expected], request.Text) is { } rejected)
            return rejected;

        var result = await Grain(memberId, request.ConversationId).AcceptMissionConversationTurnAsync(
            new MissionConversationTurnInput(request.CommandId, null, false, ConversationBodyJson.Serialize(request.Text),
                ConversationBodyJson.Serialize(request.Inputs), ConversationBodyJson.Serialize(request.Workspace)));
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => TurnAccepted(request.ConversationId, result.Acceptance!),
            ConversationCommandOutcome.RunAlreadyActive => Error(409, "runAlreadyActive", result.Reason ?? "A turn is active."),
            ConversationCommandOutcome.NotFound => Error(404, "notFound", result.Reason ?? "Conversation not found."),
            ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", result.Reason ?? "Invalid named inputs."),
            _ => Error(409, "commandConflict", result.Reason ?? "Turn conflicts."),
        };
    }

    public async Task<ConversationReply> RetryMissionTurnAsync(Guid memberId, RetryMissionTurnRequest request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;

        var result = await Grain(memberId, request.ConversationId).AcceptMissionConversationTurnAsync(
            new MissionConversationTurnInput(request.CommandId, request.TurnId, true, null));
        return result.Outcome == ConversationCommandOutcome.Accepted
            ? TurnAccepted(request.ConversationId, result.Acceptance!)
            : Error(409, "commandConflict", result.Reason ?? "Retry conflicts.");
    }

    public async Task<ConversationReply> CancelMissionTurnAsync(Guid memberId, CancelMissionTurnRequest request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;

        var result = await Grain(memberId, request.ConversationId).CancelMissionConversationTurnAsync(
            new MissionConversationCancelInput(request.CommandId, request.TurnId, request.TurnAttemptId));
        return result.Outcome == ConversationCommandOutcome.Accepted
            ? Body(202, new CancelMissionTurnResponse(request.ConversationId, request.TurnId, request.TurnAttemptId,
                    result.Acceptance!.AcceptedSequence, result.Acceptance.Status),
                Json.CancelMissionTurnResponse)
            : Error(409, "commandConflict", result.Reason ?? "Cancel conflicts.");
    }

    /// <summary>Answers ids and status only (B13); the projection is read through GetEvaluation.</summary>
    public async Task<ConversationReply> StartEvaluationAsync(Guid memberId, StartEvaluationIngress request)
    {
        var conversationId = ConversationDeterministicIds.EvaluationConversation(request.EvaluationResultId);
        if (await AdmitAsync(memberId, conversationId,
                [new(request.Input, request.EvaluationResultId, ConversationBodyFields.Input)], request.Input) is { } rejected)
            return rejected;
        var result = await ConversationApiEndpoints.HandleStartEvaluationAsync(memberId, request, grains);
        if (result.Outcome != ConversationCommandOutcome.Accepted)
            return Error(400, "invalidRequest", result.Reason ?? "Evaluation rejected.");
        var snapshot = await ConversationApiEndpoints.TryGetExistingSnapshotAsync(Grain(memberId, conversationId))
            ?? throw new InvalidOperationException("An accepted evaluation has no snapshot.");
        return Body(202, new StartEvaluationResponse(request.EvaluationResultId, conversationId,
            snapshot.EvaluationTurnId!.Value, snapshot.EvaluationTurnAttemptId!.Value, snapshot.Status), Json.StartEvaluationResponse);
    }

    // ═══════════════════════════════════════ Mission hands ═══════════════════════════════════════

    public Task<ConversationReply> AttachMissionHandsAsync(Guid memberId, AttachMissionHandsRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleAttachMissionHandsAsync(memberId, request, grains));

    public Task<ConversationReply> DetachMissionHandsAsync(Guid memberId, DetachMissionHandsRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleDetachMissionHandsAsync(memberId, request, grains));

    public Task<ConversationReply> SubmitMissionHandsResultAsync(Guid memberId, SubmitMissionToolResultIngress request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleSubmitMissionHandsResultAsync(memberId, request, grains),
            [new(request.Content, request.CommandId, ConversationBodyFields.Content, Required: false),
             new(request.Reason, request.CommandId, ConversationBodyFields.Reason, Required: false)]);

    public Task<ConversationReply> BeginMissionHandsConfirmationAsync(Guid memberId, BeginMissionHandsConfirmationRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleBeginMissionHandsConfirmationAsync(memberId, request, grains));

    public Task<ConversationReply> CancelMissionHandsAttemptAsync(Guid memberId, CancelMissionHandsAttemptIngress request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleCancelMissionHandsAttemptAsync(memberId, request, grains),
            [new(request.Reason, ConversationIngressBodies.CancelOwner(request.ToolRequestId), ConversationBodyFields.Reason)], request.Reason);

    public Task<ConversationReply> RecoverMissionHandsInFlightAsync(Guid memberId, RecoverMissionHandsInFlightRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleRecoverMissionHandsInFlightAsync(memberId, request, grains));

    /// <summary>A claim acknowledges with status only (B13), even when it wins nothing: a missing or
    /// stale lease is an ordinary result the Application rejects before Bob admission. The winning
    /// claim names the request; Bob reads it through GetMissionHandsWork.</summary>
    public async Task<ConversationReply> ClaimMissionHandsWorkAsync(Guid memberId, ClaimMissionHandsWorkRequest request)
    {
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;
        return Body(200, await ConversationApiEndpoints.HandleClaimMissionHandsWorkAsync(memberId, request, grains), Json.ClaimMissionHandsWorkResponse);
    }

    private async Task<ConversationReply> HandsAsync(Guid memberId, Guid conversationId, Func<Task<MissionHandsResult>> operation,
        ExpectedBody[]? expected = null, params ConversationBodyReference?[] nonBlank)
    {
        if (await NotOwnedAsync(memberId, conversationId) is { } notFound)
            return notFound;
        if (expected is not null && await AdmitAsync(memberId, conversationId, expected, nonBlank) is { } rejected)
            return rejected;
        var result = await operation();
        return result.AcceptedSequence is null && result.Reason is not null
            ? Error(409, "missionHandsConflict", result.Reason)
            : Body(200, result, Json.MissionHandsResult);
    }

    // ═══════════════════════════════════════════ Helpers ═══════════════════════════════════════════

    private static ConversationReply? RejectContentChunk(MissionContentChunkEnvelope chunk)
    {
        if (chunk.Reference.ByteLength > MissionContentLimits.MaxContentBytes ||
            JsonSerializer.SerializeToUtf8Bytes(chunk.Reference, Json.MissionContentReference).Length > MissionContentLimits.MaxDescriptorBytes)
            return Error(413, "contentTooLarge", "Content exceeds its fixed limit.");
        if (chunk.ConversationId == Guid.Empty || chunk.OwnerCommandId == Guid.Empty ||
            chunk.Reference.ByteLength < 0 || chunk.Reference.Kind != MissionContentKind.Input ||
            !IsInputSlot(chunk.Slot) || chunk.Reference.ContentId != ConversationDeterministicIds.Body(
                chunk.OwnerCommandId, "mission-content/" + chunk.Slot))
            return Error(400, "invalidRequest", "The content identity or slot is invalid.");
        var length = (int)chunk.Reference.ByteLength;
        if (chunk.Count != ConversationBodyLimits.ChunkCount(length) || chunk.Index < 0 || chunk.Index >= chunk.Count ||
            chunk.Bytes.Length != ConversationBodyLimits.ChunkLength(length, chunk.Index))
            return Error(400, "invalidRequest", "The content chunk sequence or length is invalid.");
        return null;
    }

    private static bool IsInputSlot(string slot) => slot.StartsWith("input/", StringComparison.Ordinal) &&
        slot.Length > 6 && char.IsAsciiLetter(slot[6]) &&
        slot.AsSpan(7).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_") < 0;

    /// <summary>Commits and verifies a command's bodies before its grain call; null when every
    /// body is stored. <paramref name="nonBlank"/> are bodies whose text must not be blank.</summary>
    private async Task<ConversationReply?> AdmitAsync(Guid memberId, Guid conversationId, ExpectedBody[] expected,
        params ConversationBodyReference?[] nonBlank)
    {
        var intake = await new ConversationBodyIntake(bodies).CommitAsync(
            ConversationAddress.ForMember(memberId, conversationId), expected, CancellationToken.None);
        return intake.Outcome switch
        {
            BodyIntakeOutcome.Accepted when nonBlank.Any(body => body is not null && string.IsNullOrWhiteSpace(intake.Text(body))) =>
                Error(400, "invalidRequest", "A required text is blank."),
            BodyIntakeOutcome.Accepted => null,
            BodyIntakeOutcome.Incomplete => Error(400, "bodyIncomplete", intake.Reason ?? "A body is incomplete."),
            BodyIntakeOutcome.Conflict => Error(409, "commandConflict", intake.Reason ?? "A different body was already recorded."),
            _ => Error(400, "invalidRequest", intake.Reason ?? "A body is invalid."),
        };
    }

    /// <summary>Not found when <paramref name="conversationId"/> has no conversation owned by
    /// <paramref name="memberId"/>. An empty id is left to the handler's own validation.</summary>
    private async Task<ConversationReply?> NotOwnedAsync(Guid memberId, Guid conversationId)
    {
        if (conversationId == Guid.Empty)
            return null;
        return await ConversationApiEndpoints.TryGetExistingSnapshotAsync(Grain(memberId, conversationId)) is null
            ? Error(404, "notFound", "Conversation not found.")
            : null;
    }

    private IConversationGrain Grain(Guid memberId, Guid conversationId) =>
        ConversationApiEndpoints.MemberGrain(memberId, conversationId, grains);

    private static ConversationReply TurnAccepted(Guid conversationId, ConversationCommandAcceptance acceptance) =>
        Body(202, new SubmitMissionTurnResponse(conversationId, acceptance.TurnId!.Value, acceptance.RunId!.Value,
            acceptance.AcceptedSequence, acceptance.Status), Json.SubmitMissionTurnResponse);

    private static ConversationReply LegacyError(ConversationCommandOutcomeResult result) => result.Outcome switch
    {
        ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", result.Reason ?? "Bad request."),
        ConversationCommandOutcome.NotFound => Error(404, "notFound", "Conversation not found."),
        _ => Error(409, "commandConflict", result.Reason ?? "Conflict."),
    };

    private static ConversationReply Body<T>(int status, T body, JsonTypeInfo<T> type) =>
        new(status, JsonSerializer.Serialize(body, type), null);

    private static ConversationReply Error(int status, string code, string message) =>
        new(status, null, new ConversationApiError(code, message));

    private static T Read<T>(BinaryData body, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(body.ToMemory().Span, type) ?? throw new JsonException("The message body is null.");
}
