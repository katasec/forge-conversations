using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;

namespace ForgeMission.ConversationHost.Messaging;

/// <summary>What happened to a progress message: durably applied to its conversation, rejected by
/// the addressable grain (e.g. an unknown/already-completed tool request), or discarded as
/// unaddressable poison input before any grain call was ever made. Never conflated — a discard and
/// a grain-level rejection are logged distinctly (Phase 43.16 Task 8c).</summary>
public enum ConversationProgressHandlingOutcome
{
    Applied,
    Rejected,
    Discarded,
}

/// <summary><paramref name="Reason"/> is the grain's rejection reason when <see cref="Outcome"/> is
/// <see cref="ConversationProgressHandlingOutcome.Rejected"/>, or the fixed
/// <see cref="ConversationProgressUnaddressableCategory"/> name when <see cref="Outcome"/> is
/// <see cref="ConversationProgressHandlingOutcome.Discarded"/>; null when Applied.</summary>
public sealed record ConversationProgressHandlingResult(ConversationProgressHandlingOutcome Outcome, string? Reason);

/// <summary>
/// The typed adapter between the Service Bus SDK and <see cref="IConversationGrain.RecordProgressAsync"/>.
/// Classifies every message first (<see cref="ConversationProgressMessageClassifier"/>): unaddressable
/// poison input (invalid JSON, missing tenant, envelope mismatch) is discarded with no grain call at
/// all — never a throw, never a retry. Only an addressable message reaches the grain, preserving
/// today's Applied/Rejected outcomes unchanged. A genuine failure *after* classification succeeds
/// (e.g. a transient Orleans/Table error) is not caught here — it still propagates to the caller for
/// the broker's own unsettled-retry-then-dead-letter path (Phase 43.16 Task 8c).
///
/// Bodies (Phase 54 Task 8): a chunk is staged in Blob and completed. A fact's bodies are committed
/// and verified before its grain call. A body that is incomplete or invalid can never arrive, so the
/// run is failed (Error + Failed) and the fact rejected; a different body under a reused event id is
/// rejected like any other content mismatch. A Blob outage throws for broker redelivery.
/// </summary>
public sealed class ConversationProgressHandler(IGrainFactory grainFactory, IConversationBodyStore bodies)
{
    public async Task<ConversationProgressHandlingResult> HandleAsync(ServiceBusReceivedMessage message, CancellationToken ct)
    {
        var classification = ConversationProgressMessageClassifier.Classify(message);
        switch (classification)
        {
            case UnaddressableProgress unaddressable:
                return new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Discarded, unaddressable.Category.ToString());
            case AddressableChunk chunk:
                await bodies.StageAsync(new ConversationAddress(chunk.TenantId, chunk.ConversationId),
                    chunk.Chunk.BodyId, chunk.Chunk.Index, chunk.Chunk.Bytes, ct);
                return new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Applied, null);
        }

        var addressable = (AddressableProgress)classification;
        var address = new ConversationAddress(addressable.TenantId, addressable.Progress.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.ToString());
        var progressJson = JsonSerializer.Serialize(addressable.Progress, ConversationContractsJsonContext.Default.ConversationProgress);
        if (addressable.Progress.Kind == ConversationEventKind.ParticipantDelta)
            return await PublishDeltaAsync(grain, progressJson, ct);

        if (await CommitBodiesAsync(grain, address, addressable.Progress, ct) is { } rejected)
            return rejected;

        var acceptance = await grain.RecordProgressAsync(new ConversationProgressInput(progressJson));

        return acceptance.Outcome switch
        {
            ConversationProgressOutcome.Appended or ConversationProgressOutcome.AlreadyRecorded
                => new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Applied, null),
            ConversationProgressOutcome.Rejected
                => new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Rejected, acceptance.RejectionReason),
            _ => throw new InvalidOperationException($"Unhandled {nameof(ConversationProgressOutcome)} '{acceptance.Outcome}'."),
        };
    }

    /// <summary>Commits the fact's bodies before its grain call; null when every body is stored.</summary>
    private async Task<ConversationProgressHandlingResult?> CommitBodiesAsync(
        IConversationGrain grain, ConversationAddress address, ConversationProgress progress, CancellationToken ct)
    {
        var intake = progress.DeltaText is not null
            ? new BodyIntakeResult(BodyIntakeOutcome.Invalid, "Only a live delta carries inline text.", new Dictionary<Guid, string>())
            : await new ConversationBodyIntake(bodies).CommitAsync(address, ExpectedBodies(progress), ct);
        switch (intake.Outcome)
        {
            case BodyIntakeOutcome.Accepted:
                return null;
            case BodyIntakeOutcome.Conflict:
                return new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Rejected, "Event ID already recorded with different content.");
            default:
                await ConversationRunFailureRecorder.RecordAsync(grain, progress, "progress-body", $"A progress fact could not be recorded: {intake.Reason}");
                return new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Rejected, intake.Reason);
        }
    }

    /// <summary>Every body field a progress fact may carry, each owned by its event id.</summary>
    private static ExpectedBody[] ExpectedBodies(ConversationProgress progress) =>
    [
        new(progress.Text, progress.EventId, ConversationBodyFields.Text, Required: false),
        new(progress.Reason, progress.EventId, ConversationBodyFields.Reason, Required: false),
        new(progress.ToolRequest?.Arguments, progress.EventId, ConversationBodyFields.Arguments, Required: progress.ToolRequest is not null, IsJson: true),
        new(progress.ToolResult?.Content, progress.EventId, ConversationBodyFields.Content, Required: false),
        new(progress.MissionHandsRequest?.Arguments, progress.EventId, ConversationBodyFields.Arguments,
            Required: progress.MissionHandsRequest is not null, IsJson: true),
        new(progress.OpaqueContinuation, progress.EventId, ConversationBodyFields.Continuation, Required: false),
    ];

    /// <summary>A live-only delta (Phase 53.8): never stored, and never thrown — a failed publish is
    /// a Rejected outcome, so the consumer completes the message and the broker never redelivers or
    /// dead-letters a stale piece of text. The step's final message is the durable record.</summary>
    private static async Task<ConversationProgressHandlingResult> PublishDeltaAsync(IConversationGrain grain, string progressJson, CancellationToken ct)
    {
        try
        {
            var acceptance = await grain.PublishDeltaAsync(new ConversationProgressInput(progressJson));
            return acceptance.Outcome == ConversationProgressOutcome.Published
                ? new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Applied, null)
                : new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Rejected, acceptance.RejectionReason);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            return new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Rejected,
                $"Delta publish failed: {exception.GetType().Name}.");
        }
    }
}
