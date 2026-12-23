using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;

namespace ForgeMission.ConversationHost.Api;

/// <summary>
/// The one place each Conversation command is validated, applied, and answered
/// (Phase 52.1). Commands arrive only over <c>conversation-ingress</c>; each answer is the
/// <see cref="ConversationReply"/> sent on <c>conversation-reply</c>. Every command runs as the
/// platform member the trusted edge resolved; a conversation another member owns is not found.
/// Response bodies are the existing Contracts DTOs, and never carry a body (B13).
///
/// Bodies (Phase 54 Task 8): the body-bearing commands arrive as <c>*Ingress</c> records whose
/// body fields are references to chunks this Host already staged. The grain checks the run mode
/// and start receipts before verifying inputs. Hands intake verifies
/// before the grain call: invalid → 400
/// <c>invalidRequest</c>, incomplete → 400 <c>bodyIncomplete</c>, a different body under a reused id →
/// 409 <c>commandConflict</c>.
/// </summary>
public sealed class ConversationCommandMessages(
    IGrainFactory grains, IProjectMissionConversationDirectoryStore directory, IConversationBodyStore bodies)
{
    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;
    private static ConversationContractsJsonContext StrictLocal => ConversationContractsJsonContext.StrictLocalRun;

    /// <summary>Deserializes <paramref name="body"/> as the request <paramref name="messageName"/>
    /// names and applies it. Null when the name is not a command; throws <see cref="JsonException"/>
    /// for a body that is not that request.</summary>
    public Task<ConversationReply>? DispatchAsync(string messageName, Guid memberId, BinaryData body) => messageName switch
    {
        ConversationMessageNames.CreateMissionConversation => CreateMissionConversationAsync(memberId, Read(body, Json.CreateMissionConversationRequest)),
        ConversationMessageNames.RenameMissionProject => RenameMissionProjectAsync(memberId, Read(body, Json.RenameMissionProjectRequest)),
        ConversationMessageNames.SubmitMissionTurn => SubmitMissionTurnAsync(memberId, Read(body, Json.SubmitMissionTurnIngress)),
        ConversationMessageNames.StartLocalMissionTurn => StartLocalMissionTurnAsync(memberId, Read(body, StrictLocal.SubmitMissionTurnIngress)),
        ConversationMessageNames.AppendLocalRunFact => AppendLocalRunFactAsync(memberId, Read(body, StrictLocal.AppendLocalRunFactIngress)),
        ConversationMessageNames.RenewLocalRun => RenewLocalRunAsync(memberId, Read(body, StrictLocal.RenewLocalRunRequest)),
        ConversationMessageNames.CancelMissionTurn => CancelMissionTurnAsync(memberId, Read(body, Json.CancelMissionTurnRequest)),
        ConversationMessageNames.AttachMissionHands => AttachMissionHandsAsync(memberId, Read(body, Json.AttachMissionHandsRequest)),
        ConversationMessageNames.DetachMissionHands => DetachMissionHandsAsync(memberId, Read(body, Json.DetachMissionHandsRequest)),
        ConversationMessageNames.SubmitMissionHandsResult => SubmitMissionHandsResultAsync(memberId, Read(body, Json.SubmitMissionToolResultIngress)),
        ConversationMessageNames.ClaimMissionHandsWork => ClaimMissionHandsWorkAsync(memberId, Read(body, Json.ClaimMissionHandsWorkRequest)),
        ConversationMessageNames.CancelMissionHandsAttempt => CancelMissionHandsAttemptAsync(memberId, Read(body, Json.CancelMissionHandsAttemptIngress)),
        ConversationMessageNames.RecoverMissionHandsInFlight => RecoverMissionHandsInFlightAsync(memberId, Read(body, Json.RecoverMissionHandsInFlightRequest)),
        _ => null,
    };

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
        string? projectName = null;
        if (request.ProjectName is not null && !MissionProjectName.TryNormalize(request.ProjectName, out projectName))
            return Error(400, "invalidRequest", MissionProjectName.InvalidMessage);

        var result = await ConversationApiEndpoints.HandleCreateMissionConversationAsync(memberId, request, grains);
        if (result.Outcome != ConversationCommandOutcome.Accepted)
            return result.Outcome == ConversationCommandOutcome.Invalid
                ? Error(400, "invalidRequest", result.Reason ?? "Invalid Mission Conversation.")
                : Error(409, "commandConflict", result.Reason ?? "Mission Conversation conflicts.");

        var snapshot = await ConversationApiEndpoints.TryGetExistingSnapshotAsync(Grain(memberId, result.Acceptance!.ConversationId))
            ?? throw new InvalidOperationException("An accepted Mission Conversation has no snapshot.");
        var summary = new MissionConversationSummary(snapshot.ConversationId, request.ProjectId, snapshot.PinnedLaunch!, snapshot.Status,
            snapshot.LastSequence, snapshot.UpdatedAtUtc);
        var tenant = ConversationAddress.MemberTenant(memberId);
        await directory.UpsertAsync(tenant, summary, CancellationToken.None);
        if (projectName is not null)
            await directory.SeedProjectNameAsync(tenant, request.ProjectId, projectName, CancellationToken.None);
        return Body(201, new CreateMissionConversationResponse(summary.ConversationId, summary.LastSequence, summary.Launch),
            Json.CreateMissionConversationResponse);
    }

    public async Task<ConversationReply> RenameMissionProjectAsync(Guid memberId, RenameMissionProjectRequest request)
    {
        if (request.ProjectId == Guid.Empty || request.CommandId == Guid.Empty)
            return Error(400, "invalidRequest", "A project rename requires Project id and command id.");
        if (!MissionProjectName.TryNormalize(request.Name, out var name))
            return Error(400, "invalidRequest", MissionProjectName.InvalidMessage);

        var result = await directory.RenameProjectAsync(ConversationAddress.MemberTenant(memberId), request with { Name = name }, CancellationToken.None);
        return result.Outcome switch
        {
            MissionProjectRenameOutcome.Renamed => Body(200, new MissionProjectSummary(request.ProjectId, result.Name), Json.MissionProjectSummary),
            MissionProjectRenameOutcome.NotFound => Error(404, "notFound", "Project not found."),
            MissionProjectRenameOutcome.Conflict => Error(409, "commandConflict", "This rename command id already recorded a different name."),
            _ => throw new InvalidOperationException("Unknown project rename outcome."),
        };
    }

    public async Task<ConversationReply> SubmitMissionTurnAsync(Guid memberId, SubmitMissionTurnIngress request)
    {
        if (request.ConversationId == Guid.Empty)
            return Error(400, "invalidRequest", "A conversation id is required.");
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;

        var result = await Grain(memberId, request.ConversationId).AcceptMissionConversationTurnAsync(TurnInput(request));
        return result.Outcome switch
        {
            ConversationCommandOutcome.Accepted => TurnAccepted(request.ConversationId, result.Acceptance!),
            ConversationCommandOutcome.RunAlreadyActive => Error(409, "runAlreadyActive", result.Reason ?? "A turn is active."),
            ConversationCommandOutcome.NotFound => Error(404, "notFound", result.Reason ?? "Conversation not found."),
            ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", result.Reason ?? "Invalid named inputs."),
            ConversationCommandOutcome.BodyIncomplete => Error(400, "bodyIncomplete", result.Reason ?? "A body is incomplete."),
            _ => Error(409, "commandConflict", result.Reason ?? "Turn conflicts."),
        };
    }

    public async Task<ConversationReply> StartLocalMissionTurnAsync(Guid memberId, SubmitMissionTurnIngress request)
    {
        if (request.ConversationId == Guid.Empty || request.CommandId == Guid.Empty)
            return Error(400, "invalidRequest", "A conversation and command id are required.");
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;
        var result = await Grain(memberId, request.ConversationId).StartLocalMissionTurnAsync(TurnInput(request));
        if (result.Acceptance is not { } receipt)
            return LocalCommandError(result.Outcome, result.Reason);
        return Body(202, new StartLocalMissionTurnResponse(receipt.ConversationId, receipt.TurnId!.Value,
            receipt.RunId!.Value, receipt.AcceptedSequence, receipt.Status, receipt.ExpiresAtUtc!.Value), Json.StartLocalMissionTurnResponse);
    }

    public async Task<ConversationReply> RenewLocalRunAsync(Guid memberId, RenewLocalRunRequest request)
    {
        if (request.ConversationId == Guid.Empty)
            return Error(400, "invalidRequest", "A conversation id is required.");
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;
        var result = await Grain(memberId, request.ConversationId).RenewLocalRunAsync(new(request.RunId, request.RenewalNumber));
        return result.ExpiresAtUtc is { } expiry
            ? Body(200, new LocalRunLease(request.RunId, request.RenewalNumber, expiry), Json.LocalRunLease)
            : LocalCommandError(result.Outcome, result.Reason);
    }

    public async Task<ConversationReply> AppendLocalRunFactAsync(Guid memberId, AppendLocalRunFactIngress request)
    {
        if (request.ConversationId == Guid.Empty)
            return Error(400, "invalidRequest", "A conversation id is required.");
        if (await NotOwnedAsync(memberId, request.ConversationId) is { } notFound)
            return notFound;
        var result = await Grain(memberId, request.ConversationId).AppendLocalRunFactAsync(
            JsonSerializer.Serialize(request, StrictLocal.AppendLocalRunFactIngress));
        return LocalFactReply(result);
    }

    public async Task<ConversationReply> StageLocalRunFactChunkAsync(Guid memberId, StageLocalRunFactChunk chunk)
    {
        if (chunk.ConversationId == Guid.Empty)
            return Error(400, "invalidRequest", "A conversation id is required.");
        if (await NotOwnedAsync(memberId, chunk.ConversationId) is { } notFound)
            return notFound;
        var ingress = new AppendLocalRunFactIngress(chunk.ConversationId, chunk.RunId, chunk.Ordinal, chunk.FactHeader);
        var result = await Grain(memberId, chunk.ConversationId).StageLocalRunFactChunkAsync(new(
            JsonSerializer.Serialize(ingress, StrictLocal.AppendLocalRunFactIngress), chunk.Index, chunk.Count, chunk.Bytes.ToArray()));
        return LocalFactReply(result);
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

    // ═══════════════════════════════════════ Mission hands ═══════════════════════════════════════

    public Task<ConversationReply> AttachMissionHandsAsync(Guid memberId, AttachMissionHandsRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleAttachMissionHandsAsync(memberId, request, grains));

    public Task<ConversationReply> DetachMissionHandsAsync(Guid memberId, DetachMissionHandsRequest request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleDetachMissionHandsAsync(memberId, request, grains));

    public Task<ConversationReply> SubmitMissionHandsResultAsync(Guid memberId, SubmitMissionToolResultIngress request) =>
        HandsAsync(memberId, request.ConversationId, () => ConversationApiEndpoints.HandleSubmitMissionHandsResultAsync(memberId, request, grains),
            [new(request.Content, request.CommandId, ConversationBodyFields.Content, Required: false),
             new(request.Reason, request.CommandId, ConversationBodyFields.Reason, Required: false)]);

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

    private static ConversationReply LocalCommandError(ConversationCommandOutcome outcome, string? reason) => outcome switch
    {
        ConversationCommandOutcome.NotFound => Error(404, "notFound", reason ?? "Conversation not found."),
        ConversationCommandOutcome.Invalid => Error(400, "invalidRequest", reason ?? "The local run request is invalid."),
        ConversationCommandOutcome.BodyIncomplete => Error(400, "bodyIncomplete", reason ?? "A body is incomplete."),
        _ => Error(409, "commandConflict", reason ?? "The local run request conflicts."),
    };

    private static ConversationReply LocalFactReply(LocalRunFactWriteResult result) => result.Outcome switch
    {
        LocalRunFactWriteOutcome.Accepted => new(result.ReceiptJson is null ? 202 : 200, result.ReceiptJson, null),
        LocalRunFactWriteOutcome.Invalid => Error(400, "invalidRequest", result.Reason!),
        LocalRunFactWriteOutcome.Conflict => Error(409, "commandConflict", result.Reason!),
        LocalRunFactWriteOutcome.NotFound => Error(404, "notFound", result.Reason!),
        LocalRunFactWriteOutcome.TooLarge => Error(413, "contentTooLarge", result.Reason!),
        _ => throw new InvalidOperationException($"Unexpected local run fact outcome: {result.Outcome}."),
    };

    private static MissionConversationTurnInput TurnInput(SubmitMissionTurnIngress request) =>
        new(request.CommandId, ConversationBodyJson.Serialize(request.Text), ConversationBodyJson.Serialize(request.Inputs),
            ConversationBodyJson.Serialize(request.Workspace));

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

    private static ConversationReply Body<T>(int status, T body, JsonTypeInfo<T> type) =>
        new(status, JsonSerializer.Serialize(body, type), null);

    private static ConversationReply Error(int status, string code, string message) =>
        new(status, null, new ConversationApiError(code, message));

    private static T Read<T>(BinaryData body, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(body.ToMemory().Span, type) ?? throw new JsonException("The message body is null.");
}
