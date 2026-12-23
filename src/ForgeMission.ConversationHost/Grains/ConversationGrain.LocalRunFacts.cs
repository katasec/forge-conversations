using System.Text;
using System.Text.Json;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Grains;

public sealed partial class ConversationGrain
{
    private static readonly LocalRunFactWriteResult ContinueLocalFact = new(LocalRunFactWriteOutcome.Accepted);

    public async Task<LocalRunFactWriteResult> StageLocalRunFactChunkAsync(LocalRunFactChunkInput input)
    {
        var (request, error) = ReadLocalFactRequest(input.IngressJson);
        if (error is not null)
            return error;

        var bound = await CommitTransitionAsync(() => DecideLocalFactChunkAsync(request!, input));
        if (bound.Outcome != LocalRunFactWriteOutcome.Accepted || bound.ReceiptJson is not null)
            return bound;
        if (!IsLocalFactRunActive(request!.RunId))
            return FactConflict("The local run lease is no longer active.");

        var descriptor = request.Header.BodyDescriptor!;
        if (descriptor.Output is { } output)
            return LocalBlobOutcome(await bodies.StageContentAsync(Address, output, input.Index, input.Bytes, CancellationToken.None));
        await bodies.StageAsync(Address, descriptor.Text!.BodyId, input.Index, input.Bytes, CancellationToken.None);
        return ContinueLocalFact;
    }

    public async Task<LocalRunFactWriteResult> AppendLocalRunFactAsync(string ingressJson)
    {
        var (request, error) = ReadLocalFactRequest(ingressJson);
        if (error is not null)
            return error;

        var wasActive = State.ActiveRunId is not null;
        var accepted = await CommitTransitionAsync(() => DecideLocalFactAppendAsync(request!));
        if (wasActive && accepted.Outcome == LocalRunFactWriteOutcome.Accepted && State.LocalRun?.Pending is null)
            await UnregisterInactiveLocalRunReminderAsync();
        return accepted;
    }

    private async Task<Decision<LocalRunFactWriteResult>> DecideLocalFactChunkAsync(LocalFactRequest request, LocalRunFactChunkInput input)
    {
        var (local, result) = await ResolveLocalFactAsync(request);
        if (result is not null)
            return Done(result);
        if (local!.Pending is null)
        {
            var plan = await PlanLocalFactAsync(local, request);
            if (plan.Transition is null)
                return plan;
        }
        if (!MatchesLocalFactChunk(request.Header.BodyDescriptor, input))
            return RejectFact(LocalRunFactWriteOutcome.Invalid, "The local fact chunk does not match its descriptor.");
        if (local.Pending is not null)
            return Done(ContinueLocalFact);
        if (!IsLocalFactRunActive(request.RunId))
            return RejectFact(LocalRunFactWriteOutcome.Conflict, "The local run lease is no longer active.");

        var pending = new PendingLocalRunFact(request.Ordinal, request.HeaderJson);
        var transition = new ConversationTransition([], [new LocalRunFactStaged(pending)], null);
        return CheckLocalTransitionSize(transition) is { } tooLarge ? Done(tooLarge) : new(ContinueLocalFact, transition);
    }

    private async Task<Decision<LocalRunFactWriteResult>> DecideLocalFactAppendAsync(LocalFactRequest request)
    {
        var (local, result) = await ResolveLocalFactAsync(request);
        if (result is not null)
            return Done(result);
        var planned = await PlanLocalFactAsync(local!, request);
        if (planned.Transition is null || request.Header.BodyDescriptor is null)
            return planned;
        if (local!.Pending is null)
            return RejectFact(LocalRunFactWriteOutcome.Invalid, "Stage the local fact body before committing it.");

        var verified = await VerifyLocalFactBodyAsync(request);
        if (verified.Outcome != LocalRunFactWriteOutcome.Accepted)
            return Done(verified);
        return IsLocalFactRunActive(request.RunId) ? planned
            : RejectFact(LocalRunFactWriteOutcome.Conflict, "The local run lease is no longer active.");
    }

    private async Task<(LocalRunCheckpoint? Local, LocalRunFactWriteResult? Result)> ResolveLocalFactAsync(LocalFactRequest request)
    {
        if (!Exists || request.ConversationId != Address.ConversationId)
            return (null, new(LocalRunFactWriteOutcome.NotFound, Reason: "Conversation not found."));
        if (request.RunId == Guid.Empty || request.Ordinal <= 0)
            return (null, InvalidFact("A run ID and positive fact ordinal are required."));
        if (State.LocalRun is not { } local || request.RunId != ConversationDeterministicIds.MissionTurnAttempt(local.StartCommandId))
            return (null, FactConflict("The fact does not match the accepted local run."));

        var prior = await eventStore.FindByEventIdAsync(Address, request.FactId, CancellationToken.None);
        if (prior is not null)
            return (null, ReplayLocalFact(request, prior));
        if (!IsLocalFactRunActive(request.RunId))
            return (null, FactConflict("The local run lease is no longer active."));
        if (request.Ordinal - 1 != local.LastOrdinal)
            return (null, FactConflict("The local fact ordinal is out of order."));
        if (local.Pending is { } pending && (pending.Ordinal != request.Ordinal || pending.HeaderJson != request.HeaderJson))
            return (null, FactConflict("A different fact is already pending at this ordinal."));
        return (local, null);
    }

