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
                return await StageBodyAsync(chunk, ct);
            case AddressableContentChunk content:
                return await StageOutputAsync(content, ct);
        }

        var addressable = (AddressableProgress)classification;
        var address = new ConversationAddress(addressable.TenantId, addressable.Progress.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.ToString());
        var progressJson = JsonSerializer.Serialize(addressable.Progress, ConversationContractsJsonContext.Default.ConversationProgress);
        if (addressable.Progress.Kind == ConversationEventKind.ParticipantDelta)
            return await PublishDeltaAsync(grain, progressJson, ct);
        if (!await grain.IsHostedRunEligibleAsync())
            return HostedRunRequired();

        var intake = await CommitBodiesAsync(address, addressable.Progress, ct);
        if (intake.Outcome == BodyIntakeOutcome.Conflict)
            return new(ConversationProgressHandlingOutcome.Rejected, "Event ID already recorded with different content.");
        if (intake.Outcome != BodyIntakeOutcome.Accepted)
        {
            if (addressable.Progress.Kind == ConversationEventKind.MissionHandsRequested)
                return await RecordFactAsync(grain, addressable.Progress, progressJson, intake.Reason);
            await ConversationRunFailureRecorder.RecordAsync(grain, addressable.Progress, "progress-body",
                $"A progress fact could not be recorded: {intake.Reason}");
            return new(ConversationProgressHandlingOutcome.Rejected, intake.Reason);
        }
        if (await CommitOutputAsync(grain, address, addressable.Progress, ct) is { } invalidOutput)
            return invalidOutput;

        return await RecordFactAsync(grain, addressable.Progress, progressJson, null);
    }

    private async Task<ConversationProgressHandlingResult> StageBodyAsync(AddressableChunk message, CancellationToken ct)
    {
        var address = new ConversationAddress(message.TenantId, message.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.ToString());
        if (!await grain.IsHostedRunEligibleAsync())
            return HostedRunRequired();
        await bodies.StageAsync(address, message.Chunk.BodyId, message.Chunk.Index, message.Chunk.Bytes, ct);
        return new(ConversationProgressHandlingOutcome.Applied, null);
    }

    private static ConversationProgressHandlingResult HostedRunRequired() =>
        new(ConversationProgressHandlingOutcome.Rejected, "Runner progress requires an admitted hosted run.");

    private static async Task<ConversationProgressHandlingResult> RecordFactAsync(IConversationGrain grain,
        ConversationProgress progress, string progressJson, string? intakeFailureReason)
    {
        var acceptance = await grain.RecordProgressAsync(new ConversationProgressInput(progressJson, IntakeFailureReason: intakeFailureReason));
        if (acceptance.Outcome == ConversationProgressOutcome.Rejected && progress.Artifact?.Content is not null)
            await ConversationRunFailureRecorder.RecordAsync(grain, progress, "progress-content-limit",
                acceptance.RejectionReason ?? "Output content was rejected.");

        if (acceptance.Outcome == ConversationProgressOutcome.InvalidMissionPause)
            await ConversationRunFailureRecorder.RecordAsync(grain, progress, "progress-pause",
                acceptance.RejectionReason ?? "Mission pause was invalid.");
        return acceptance.Outcome switch
        {
            ConversationProgressOutcome.Appended or ConversationProgressOutcome.AlreadyRecorded
                => new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Applied, null),
            ConversationProgressOutcome.Rejected or ConversationProgressOutcome.InvalidMissionPause
                => new ConversationProgressHandlingResult(ConversationProgressHandlingOutcome.Rejected, acceptance.RejectionReason),
            _ => throw new InvalidOperationException($"Unhandled {nameof(ConversationProgressOutcome)} '{acceptance.Outcome}'."),
        };
    }

    private async Task<ConversationProgressHandlingResult> StageOutputAsync(AddressableContentChunk message, CancellationToken ct)
    {
        var chunk = message.Chunk;
        var address = new ConversationAddress(message.TenantId, chunk.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.ToString());
        if (!await grain.IsHostedRunEligibleAsync())
            return HostedRunRequired();
        if (!chunk.Slot.StartsWith("output/", StringComparison.Ordinal) || !await IsActiveRunAsync(grain, chunk.OwnerCommandId) || OutputSlot(chunk.OwnerCommandId,
                new(chunk.Reference.ContentId.ToString("N"), chunk.Reference.ContentType, null, chunk.Reference,
                    "outputs/" + chunk.Slot["output/".Length..])) != chunk.Slot)
            return new(ConversationProgressHandlingOutcome.Rejected, "Output content does not match the active producing run.");
        try
        {
            var outcome = await bodies.StageContentAsync(address, chunk.Reference, chunk.Index, chunk.Bytes, ct);
            return new(outcome == BodyCommitOutcome.Committed ? ConversationProgressHandlingOutcome.Applied :
                ConversationProgressHandlingOutcome.Rejected, outcome == BodyCommitOutcome.Committed ? null : "Output content conflicts with staged bytes.");
        }
        catch (ArgumentException) { return new(ConversationProgressHandlingOutcome.Rejected, "Output content descriptor is invalid."); }
    }

    private async Task<ConversationProgressHandlingResult?> CommitOutputAsync(IConversationGrain grain,
        ConversationAddress address, ConversationProgress progress, CancellationToken ct)
    {
        if (progress.Artifact?.Content is null && progress.Artifact?.RelativePath is null) return null;
        var slot = progress.RunId is { } runId && progress.Kind == ConversationEventKind.Artifact
            ? OutputSlot(runId, progress.Artifact!) : null;
        var outcome = BodyCommitOutcome.Incomplete;
        try
        {
            if (slot is not null && await IsActiveRunAsync(grain, progress.RunId!.Value))
                outcome = await bodies.CommitContentAsync(address, progress.RunId!.Value, slot, progress.Artifact!.Content!, ct);
        }
        catch (ArgumentException) { /* Invalid descriptors follow the existing intake failure path. */ }
        if (outcome == BodyCommitOutcome.Committed) return null;
        const string reason = "Output content is invalid, incomplete or does not match its producing run.";
        await ConversationRunFailureRecorder.RecordAsync(grain, progress, "progress-content", reason);
        return new(ConversationProgressHandlingOutcome.Rejected, reason);
    }

    private static async Task<bool> IsActiveRunAsync(IConversationGrain grain, Guid runId)
    {
        var snapshot = await grain.GetSnapshotAsync();
        return JsonSerializer.Deserialize(snapshot.SnapshotJson,
            ConversationContractsJsonContext.Default.ConversationSnapshot)?.ActiveRunId == runId;
    }

    private static string? OutputSlot(Guid runId, ConversationArtifactReference artifact)
    {
        if (artifact.Content is not { Kind: MissionContentKind.Output } content || MissionProducedFiles.OutputPathSlot(artifact.RelativePath) is not { } slot)
            return null;
        return content.ContentId == ConversationDeterministicIds.Body(runId, "mission-content/" + slot) &&
            artifact.ArtifactId == content.ContentId.ToString("N") && artifact.ContentType == content.ContentType ? slot : null;
    }

    /// <summary>Commits and verifies bodies before the grain decides whether to adopt the fact.</summary>
    private async Task<BodyIntakeResult> CommitBodiesAsync(
        ConversationAddress address, ConversationProgress progress, CancellationToken ct)
    {
        if (progress.DeltaText is not null)
            return new(BodyIntakeOutcome.Invalid, "Only a live delta carries inline text.", new Dictionary<Guid, string>());
        if (progress.ProducedFiles is { Utf8Bytes: > MissionProducedFiles.MaxManifestBytes })
            return new(BodyIntakeOutcome.Invalid, "Produced-file manifest exceeds 32 KiB.", new Dictionary<Guid, string>());
        return await new ConversationBodyIntake(bodies).CommitAsync(address, ExpectedBodies(progress), ct);
    }

    /// <summary>Every body field a progress fact may carry, each owned by its event id.</summary>
    private static ExpectedBody[] ExpectedBodies(ConversationProgress progress) =>
    [
        new(progress.Text, progress.EventId, ConversationBodyFields.Text, Required: false),
        new(progress.Reason, progress.EventId, ConversationBodyFields.Reason, Required: false),
        new(progress.MissionHandsRequest?.Arguments, progress.EventId, ConversationBodyFields.Arguments,
            Required: progress.MissionHandsRequest is not null, IsJson: true),
        new(progress.OpaqueContinuation, progress.EventId, ConversationBodyFields.Continuation, Required: false),
        new(progress.ProducedFiles, progress.EventId, ConversationBodyFields.MissionProducedFiles, Required: false, IsJson: true),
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
