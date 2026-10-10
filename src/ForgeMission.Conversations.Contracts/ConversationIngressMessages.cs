namespace ForgeMission.Conversations.Contracts;

// The body-bearing commands as they travel on conversation-ingress (Phase 54 Task 8, B9). Clients
// keep sending the unchanged request records to the edge; the edge converts each one with
// ConversationIngressBodies, sends every body's chunks (awaiting the Host's reply to each), then
// sends the matching record below with references in place of the inline text. Commands without
// a body travel as their request record, unchanged.

public sealed record StartConversationIngress(
    Guid CommandId, string MissionRef, ConversationBodyReference Goal, ConversationCapabilityDeclaration[] Capabilities);

public sealed record SubmitConversationCommandIngress(Guid ConversationId, Guid CommandId, ConversationBodyReference Text);

public sealed record SubmitToolResultIngress(
    Guid ConversationId, Guid CommandId, Guid ToolRequestId, ConversationBodyReference Content, bool IsError);

public sealed record CreateProjectMissionContainerIngress(Guid ProjectId, Guid CommandId, ConversationBodyReference ProjectGoal);

public sealed record StartProjectMissionRunIngress(
    Guid ContainerId, Guid CommandId, string Mission, ConversationBodyReference Input, DurableMissionLaunch? Launch = null);

public sealed record SubmitMissionTurnIngress(Guid ConversationId, Guid CommandId,
    ConversationBodyReference? Text, ConversationBodyReference? Inputs = null,
    ConversationBodyReference? Workspace = null);

public sealed record StartEvaluationIngress(Guid ProjectId, Guid MissionId, Guid MissionVersionId, Guid EvaluationCaseId,
    Guid EvaluationResultId, int CandidateRevision, string DefinitionHash, DurableMissionLaunch Launch, ConversationBodyReference Input);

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
    public static ConversationIngressExtraction<StartConversationIngress>? StartConversation(StartConversationRequest request)
    {
        if (request.Goal is null)
            return null;
        var goal = ConversationBodies.Create(request.CommandId, ConversationBodyFields.Goal, request.Goal);
        return new(new StartConversationIngress(request.CommandId, request.MissionRef, goal.Reference, request.Capabilities),
            ConversationDeterministicIds.Conversation(request.CommandId), [goal]);
    }

    public static ConversationIngressExtraction<SubmitConversationCommandIngress>? SubmitConversationCommand(SubmitConversationCommandRequest request)
    {
        if (request.Text is null)
            return null;
        var text = ConversationBodies.Create(request.CommandId, ConversationBodyFields.Text, request.Text);
        return new(new SubmitConversationCommandIngress(request.ConversationId, request.CommandId, text.Reference),
            request.ConversationId, [text]);
    }

    public static ConversationIngressExtraction<SubmitToolResultIngress>? SubmitToolResult(SubmitToolResultRequest request)
    {
        if (request.Content is null)
            return null;
        var content = ConversationBodies.Create(request.CommandId, ConversationBodyFields.Content, request.Content);
        return new(new SubmitToolResultIngress(request.ConversationId, request.CommandId, request.ToolRequestId, content.Reference, request.IsError),
            request.ConversationId, [content]);
    }

    public static ConversationIngressExtraction<CreateProjectMissionContainerIngress>? CreateProjectMissionContainer(CreateProjectMissionContainerRequest request)
    {
        if (request.ProjectGoal is null)
            return null;
        var goal = ConversationBodies.Create(request.CommandId, ConversationBodyFields.ProjectGoal, request.ProjectGoal);
        return new(new CreateProjectMissionContainerIngress(request.ProjectId, request.CommandId, goal.Reference),
            ConversationDeterministicIds.Conversation(request.CommandId), [goal]);
    }

    public static ConversationIngressExtraction<StartProjectMissionRunIngress>? StartProjectMissionRun(StartProjectMissionRunRequest request)
    {
        if (request.Input is null)
            return null;
        var input = ConversationBodies.Create(request.CommandId, ConversationBodyFields.Input, request.Input);
        return new(new StartProjectMissionRunIngress(request.ContainerId, request.CommandId, request.Mission, input.Reference, request.Launch),
            request.ContainerId, [input]);
    }

    public static ConversationIngressExtraction<SubmitMissionTurnIngress>? SubmitMissionTurn(SubmitMissionTurnRequest request)
    {
        if ((request.Text is null) == (request.Inputs is null) || request.Workspace is not null)
            return null;
        var body = request.Text is not null
            ? ConversationBodies.Create(request.CommandId, ConversationBodyFields.Text, request.Text)
            : ConversationBodies.Create(request.CommandId, ConversationBodyFields.MissionInputs,
                System.Text.Json.JsonSerializer.Serialize(request.Inputs,
                    ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs));
        return new(new SubmitMissionTurnIngress(request.ConversationId, request.CommandId,
                request.Text is null ? null : body.Reference, request.Inputs is null ? null : body.Reference),
            request.ConversationId, [body]);
    }

    public static ConversationIngressExtraction<StartEvaluationIngress>? StartEvaluation(StartEvaluationRequest request)
    {
        if (request.Input is null)
            return null;
        var input = ConversationBodies.Create(request.EvaluationResultId, ConversationBodyFields.Input, request.Input);
        return new(new StartEvaluationIngress(request.ProjectId, request.MissionId, request.MissionVersionId, request.EvaluationCaseId,
                request.EvaluationResultId, request.CandidateRevision, request.DefinitionHash, request.Launch, input.Reference),
            ConversationDeterministicIds.EvaluationConversation(request.EvaluationResultId), [input]);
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
}