    private static LocalRunFactWriteResult ReplayLocalFact(LocalFactRequest request, StoredConversationEvent prior) =>
        MatchingLocalFactReceipt(prior, request.RunId, request.Fingerprint) is { } receiptJson
            ? new(LocalRunFactWriteOutcome.Accepted, receiptJson)
            : FactConflict("The local fact ordinal was already accepted with different content.");

    private static string? MatchingLocalFactReceipt(StoredConversationEvent? prior, Guid runId, string fingerprint)
    {
        if (prior is not { LocalRunFactReceiptJson: { } json } || prior.Event.RunId != runId)
            return null;
        var saved = JsonSerializer.Deserialize(json, ConversationStateJsonContext.Default.StoredLocalRunFactReceipt);
        return saved?.Fingerprint == fingerprint && !string.IsNullOrEmpty(saved.ReceiptJson) ? saved.ReceiptJson : null;
    }

    private async Task<LocalRunFactWriteResult> VerifyLocalFactBodyAsync(LocalFactRequest request)
    {
        var header = request.Header;
        if (header.BodyDescriptor!.Output is { } output)
        {
            var slot = MissionProducedFiles.OutputPathSlot(header.RelativePath)!;
            return LocalBlobOutcome(await bodies.CommitContentAsync(Address, request.RunId, slot,
                output, CancellationToken.None));
        }

        var committed = await bodies.CommitAsync(Address, header.BodyDescriptor.Text!, CancellationToken.None);
        if (committed.Outcome == BodyCommitOutcome.Committed && header.Kind == LocalRunFactKind.ModelRequested &&
            !ValidLocalModelMessages(committed.Text!))
            return InvalidFact("The model request body must contain ordered model messages.");
        if (committed.Outcome == BodyCommitOutcome.Committed && header.Kind == LocalRunFactKind.RunSucceeded &&
            string.IsNullOrWhiteSpace(committed.Text))
            return InvalidFact("A successful run without an answer uses a bodyless fact.");
        return LocalBlobOutcome(committed.Outcome);
    }

