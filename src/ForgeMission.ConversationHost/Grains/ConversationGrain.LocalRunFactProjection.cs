using System.Text;
using System.Text.Json;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Experts;
using ForgeMission.Core.Runtime;
using ForgeMission.Parser;

namespace ForgeMission.ConversationHost.Grains;

public sealed partial class ConversationGrain
{
    private async Task<Decision<LocalRunFactWriteResult>> PlanLocalFactAsync(LocalRunCheckpoint run, LocalFactRequest request)
    {
        var header = request.Header;
        if (CheckLocalFactShape(request) is { } invalid)
            return Done(invalid);
        var (step, problem) = ResolveLocalFactStep(run, request);
        if (problem is not null)
            return Done(problem);
        if (header.BodyDescriptor?.Output is { } output)
        {
            var (published, exceedsLimit) = await ReadOutputUsageAsync(request.RunId, output);
            if (published)
                return RejectFact(LocalRunFactWriteOutcome.Conflict, "This run already published the output path.");
            if (exceedsLimit)
                return RejectFact(LocalRunFactWriteOutcome.TooLarge, ProducedOutputLimitReason);
        }

        var status = header.Kind switch
        {
            LocalRunFactKind.RunSucceeded => ConversationRunStatus.Completed,
            LocalRunFactKind.RunFailed => ConversationRunStatus.Failed,
            _ => ConversationRunStatus.Running,
        };
        var transition = ProjectLocalFact(request, step, status);
        var receipt = new LocalRunFactReceipt(request.RunId, request.Ordinal, State.LastSequence + transition.Events.Length, status);
        var json = JsonSerializer.Serialize(receipt, ConversationContractsJsonContext.Default.LocalRunFactReceipt);
        var saved = new StoredLocalRunFactReceipt(request.Fingerprint, json);
        transition.Events[0] = transition.Events[0] with
        {
            LocalRunFactReceiptJson = JsonSerializer.Serialize(saved, ConversationStateJsonContext.Default.StoredLocalRunFactReceipt),
        };
        return CheckLocalTransitionSize(transition) is { } tooLarge
            ? Done(tooLarge)
            : new(new LocalRunFactWriteResult(LocalRunFactWriteOutcome.Accepted, json), transition);
    }

    private static LocalRunFactWriteResult? CheckLocalFactShape(LocalFactRequest request)
    {
        var header = request.Header;
        if (header.Kind == LocalRunFactKind.StepStarted)
            return header is { StepOrdinal: null, StepLocation: not null, Attempt: > 0, RelativePath: null, BodyDescriptor: null }
                ? null : InvalidFact("A step start requires a location and a positive attempt.");

        if (header.StepLocation is not null || header.Attempt is not null ||
            (IsTerminalFact(header.Kind) ? header.StepOrdinal is not null : header.StepOrdinal is not > 0))
            return InvalidFact("The local fact has an invalid step reference.");

        if (header.Kind == LocalRunFactKind.Output)
            return CheckLocalOutputShape(header);
        if (header is { Kind: LocalRunFactKind.RunSucceeded, RelativePath: null, BodyDescriptor: null })
            return null;

        if (header is not { RelativePath: null, BodyDescriptor: { Text: { } text, Output: null } })
            return InvalidFact("The local fact requires one text body.");
        if (header.Kind == LocalRunFactKind.RunSucceeded && text.Utf8Bytes == 0)
            return InvalidFact("A successful run without an answer uses a bodyless fact.");
        if (text.Utf8Bytes > ConversationBodyLimits.MaxBodyBytes)
            return new(LocalRunFactWriteOutcome.TooLarge, Reason: "The local fact text exceeds 4 MiB.");
        if (!ConversationBodies.IsValid(text) ||
            text.BodyId != ConversationDeterministicIds.Body(request.FactId, LocalTextField(header.Kind)))
            return InvalidFact("The text body descriptor does not belong to the local fact.");
        return null;
    }

