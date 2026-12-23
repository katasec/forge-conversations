using System.Text.Json;

namespace ForgeMission.Conversations.Contracts;

// The body-bearing commands as they travel on conversation-ingress (Phase 54 Task 8, B9). Clients
// keep sending the unchanged request records to the edge; the edge converts each one with
// ConversationIngressBodies, sends every body's chunks (awaiting the Host's reply to each), then
// sends the matching record below with references in place of the inline text. Commands without
// a body travel as their request record, unchanged.

public sealed record SubmitMissionTurnIngress(Guid ConversationId, Guid CommandId,
    ConversationBodyReference? Text, ConversationBodyReference? Inputs = null,
    ConversationBodyReference? Workspace = null);

public sealed record SubmitMissionToolResultIngress(
    Guid ConversationId, Guid AttachmentId, Guid TurnAttemptId, Guid CommandId, Guid ToolRequestId,
    MissionToolOutcome Outcome, ConversationBodyReference? Content, ConversationBodyReference? Reason);

public sealed record CancelMissionHandsAttemptIngress(
    Guid ConversationId, Guid AttachmentId, Guid TurnAttemptId, Guid ToolRequestId, ConversationBodyReference Reason);

/// <summary>One converted client request: the ingress command to send last, the conversation its
/// bodies belong to (the ingress chunk's <c>conversation_id</c>), and the bodies to chunk first.</summary>
public sealed record ConversationIngressExtraction<T>(T Command, Guid ConversationId, ConversationBody[] Bodies);

/// <summary>
/// The edge's one converter per body-bearing command (B9). Each derives the body ids from the
/// owning command id exactly as the Host checks them, and the conversation id exactly as the Host
/// addresses it, so the edge holds no rule of its own. A converter returns <c>null</c> when a
/// required body field is missing (a null deserialized from the client's JSON): the edge answers
/// 400 <c>invalidRequest</c> and sends nothing. Optional body fields (a hands result's content and
/// reason) never fail, so that converter is not nullable.
/// </summary>
public static class ConversationIngressBodies
{
    public static ConversationIngressExtraction<SubmitMissionTurnIngress>? SubmitMissionTurn(SubmitMissionTurnRequest request)
    {
        if ((request.Text is null) == (request.Inputs is null) || request.Workspace is not null)
            return null;
        var body = request.Text is not null
            ? ConversationBodies.Create(request.CommandId, ConversationBodyFields.Text, request.Text)
            : ConversationBodies.Create(request.CommandId, ConversationBodyFields.MissionInputs,
                JsonSerializer.Serialize(request.Inputs,
                    ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs));
        return new(new SubmitMissionTurnIngress(request.ConversationId, request.CommandId,
                request.Text is null ? null : body.Reference, request.Inputs is null ? null : body.Reference),
            request.ConversationId, [body]);
    }

    public static ConversationIngressExtraction<AppendLocalRunFactIngress>? AppendLocalRunFact(AppendLocalRunFactRequest request)
    {
        if (request.Fact is LocalRunStepStarted step)
        {
            var header = new LocalRunFactHeader(LocalRunFactKind.StepStarted,
                StepLocation: new(step.MissionPath, step.ExpertName, step.StepKey), Attempt: step.Attempt);
            return new(new(request.ConversationId, request.RunId, request.Ordinal, header), request.ConversationId, []);
        }
        if (request.Fact is LocalRunSucceeded run && string.IsNullOrWhiteSpace(run.Text))
            return new(new(request.ConversationId, request.RunId, request.Ordinal, new(LocalRunFactKind.RunSucceeded)),
                request.ConversationId, []);

        var (kind, stepOrdinal, field, text) = DescribeLocalRunBody(request.Fact);
        if (text is null)
            return null;

        var ownerId = ConversationDeterministicIds.LocalRunFact(request.RunId, request.Ordinal);
        var body = ConversationBodies.Create(ownerId, field, text);
        var bodyHeader = new LocalRunFactHeader(kind, stepOrdinal, BodyDescriptor: new(Text: body.Reference));
        return new(new(request.ConversationId, request.RunId, request.Ordinal, bodyHeader), request.ConversationId, [body]);
    }

    public static ConversationIngressExtraction<SubmitMissionToolResultIngress> SubmitMissionHandsResult(SubmitMissionToolResultRequest request)
    {
        var content = request.Content is null ? null : ConversationBodies.Create(request.CommandId, ConversationBodyFields.Content, request.Content);
        var reason = request.Reason is null ? null : ConversationBodies.Create(request.CommandId, ConversationBodyFields.Reason, request.Reason);
        return new(new SubmitMissionToolResultIngress(request.ConversationId, request.AttachmentId, request.TurnAttemptId, request.CommandId,
                request.ToolRequestId, request.Outcome, content?.Reference, reason?.Reference),
            request.ConversationId, [.. new[] { content, reason }.OfType<ConversationBody>()]);
    }

    public static ConversationIngressExtraction<CancelMissionHandsAttemptIngress>? CancelMissionHandsAttempt(CancelMissionHandsAttemptRequest request)
    {
        if (request.Reason is null)
            return null;
        var reason = ConversationBodies.Create(CancelOwner(request.ToolRequestId), ConversationBodyFields.Reason, request.Reason);
        return new(new CancelMissionHandsAttemptIngress(request.ConversationId, request.AttachmentId, request.TurnAttemptId,
                request.ToolRequestId, reason.Reference),
            request.ConversationId, [reason]);
    }

    /// <summary>A cancellation carries no command id: its body is owned by the Host's own
    /// deterministic cancellation command.</summary>
    public static Guid CancelOwner(Guid toolRequestId) => ConversationDeterministicIds.MissionHandsCancellation(toolRequestId);

    private static (LocalRunFactKind Kind, int? StepOrdinal, string Field, string? Text) DescribeLocalRunBody(LocalRunFact fact)
        => fact switch
        {
            LocalRunModelRequested model when model.Messages is not null && model.Messages.All(message => message?.Text is not null) =>
                (LocalRunFactKind.ModelRequested, model.StepOrdinal, ConversationBodyFields.Text,
                JsonSerializer.Serialize(model.Messages, ConversationContractsJsonContext.StrictLocalRun.LocalRunModelMessageArray)),
            LocalRunModelSucceeded result => (LocalRunFactKind.ModelSucceeded, result.StepOrdinal, ConversationBodyFields.Text, result.Text),
            LocalRunModelFailed result => (LocalRunFactKind.ModelFailed, result.StepOrdinal, ConversationBodyFields.Reason, result.Text),
            LocalRunStepSucceeded step => (LocalRunFactKind.StepSucceeded, step.StepOrdinal, ConversationBodyFields.Text, step.Text),
            LocalRunStepFailed step => (LocalRunFactKind.StepFailed, step.StepOrdinal, ConversationBodyFields.Reason, step.Text),
            LocalRunSucceeded run => (LocalRunFactKind.RunSucceeded, null, ConversationBodyFields.Text, run.Text),
            LocalRunFailed run => (LocalRunFactKind.RunFailed, null, ConversationBodyFields.Reason, run.Text),
            _ => default,
        };
}
