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
/// and start receipts before verifying inputs. Intake maps invalid references to 400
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
        ConversationMessageNames.StartLocalMissionTurn => StartLocalMissionTurnAsync(memberId, Read(body, StrictLocal.SubmitMissionTurnIngress)),
        ConversationMessageNames.AppendLocalRunFact => AppendLocalRunFactAsync(memberId, Read(body, StrictLocal.AppendLocalRunFactIngress)),
        ConversationMessageNames.RenewLocalRun => RenewLocalRunAsync(memberId, Read(body, StrictLocal.RenewLocalRunRequest)),
        ConversationMessageNames.CancelMissionTurn => CancelMissionTurnAsync(memberId, Read(body, Json.CancelMissionTurnRequest)),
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

    private static ConversationReply Body<T>(int status, T body, JsonTypeInfo<T> type) =>
        new(status, JsonSerializer.Serialize(body, type), null);

    private static ConversationReply Error(int status, string code, string message) =>
        new(status, null, new ConversationApiError(code, message));

    private static T Read<T>(BinaryData body, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(body.ToMemory().Span, type) ?? throw new JsonException("The message body is null.");
}