    private static LocalRunFactWriteResult? CheckLocalOutputShape(LocalRunFactHeader header)
    {
        if (header is not { RelativePath: not null, BodyDescriptor: { Text: null, Output: { } output } })
            return InvalidFact("An output fact requires a relative path and one output descriptor.");
        if (output.ByteLength > MissionContentLimits.MaxContentBytes ||
            Encoding.UTF8.GetByteCount(header.RelativePath) > MissionProducedFiles.MaxPathBytes ||
            JsonSerializer.SerializeToUtf8Bytes(output, ConversationContractsJsonContext.Default.MissionContentReference).Length >
                MissionContentLimits.MaxDescriptorBytes)
            return new(LocalRunFactWriteOutcome.TooLarge, Reason: "The output path, descriptor or content exceeds its size limit.");
        return null;
    }

    private (LocalRunStep? Step, LocalRunFactWriteResult? Problem) ResolveLocalFactStep(
        LocalRunCheckpoint run, LocalFactRequest request)
    {
        var header = request.Header;
        if (header.Kind == LocalRunFactKind.StepStarted)
        {
            var step = ResolveLocalStepStart(header.StepLocation!, header.Attempt!.Value);
            return step is not null ? (step, null) : (null, InvalidFact("The step does not match the pinned launch."));
        }
        if (IsTerminalFact(header.Kind))
            return header.Kind == LocalRunFactKind.RunSucceeded && run.OpenSteps.Count != 0
                ? (null, FactConflict("The run has open steps.")) : (null, null);

        if (!run.OpenSteps.TryGetValue(header.StepOrdinal!.Value, out var current))
            return (null, FactConflict("The fact does not match an open step."));
        if (header.Kind == LocalRunFactKind.Output)
            return ValidLocalOutput(request, current) ? (current, null)
                : (null, InvalidFact("The output does not match its exec step and path."));
        return ValidLocalModelAndStep(header.Kind, current) ? (current, null)
            : (null, FactConflict("The local step or model observation is out of order."));
    }

    private LocalRunStep? ResolveLocalStepStart(StepLocation location, int attempt)
    {
        if (location.MissionPath is not { Length: > 0 } path || string.IsNullOrWhiteSpace(location.ExpertName) ||
            string.IsNullOrWhiteSpace(location.StepKey))
            return null;
        var launch = DeserializeMissionHands(State.MissionConversationLaunchJson, ConversationContractsJsonContext.Default.DurableMissionLaunch);
        if (!DurableMissionPackageAdmission.TryValidate(launch, out var package, out _) ||
            path[0] != package!.Input.RootMissionName || !package.Experts.TryGetValue(location.ExpertName, out var expert))
            return null;

        for (var i = 0; i < path.Length; i++)
        {
            var name = i + 1 == path.Length ? location.ExpertName : path[i + 1];
            if (package.Ast.FindMission(path[i]) is not { } mission || !mission.Pipeline.Steps().Any(step => step.ExpertName == name))
                return null;
        }
        return new(location.ExpertName, location.StepKey, attempt, expert.Kind);
    }

    private static bool ValidLocalModelAndStep(LocalRunFactKind kind, LocalRunStep step) => kind switch
    {
        LocalRunFactKind.ModelRequested => step.ExpertKind == ExpertKinds.Llm && step.ModelProgress == LocalRunModelProgress.None,
        LocalRunFactKind.ModelSucceeded or LocalRunFactKind.ModelFailed => step.ModelProgress == LocalRunModelProgress.Requested,
        LocalRunFactKind.StepSucceeded => step.ExpertKind != ExpertKinds.Llm || step.ModelProgress == LocalRunModelProgress.Succeeded,
        LocalRunFactKind.StepFailed => step.ModelProgress != LocalRunModelProgress.Requested,
        _ => false,
    };

    private static bool ValidLocalOutput(LocalFactRequest request, LocalRunStep step) =>
        step.ExpertKind == ExpertKinds.Exec && MissionProducedFiles.ValidEntry(request.RunId,
            new(request.Header.RelativePath!, request.Header.BodyDescriptor!.Output!, step.StepKey, step.Attempt));

    private ConversationTransition ProjectLocalFact(LocalFactRequest request, LocalRunStep? step, ConversationRunStatus status)
    {
        var now = timeProvider.GetUtcNow();
        var primary = ProjectLocalEvent(request, step, now);
        ConversationTransitionEvent[] events = ConversationState.IsTerminal(status)
            ? ProjectLocalTerminalEvents(request, primary, status, now)
            : [ToTransitionEvent(primary, LocalFactBodies(request.Header))];
        return new(events, [LocalFactStateChange(request, step)], now);
    }