    private static bool ValidLocalModelMessages(string text)
    {
        try
        {
            var messages = JsonSerializer.Deserialize(text, ConversationContractsJsonContext.StrictLocalRun.LocalRunModelMessageArray);
            return messages is not null && messages.All(message => message is not null);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task FinishInactiveLocalRunAsync()
    {
        if (State is { ActiveRunId: null, LocalRun.Pending: not null })
            await CommitTransitionAsync(DecideLocalFactCleanupAsync);
        await UnregisterInactiveLocalRunReminderAsync();
    }

    private async Task<Decision<bool>> DecideLocalFactCleanupAsync()
    {
        if (State is not { ActiveRunId: null, LocalRun: { Pending: { } pending } local })
            return Done(false);
        var runId = ConversationDeterministicIds.MissionTurnAttempt(local.StartCommandId);
        var factId = ConversationDeterministicIds.LocalRunFact(runId, pending.Ordinal);
        var prior = await eventStore.FindByEventIdAsync(Address, factId, CancellationToken.None);
        var fingerprint = ConversationBodies.Sha256Hex(Encoding.UTF8.GetBytes(pending.HeaderJson));
        if (MatchingLocalFactReceipt(prior, runId, fingerprint) is null)
            await DiscardUnadoptedLocalFactAsync(pending);
        return new(true, new ConversationTransition([], [new LocalRunPendingCleared()], null));
    }

    private async Task DiscardUnadoptedLocalFactAsync(PendingLocalRunFact pending)
    {
        var header = JsonSerializer.Deserialize(pending.HeaderJson, ConversationContractsJsonContext.StrictLocalRun.LocalRunFactHeader)
            ?? throw new InvalidOperationException("The persisted local fact header is missing.");
        if (header.BodyDescriptor?.Text is { } text)
            await bodies.DiscardLocalBodyAsync(Address, text.BodyId, CancellationToken.None);
        else if (header.BodyDescriptor?.Output is { } output && !await IsAdoptedContentAsync(output.ContentId))
            await bodies.DiscardLocalOutputAsync(Address, output, CancellationToken.None);
    }

    private async Task<bool> IsAdoptedContentAsync(Guid contentId)
    {
        await foreach (var row in eventStore.ReadAfterAsync(Address, 0, CancellationToken.None))
        {
            if (row.Event.Kind == ConversationEventKind.Artifact && row.Event.Artifact?.Content?.ContentId == contentId)
                return true;
            if (row.Event.Kind != ConversationEventKind.UserMessage) continue;
            var stored = await eventStore.FindByEventIdAsync(Address, row.Event.EventId, CancellationToken.None);
            var command = Deserialize(stored?.AcceptedCommandJson, ConversationContractsJsonContext.Default.ConversationCommand);
            if (command?.NamedInputs is not { } named) continue;
            var inputs = await ReadNamedInputsAsync(named, CancellationToken.None)
                ?? throw new ConversationBodyUnavailableException("Canonical named inputs could not be read.");
            if (inputs.Artifacts.Values.Any(item => item.ContentId == contentId))
                return true;
        }
        return false;
    }

    private bool IsLocalFactRunActive(Guid runId) =>
        State.ActiveRunId == runId && State.LocalRun is { } local && timeProvider.GetUtcNow() < local.ExpiresAtUtc;

    private LocalRunFactWriteResult? CheckLocalTransitionSize(ConversationTransition transition)
    {
        if (transition.Events.Any(item => Encoding.UTF8.GetByteCount(item.EventJson) > ConversationJsonLimits.MaxInlineEventJsonBytes ||
            Encoding.UTF8.GetByteCount(item.LocalRunFactReceiptJson ?? "") > ConversationJsonLimits.MaxStartCommandJsonBytes))
            return new(LocalRunFactWriteOutcome.TooLarge, Reason: "The local fact event or receipt exceeds its size limit.");
        return ConversationStateCodec.Serialize(ConversationStateCodec.NextState(State, [transition])).Length >
            ConversationJsonLimits.MaxStateJsonBytes
            ? new(LocalRunFactWriteOutcome.TooLarge, Reason: "The local run checkpoint exceeds its size limit.") : null;
    }

    private static bool MatchesLocalFactChunk(LocalRunFactBodyDescriptor? descriptor, LocalRunFactChunkInput input)
    {
        var length = descriptor?.Text?.Utf8Bytes ?? (int?)descriptor?.Output?.ByteLength;
        return length is { } size && input.Index >= 0 && input.Index < input.Count &&
            input.Count == ConversationBodyLimits.ChunkCount(size) &&
            input.Bytes?.Length == ConversationBodyLimits.ChunkLength(size, input.Index);
    }

    private static (LocalFactRequest? Request, LocalRunFactWriteResult? Error) ReadLocalFactRequest(string json)
    {
        if (json is null)
            return (null, InvalidFact("The local fact ingress is required."));
        if (Encoding.UTF8.GetByteCount(json) > ConversationJsonLimits.MaxStartCommandJsonBytes)
            return (null, new(LocalRunFactWriteOutcome.TooLarge, Reason: "Local fact ingress exceeds its size limit."));
        var metadata = ConversationContractsJsonContext.StrictLocalRun;
        try
        {
            var ingress = JsonSerializer.Deserialize(json, metadata.AppendLocalRunFactIngress);
            if (ingress?.FactHeader is not { } header)
                return (null, InvalidFact("The local fact header is required."));
            var canonical = JsonSerializer.SerializeToUtf8Bytes(header, metadata.LocalRunFactHeader);
            return (new(ingress.ConversationId, ingress.RunId, ingress.Ordinal, header, Encoding.UTF8.GetString(canonical),
                ConversationBodies.Sha256Hex(canonical)), null);
        }
        catch (JsonException)
        {
            return (null, InvalidFact("The local fact ingress is invalid."));
        }
    }

    private static LocalRunFactWriteResult LocalBlobOutcome(BodyCommitOutcome result) => result switch
    {
        BodyCommitOutcome.Committed => ContinueLocalFact,
        BodyCommitOutcome.Conflict => FactConflict("The staged body conflicts with this fact."),
        _ => InvalidFact("The staged body is incomplete or does not match the descriptor."),
    };

    private static LocalRunFactWriteResult InvalidFact(string reason) => new(LocalRunFactWriteOutcome.Invalid, Reason: reason);

    private static LocalRunFactWriteResult FactConflict(string reason) => new(LocalRunFactWriteOutcome.Conflict, Reason: reason);

    private static Decision<LocalRunFactWriteResult> RejectFact(LocalRunFactWriteOutcome outcome, string reason) =>
        Done(new LocalRunFactWriteResult(outcome, Reason: reason));

    private sealed record LocalFactRequest(Guid ConversationId, Guid RunId, int Ordinal, LocalRunFactHeader Header,
        string HeaderJson, string Fingerprint)
    {
        public Guid FactId { get; } = ConversationDeterministicIds.LocalRunFact(RunId, Ordinal);
    }
}