    private ConversationEvent ProjectLocalEvent(LocalFactRequest request, LocalRunStep? step, DateTimeOffset now)
    {
        var header = request.Header;
        var kind = header.Kind switch
        {
            LocalRunFactKind.StepStarted => ConversationEventKind.ParticipantStarted,
            LocalRunFactKind.ModelRequested => ConversationEventKind.ModelRequested,
            LocalRunFactKind.ModelSucceeded or LocalRunFactKind.ModelFailed => ConversationEventKind.ModelResult,
            LocalRunFactKind.StepFailed or LocalRunFactKind.RunFailed => ConversationEventKind.Error,
            LocalRunFactKind.Output => ConversationEventKind.Artifact,
            _ => ConversationEventKind.ParticipantMessage,
        };
        var label = header.StepLocation is { } location ? $"{location.MissionPath[^1]}:{location.ExpertName}" : null;
        var output = header.BodyDescriptor?.Output;
        var artifact = output is null ? null : new ConversationArtifactReference(output.ContentId.ToString("N"),
            output.ContentType, Path.GetFileName(header.RelativePath), output, header.RelativePath);
        return new(request.FactId, 1, Address.ConversationId, request.RunId, State.LastSequence + 1,
            kind, ConversationParticipant.Forge, step?.Attempt, label, null, artifact, null, now,
            StepOrdinal: header.Kind == LocalRunFactKind.StepStarted ? request.Ordinal : header.StepOrdinal, StepLocation: header.StepLocation);
    }

    private static ConversationTransitionEvent[] ProjectLocalTerminalEvents(LocalFactRequest request,
        ConversationEvent primary, ConversationRunStatus status, DateTimeOffset now)
    {
        var hasBody = request.Header.BodyDescriptor?.Text is not null;
        var terminal = new ConversationEvent(hasBody ? Guid.NewGuid() : request.FactId, 1, primary.ConversationId,
            request.RunId, primary.Sequence + (hasBody ? 1 : 0), ConversationEventKind.RunStatus,
            ConversationParticipant.Forge, null, null, null, null, status, now);
        return hasBody ? [ToTransitionEvent(primary, LocalFactBodies(request.Header)), ToTransitionEvent(terminal)]
            : [ToTransitionEvent(terminal)];
    }

    private static LocalRunFactAppended LocalFactStateChange(LocalFactRequest request, LocalRunStep? step) =>
        request.Header.Kind switch
        {
            LocalRunFactKind.StepStarted => new(request.Ordinal, request.Ordinal, step),
            LocalRunFactKind.StepSucceeded or LocalRunFactKind.StepFailed => new(request.Ordinal, request.Header.StepOrdinal, null),
            LocalRunFactKind.ModelRequested => new(request.Ordinal, request.Header.StepOrdinal, step! with { ModelProgress = LocalRunModelProgress.Requested }),
            LocalRunFactKind.ModelSucceeded => new(request.Ordinal, request.Header.StepOrdinal, step! with { ModelProgress = LocalRunModelProgress.Succeeded }),
            LocalRunFactKind.ModelFailed => new(request.Ordinal, request.Header.StepOrdinal, step! with { ModelProgress = LocalRunModelProgress.Failed }),
            _ => new(request.Ordinal, null, null),
        };

    private static ConversationEventBodies? LocalFactBodies(LocalRunFactHeader header) =>
        header.BodyDescriptor?.Text is not { } text ? null : LocalTextField(header.Kind) == ConversationBodyFields.Reason
            ? new(Reason: text) : new(Text: text);

    private static string LocalTextField(LocalRunFactKind kind) =>
        kind is LocalRunFactKind.ModelFailed or LocalRunFactKind.StepFailed or LocalRunFactKind.RunFailed
            ? ConversationBodyFields.Reason : ConversationBodyFields.Text;

    private static bool IsTerminalFact(LocalRunFactKind kind) => kind is LocalRunFactKind.RunSucceeded or LocalRunFactKind.RunFailed;
}
