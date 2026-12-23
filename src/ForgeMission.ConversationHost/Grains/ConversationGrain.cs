using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Messaging;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.EventSourcing;
using Orleans.EventSourcing.CustomStorage;
using Orleans.Providers;
using Orleans.Runtime;
using Orleans.Utilities;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>
/// The sole sequence allocator and event appender for one conversation (Phase 54). A journaled
/// grain: every mutating call decides one <see cref="ConversationTransition"/> against the confirmed
/// <see cref="ConversationState"/> — all ids, sequences and timestamps allocated up front — and raises
/// it as a conditional event. The CustomStorage adapter (<see cref="IConversationEventStore"/>)
/// commits the state row, the events and their receipts in ONE entity-group transaction, so a crash
/// can never leave them apart. A conditional event that loses to a concurrent writer (a stale ETag,
/// or an ambiguous commit that actually landed) is dropped by Orleans; the call then re-decides once
/// against the freshly read state, where the receipt row decides "already accepted".
///
/// A call returns only after its transition is confirmed (D8). Only then are its events published
/// to the subscribed <see cref="IConversationEventObserver"/>s (D11, Phase 54 F1) and any owed
/// mission command sent (D10): the command is durable in <see cref="ConversationState.OwedDispatches"/>
/// first, a reminder registered before the raise retries it, and a send failure propagates to the
/// caller for broker redelivery.
///
/// Observers are one per Host process per conversation, held in memory only with a 2-minute lease
/// (F2): a reactivation elsewhere starts empty and each Host's 30 s resubscribe restores it. Every
/// notification is one-way, so a dead or slow Host never blocks a commit.
/// </summary>
[LogConsistencyProvider(ProviderName = LogConsistencyProviderName)]
public sealed partial class ConversationGrain(
    IConversationEventStore eventStore,
    IConversationBodyStore bodies,
    IConversationCommandDispatcher dispatcher,
    ILogger<ConversationGrain> logger,
    TimeProvider timeProvider)
    : JournaledGrain<ConversationState, ConversationTransition>, IConversationGrain, IRemindable,
      ICustomStorageInterface<ConversationState, ConversationTransition>
{
    /// <summary>The CustomStorage log-consistency provider name the composition root registers.</summary>
    public const string LogConsistencyProviderName = "conversation-state";

    private const string OutboxReminderName = "mission-command-outbox";

    private static readonly TimeSpan OutboxReminderDueTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OutboxReminderPeriod = TimeSpan.FromMinutes(1);

    /// <summary>F2: an observer a Host stops renewing is dropped after this long.</summary>
    private static readonly TimeSpan ObserverLease = TimeSpan.FromMinutes(2);

    // In memory, per activation (F1): each Host's resubscribe restores it after a reactivation.
    private readonly ObserverManager<IConversationEventObserver> _observers = new(ObserverLease, logger);

    // The s-state row version and ETag this activation last read or wrote — the concurrency proof
    // the adapter commits against. Per activation, because the store is a shared singleton.
    private StoredStateToken? _stateToken;

    private ConversationAddress Address => ConversationAddress.Parse(this.GetPrimaryKeyString());

    /// <summary>The durable retry driver for owed mission commands. A tick with nothing owed means
    /// the reminder outlived its commands; it is unregistered here rather than left to fire forever.</summary>
    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName == LocalRunReminderName)
            await ProcessLocalRunReminderAsync();
        else if (reminderName == OutboxReminderName)
            await DrainOutboxAsync(unregisterWhenEmpty: true);
    }

    // -- Mission Conversations: one per forge run --

    public Task<ConversationCommandOutcomeResult> AcceptMissionConversationCreateAsync(MissionConversationCreateInput input) =>
        CommitTransitionAsync(() => Task.FromResult(DecideMissionConversationCreate(input)));

    private Decision<ConversationCommandOutcomeResult> DecideMissionConversationCreate(MissionConversationCreateInput input)
    {
        var launch = JsonSerializer.Deserialize(input.LaunchJson, ConversationContractsJsonContext.Default.DurableMissionLaunch);
        string? reason = null;
        if (input.CommandId == Guid.Empty || input.ProjectId == Guid.Empty || !DurableMissionPackageAdmission.TryValidate(launch, out reason))
            return CommandOutcome(ConversationCommandOutcome.Invalid, reason ?? "A Mission Conversation requires a valid immutable launch.");
        if (Exists)
        {
            var pinned = DeserializeMissionHands(State.MissionConversationLaunchJson,
                ConversationContractsJsonContext.Default.DurableMissionLaunch);
            return State.ProjectId == input.ProjectId && pinned is not null && DurableMissionLaunchComparison.SameLaunch(pinned, launch!)
                ? Done(new ConversationCommandOutcomeResult(ConversationCommandOutcome.Accepted,
                    new ConversationCommandAcceptance(Address.ConversationId, null, State.LastSequence, State.Status), null))
                : CommandOutcome(ConversationCommandOutcome.Conflict, "This Mission Conversation is already pinned differently.");
        }

        var created = new MissionConversationCreated(Address.TenantId, Address.ConversationId, input.ProjectId,
            JsonSerializer.Serialize(launch, ConversationContractsJsonContext.Default.DurableMissionLaunch));
        return new(new ConversationCommandOutcomeResult(ConversationCommandOutcome.Accepted,
                new ConversationCommandAcceptance(Address.ConversationId, null, 0, State.Status), null),
            new ConversationTransition([], [created], DateTimeOffset.UtcNow));
    }

    public Task<ConversationCommandOutcomeResult> AcceptMissionConversationTurnAsync(MissionConversationTurnInput input) =>
        CommitTransitionAsync(() => DecideMissionConversationTurnAsync(input));

    private async Task<Decision<ConversationCommandOutcomeResult>> DecideMissionConversationTurnAsync(MissionConversationTurnInput input)
    {
        var ct = CancellationToken.None;
        if (!Exists)
            return CommandOutcome(ConversationCommandOutcome.Conflict, "This conversation is not a Mission Conversation.");
        if (State.LocalRun is not null)
            return CommandOutcome(ConversationCommandOutcome.Conflict, "This conversation already has a local run.");
        var text = ConversationBodyJson.Reference(input.TextBodyJson);
        var named = ConversationBodyJson.Reference(input.InputsBodyJson);
        var workspace = ConversationBodyJson.Reference(input.WorkspaceBodyJson);
        var (invalid, launch, package, turnId) = DecideMissionTurnIdentity(input, text, named, workspace);
        if (invalid is not null)
            return invalid.Value;
        var duplicate = await ResolveMissionTurnReceiptAsync(input, turnId, launch!, text, named, workspace, ct);
        if (duplicate is not null)
            return duplicate.Value;
        var goal = text ?? named!;
        var (verified, rejected) = await AdmitTurnInputsAsync(input.CommandId, goal, named, ct);
        if (rejected is { } rejection)
            return rejection;
        if (State.ActiveRunId is not null)
            return CommandOutcome(ConversationCommandOutcome.RunAlreadyActive, "This Mission Conversation already has an active turn.");
        var admission = await AdmitNamedInputsAsync(input.CommandId, verified!, named, package!, ct);
        if (admission.Outcome != ConversationCommandOutcome.Accepted)
            return CommandOutcome(admission.Outcome, admission.Reason);
        var command = new ConversationCommand(input.CommandId, Address.ConversationId,
            ConversationDeterministicIds.MissionTurnAttempt(input.CommandId), ConversationCommandKind.StartMission,
            "Durable", goal, [], null, Launch: launch, TurnId: turnId, NamedInputs: admission.Reference,
            Workspace: workspace);
        var memory = await ComposeMissionInputAsync(command, turnId, ct);
        return PlanRunStart(command with { MissionInput = memory?.Reference }, memory?.Text, []);
    }

    private (Decision<ConversationCommandOutcomeResult>? Rejection, DurableMissionLaunch? Launch,
        ValidatedDurableMissionPackage? Package, Guid TurnId) DecideMissionTurnIdentity(
        MissionConversationTurnInput input, ConversationBodyReference? text,
        ConversationBodyReference? named, ConversationBodyReference? workspace)
    {
        if (input.CommandId == Guid.Empty || workspace is not null || (text is null) == (named is null))
            return (CommandOutcome(ConversationCommandOutcome.Invalid,
                "A turn requires exactly one text or named-input body and no workspace."), null, null, Guid.Empty);
        var launch = DeserializeMissionHands(State.MissionConversationLaunchJson,
            ConversationContractsJsonContext.Default.DurableMissionLaunch);
        if (!DurableMissionPackageAdmission.TryValidate(launch, out var package, out var reason))
            return (CommandOutcome(ConversationCommandOutcome.Conflict,
                reason ?? "The pinned launch is invalid."), null, null, Guid.Empty);
        return (null, launch, package, ConversationDeterministicIds.MissionTurn(input.CommandId));
    }

    private async Task<Decision<ConversationCommandOutcomeResult>?> ResolveMissionTurnReceiptAsync(
        MissionConversationTurnInput input, Guid turnId, DurableMissionLaunch launch, ConversationBodyReference? text, ConversationBodyReference? named, ConversationBodyReference? workspace, CancellationToken ct)
    {
        var existing = await eventStore.FindByEventIdAsync(Address, input.CommandId, ct);
        if (existing is null)
            return null;
        var accepted = existing.AcceptedCommandJson is null ? null : JsonSerializer.Deserialize(
            existing.AcceptedCommandJson, ConversationContractsJsonContext.Default.ConversationCommand);
        return accepted is not null && SameMissionTurn(accepted, input, turnId, launch, text, named, workspace)
            ? Done(new ConversationCommandOutcomeResult(ConversationCommandOutcome.Accepted,
                new ConversationCommandAcceptance(Address.ConversationId, accepted.RunId, existing.Event.Sequence + 1,
                    ConversationRunStatus.Queued, accepted.TurnId), null))
            : CommandOutcome(ConversationCommandOutcome.Conflict, "The command id was already used differently.");
    }

    private async Task<(string? Content, Decision<ConversationCommandOutcomeResult>? Rejection)> AdmitTurnInputsAsync(
        Guid commandId, ConversationBodyReference goal, ConversationBodyReference? submitted, CancellationToken ct)
    {
        var field = submitted is null ? ConversationBodyFields.Text : ConversationBodyFields.MissionInputs;
        var intake = await new ConversationBodyIntake(bodies).CommitAsync(Address, [new(goal, commandId, field)], ct);
        if (intake.Outcome != BodyIntakeOutcome.Accepted)
            return (null, CommandOutcome(StartIntakeOutcome(intake.Outcome), intake.Reason));
        var text = intake.Text(goal);
        if (submitted is null && string.IsNullOrWhiteSpace(text))
            return (null, CommandOutcome(ConversationCommandOutcome.Invalid, "A required text is blank."));
        return (text, null);
    }

    private async Task<(ConversationBodyReference? Reference, ConversationCommandOutcome Outcome, string? Reason)> AdmitNamedInputsAsync(
        Guid commandId, string text, ConversationBodyReference? submitted,
        ValidatedDurableMissionPackage package, CancellationToken ct)
    {
        var inputs = submitted is null
            ? new MissionNamedInputs(new(StringComparer.Ordinal) { [package.Input.RootInputName] = text }, new(StringComparer.Ordinal))
            : ParseNamedInputs(text);
        var reason = ValidateNamedInputs(inputs, package);
        if (reason is not null)
            return (null, ConversationCommandOutcome.Invalid, reason);
        reason = await AdoptInputArtifactsAsync(commandId, inputs!, ct);
        if (reason is not null)
            return (null, ConversationCommandOutcome.Invalid, reason);
        var committed = await CommitNamedInputsAsync(commandId, inputs!, submitted, ct);
        return committed.Outcome == BodyCommitOutcome.Conflict
            ? (null, ConversationCommandOutcome.Conflict, "Different named inputs are already recorded for this command.")
            : (committed.Reference, ConversationCommandOutcome.Accepted, null);
    }

    private static ConversationCommandOutcome StartIntakeOutcome(BodyIntakeOutcome outcome) => outcome switch
    {
        BodyIntakeOutcome.Incomplete => ConversationCommandOutcome.BodyIncomplete,
        BodyIntakeOutcome.Conflict => ConversationCommandOutcome.Conflict,
        _ => ConversationCommandOutcome.Invalid,
    };

    private bool SameMissionTurn(ConversationCommand accepted, MissionConversationTurnInput input, Guid turnId,
        DurableMissionLaunch launch, ConversationBodyReference? text,
        ConversationBodyReference? named, ConversationBodyReference? workspace)
    {
        var sameInput = text is not null ? ConversationBodies.Same(accepted.Goal, text)
            : ConversationBodies.Same(accepted.NamedInputs, named);
        return sameInput && SameMissionTurnIdentity(accepted, input.CommandId, turnId, launch) &&
            ConversationBodies.Same(accepted.Workspace, workspace);
    }

    private bool SameMissionTurnIdentity(ConversationCommand accepted, Guid commandId, Guid turnId, DurableMissionLaunch launch) =>
        accepted.CommandId == commandId && accepted.ConversationId == Address.ConversationId &&
        accepted.TurnId == turnId && accepted.RunId == ConversationDeterministicIds.MissionTurnAttempt(commandId) &&
        accepted.Launch is not null && DurableMissionLaunchComparison.SameLaunch(accepted.Launch, launch);

    private async Task<MissionNamedInputs?> ReadNamedInputsAsync(ConversationBodyReference source, CancellationToken ct)
    {
        if (!ConversationBodies.IsValid(source))
            return null;
        return ParseNamedInputs(await bodies.ReadAsync(Address, source, ct));
    }

    private static MissionNamedInputs? ParseNamedInputs(string content)
    {
        try
        {
            return JsonSerializer.Deserialize(content, ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ValidateNamedInputs(MissionNamedInputs? inputs, ValidatedDurableMissionPackage package)
    {
        if (inputs?.Strings is null || inputs.Artifacts is null || inputs.Strings.Values.Any(value => value is null))
            return "Named inputs require string and artifact maps with non-null values.";
        var names = inputs.Strings.Keys.Concat(inputs.Artifacts.Keys).ToArray();
        if (names.Length > MissionContentLimits.MaxInputCount)
            return "Named input count exceeds 32.";
        if (!DurableMissionPackageValidator.TryValidateInputNames(package, names, out var reason))
            return reason;
        long bytes = 0;
        foreach (var reference in inputs.Artifacts.Values)
        {
            if (reference is null || reference.Kind != MissionContentKind.Input ||
                reference.ByteLength < 0 || reference.ByteLength > MissionContentLimits.MaxContentBytes)
                return "An input artifact descriptor is invalid.";
            bytes += reference.ByteLength;
        }
        if (bytes > MissionContentLimits.MaxInputBytes ||
            JsonSerializer.SerializeToUtf8Bytes(inputs with { Strings = [] },
                ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs).Length > MissionContentLimits.MaxDescriptorBytes)
            return "Input artifacts exceed their fixed aggregate or descriptor limit.";
        return JsonSerializer.SerializeToUtf8Bytes(inputs,
                ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs).Length > ConversationBodyLimits.MaxBodyBytes
            ? "Named input JSON exceeds 4 MiB." : null;
    }

    private async Task<string?> AdoptInputArtifactsAsync(Guid commandId, MissionNamedInputs inputs, CancellationToken ct)
    {
        foreach (var (name, reference) in inputs.Artifacts)
        {
            try
            {
                if (await bodies.CommitContentAsync(Address, commandId, "input/" + name, reference, ct) != BodyCommitOutcome.Committed)
                    return "An input artifact is incomplete or conflicts with its staged content.";
            }
            catch (ArgumentException)
            {
                return "An input artifact identity or descriptor is invalid.";
            }
        }
        return null;
    }

    private async Task<(ConversationBodyReference Reference, BodyCommitOutcome Outcome)> CommitNamedInputsAsync(
        Guid commandId, MissionNamedInputs inputs, ConversationBodyReference? submitted, CancellationToken ct)
    {
        var body = ConversationBodies.Create(commandId, ConversationBodyFields.MissionInputs,
            JsonSerializer.Serialize(inputs, ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs));
        if (submitted is null)
        {
            foreach (var chunk in ConversationBodies.Chunks(body))
                await bodies.StageAsync(Address, body.Reference.BodyId, chunk.Index, chunk.Bytes, ct);
        }
        var reference = submitted ?? body.Reference;
        var committed = await bodies.CommitAsync(Address, reference, ct);
        if (committed.Outcome == BodyCommitOutcome.Incomplete)
            throw new ConversationBodyUnavailableException("The canonical named-input body is incomplete.");
        return (reference, committed.Outcome);
    }

    public async Task<ConversationCommandOutcomeResult> CancelMissionConversationTurnAsync(MissionConversationCancelInput input)
    {
        var result = await CommitTransitionAsync(() => DecideCancelMissionConversationTurnAsync(input));
        if (result.Outcome == ConversationCommandOutcome.Accepted && State.LocalRun is not null)
            await UnregisterInactiveLocalRunReminderAsync();
        return result;
    }

    private async Task<Decision<ConversationCommandOutcomeResult>> DecideCancelMissionConversationTurnAsync(MissionConversationCancelInput input)
    {
        var ct = CancellationToken.None;
        if (!Exists || input.CommandId == Guid.Empty || input.TurnId == Guid.Empty || input.TurnAttemptId == Guid.Empty)
            return CommandOutcome(ConversationCommandOutcome.Invalid, "The cancellation request is invalid.");
        if (State.LocalRun is { } local && !MatchesLocalRunTurn(local, input))
            return CommandOutcome(ConversationCommandOutcome.Conflict, "The cancellation does not match the accepted local turn.");
        var existing = await eventStore.FindByEventIdAsync(Address, input.CommandId, ct);
        if (existing is not null)
            return ReplayCancellation(input, existing.Event);
        if (State.ActiveRunId != input.TurnAttemptId)
        {
            var terminal = await ReadTerminalMissionTurnAsync(input.TurnId, input.TurnAttemptId, ct);
            return terminal is null
                ? CommandOutcome(ConversationCommandOutcome.Conflict, "The cancellation does not match an active or terminal turn.")
                : Done(new ConversationCommandOutcomeResult(ConversationCommandOutcome.Accepted,
                    new ConversationCommandAcceptance(Address.ConversationId, input.TurnAttemptId, terminal.Sequence, terminal.RunStatus!.Value, input.TurnId), null));
        }
        var start = State.ActiveStartCommandJson is null ? null : JsonSerializer.Deserialize(State.ActiveStartCommandJson, ConversationContractsJsonContext.Default.ConversationCommand);
        if (start?.TurnId != input.TurnId)
            return CommandOutcome(ConversationCommandOutcome.Conflict, "The cancellation does not match the active turn.");
        var cancelled = PlanRunInterruption(input.CommandId, input.TurnAttemptId, OperatorCancellationReason, timeProvider.GetUtcNow());
        return new(new ConversationCommandOutcomeResult(ConversationCommandOutcome.Accepted,
                new ConversationCommandAcceptance(Address.ConversationId, input.TurnAttemptId, cancelled.Sequence, ConversationRunStatus.Interrupted, input.TurnId), null),
            EventTransition(cancelled));
    }

    // -- Generic mission hands --
    // Deliberately part of this grain: ConversationGrain remains the sole canonical event/sequence
    // owner. The generic runner supplies requests; it cannot create a second durable ledger or
    // bypass these exact correlation checks.

    public Task<MissionHandsGrainResult> AttachMissionHandsAsync(MissionHandsJsonInput input) =>
        CommitTransitionAsync(() => Task.FromResult(DecideAttachMissionHands(input)));

    private Decision<MissionHandsGrainResult> DecideAttachMissionHands(MissionHandsJsonInput input)
    {
        var attachment = JsonSerializer.Deserialize(input.Json, ConversationContractsJsonContext.Default.AttachMissionHandsRequest);
        if (!Exists || attachment is null || attachment.ConversationId != Address.ConversationId || attachment.AttachmentId == Guid.Empty ||
            attachment.ApplicationSessionId == Guid.Empty || !ValidMissionHandsLaunch(attachment.Launch))
            return Done(MissionHandsReject("Invalid mission hands attachment."));
        if (!MatchesPinnedLaunch(attachment.Launch))
            return Done(MissionHandsReject("The attachment launch does not match the pinned approved launch."));

        var priorAttachment = DeserializeMissionHands(State.MissionHandsAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var now = DateTimeOffset.UtcNow;
        var freshJson = JsonSerializer.Serialize(new MissionHandsAttachment(
            attachment.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId, attachment.Launch, now),
            ConversationContractsJsonContext.Default.MissionHandsAttachment);

        // While the old Bob may still hold a real side effect, a different fresh attachment waits as
        // pending: it has no work until old Bob drains and the old attachment durably detaches.
        var asPending = priorAttachment is not null && priorAttachment.AttachmentId != attachment.AttachmentId &&
            State.MissionHandsInFlight;
        if (asPending)
        {
            var pendingAttachment = DeserializeMissionHands(State.MissionHandsPendingAttachmentJson,
                ConversationContractsJsonContext.Default.MissionHandsAttachment);
            if (pendingAttachment is not null && pendingAttachment.AttachmentId != attachment.AttachmentId)
                return Done(MissionHandsReject("A mission hands attachment handoff is already pending."));
        }

        var pinLaunch = State.MissionHandsLaunchJson is null
            ? JsonSerializer.Serialize(attachment.Launch, ConversationContractsJsonContext.Default.DurableMissionLaunch)
            : null;
        return new(MissionHandsAccept(State.MissionHandsInFlight ? MissionHandsStatus.InFlight : MissionHandsStatus.Attached, State.LastSequence),
            new ConversationTransition([], [new HandsAttached(pinLaunch, freshJson, asPending)], now));
    }

    public Task<MissionHandsGrainResult> DetachMissionHandsAsync(MissionHandsJsonInput input) =>
        CommitTransitionAsync(() => Task.FromResult(DecideDetachMissionHands(input)));

    private Decision<MissionHandsGrainResult> DecideDetachMissionHands(MissionHandsJsonInput input)
    {
        var request = JsonSerializer.Deserialize(input.Json, ConversationContractsJsonContext.Default.DetachMissionHandsRequest);
        var attachment = DeserializeMissionHands(State.MissionHandsAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        if (request is null || request.ConversationId != Address.ConversationId || attachment?.AttachmentId != request.AttachmentId)
            return Done(MissionHandsReject("The mission hands attachment is stale or foreign."));
        var pendingAttachment = DeserializeMissionHands(State.MissionHandsPendingAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);

        // A detach is the durable acknowledgement that Application has already cancelled/drained
        // this attachment's Bob. Only here may its claim be requeued for a pending fresh attach.
        var promoted = pendingAttachment is null ? null : JsonSerializer.Serialize(
            pendingAttachment, ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var status = State.MissionHandsRequestJson is null ? MissionHandsStatus.Completed :
            pendingAttachment is null ? MissionHandsStatus.AwaitingHands : MissionHandsStatus.Attached;
        return new(MissionHandsAccept(status, State.LastSequence),
            new ConversationTransition([], [new HandsDetached(promoted)], DateTimeOffset.UtcNow));
    }

    private bool MatchesPinnedLaunch(DurableMissionLaunch launch)
    {
        var pinned = DeserializeMissionHands(State.MissionHandsLaunchJson, ConversationContractsJsonContext.Default.DurableMissionLaunch);
        if (pinned is not null) return DurableMissionLaunchComparison.SameLaunch(pinned, launch);

        // Client inference must match the approved conversation even on the first attachment.
        var approved = DeserializeMissionHands(State.MissionConversationLaunchJson, ConversationContractsJsonContext.Default.DurableMissionLaunch);
        return (!DurableMissionPackageAdmission.UsesClientInference(approved) && !DurableMissionPackageAdmission.UsesClientInference(launch))
            || DurableMissionLaunchComparison.SameLaunch(approved, launch);
    }

    public Task<MissionHandsGrainResult> RecordMissionHandsRequestAsync(MissionHandsRequestInput input) =>
        CommitTransitionAsync(() => Task.FromResult(DecideMissionHandsRequest(input)));

    private Decision<MissionHandsGrainResult> DecideMissionHandsRequest(MissionHandsRequestInput input)
    {
        var request = JsonSerializer.Deserialize(input.RequestWireJson, ConversationContractsJsonContext.Default.MissionToolRequestWire);
        if (!Exists || request is null || request.ConversationId != Address.ConversationId || request.ToolRequestId == Guid.Empty ||
            request.TurnAttemptId == Guid.Empty || string.IsNullOrWhiteSpace(request.ToolName) ||
            ConversationBodyJson.Reference(input.ContinuationBodyJson) is not { Utf8Bytes: > 0 } || State.MissionHandsLaunchJson is null)
            return Done(MissionHandsReject("Invalid mission hands request."));
        var launch = DeserializeMissionHands(State.MissionConversationLaunchJson, ConversationContractsJsonContext.Default.DurableMissionLaunch);
        if (DurableMissionPackageAdmission.UsesClientInference(launch) != (request.ToolName == PipelineToolCall.ClientInference))
            return Done(MissionHandsReject("The request type does not match the pinned mission provider."));
        if (ReplayMissionHandsRequest(input, request) is { } replay)
            return Done(replay);

        var now = DateTimeOffset.UtcNow;
        var requested = new ConversationEvent(request.ToolRequestId, 1, Address.ConversationId, State.ActiveRunId,
            State.LastSequence + 1, ConversationEventKind.MissionHandsRequested, ConversationParticipant.Forge,
            null, null, null, null, null, now, MissionHandsRequest: ClientRequest(request));
        var requestedBodies = new ConversationEventBodies(HandsArguments: request.Arguments);
        var fact = new HandsRequested(JsonSerializer.Serialize(request, ConversationContractsJsonContext.Default.MissionToolRequestWire),
            input.ContinuationBodyJson!, input.ProducedFilesBodyJson);
        if (State.MissionHandsAttachmentJson is not null)
            return new(MissionHandsAccept(MissionHandsStatus.Attached, requested.Sequence),
                new ConversationTransition([ToTransitionEvent(requested, requestedBodies)], [fact], now));

        var awaiting = new ConversationEvent(ConversationDeterministicIds.MissionHandsAwaiting(request.ToolRequestId), 1,
            Address.ConversationId, State.ActiveRunId, requested.Sequence + 1,
            ConversationEventKind.MissionHandsAwaiting, ConversationParticipant.Forge, null, null,
            "Awaiting a live Application/Bob attachment.", null, null, now);
        return new(MissionHandsAccept(MissionHandsStatus.AwaitingHands, awaiting.Sequence),
            new ConversationTransition([ToTransitionEvent(requested, requestedBodies), ToTransitionEvent(awaiting)], [fact], now));
    }

    private MissionHandsGrainResult? ReplayMissionHandsRequest(MissionHandsRequestInput input, MissionToolRequestWire request)
    {
        if (State.MissionHandsRequestJson is not null)
        {
            var requestJson = JsonSerializer.Serialize(request, ConversationContractsJsonContext.Default.MissionToolRequestWire);
            var same = State.MissionHandsRequestJson == requestJson &&
                ConversationBodies.Same(ConversationBodyJson.Reference(State.MissionHandsContinuationBodyJson),
                    ConversationBodyJson.Reference(input.ContinuationBodyJson)) &&
                ConversationBodies.Same(ConversationBodyJson.Reference(State.MissionHandsProducedFilesBodyJson),
                    ConversationBodyJson.Reference(input.ProducedFilesBodyJson));
            return same ? MissionHandsAccept(State.MissionHandsAttachmentJson is null ? MissionHandsStatus.AwaitingHands : MissionHandsStatus.Attached,
                State.LastSequence) : MissionHandsReject("A mission attempt already has a different outstanding hands request.");
        }
        return State.MissionHandsCompletedToolRequestId == request.ToolRequestId
            ? MissionHandsReject("The mission hands request is late.") : null;
    }

    public Task<MissionHandsGrainResult> AcceptMissionHandsResultAsync(MissionHandsJsonInput input) =>
        CommitTransitionAsync(() => DecideMissionHandsResultAsync(input));

    private async Task<Decision<MissionHandsGrainResult>> DecideMissionHandsResultAsync(MissionHandsJsonInput input)
    {
        var result = JsonSerializer.Deserialize(input.Json, ConversationContractsJsonContext.Default.SubmitMissionToolResultIngress);
        if (!Exists || result is null || result.ConversationId != Address.ConversationId || result.AttachmentId == Guid.Empty ||
            result.TurnAttemptId == Guid.Empty || result.CommandId == Guid.Empty || result.ToolRequestId == Guid.Empty ||
            !Enum.IsDefined(result.Outcome))
            return Done(MissionHandsReject("Invalid mission hands result."));
        var canonicalResult = JsonSerializer.Serialize(result,
            ConversationContractsJsonContext.Default.SubmitMissionToolResultIngress);
        if (State.MissionHandsCompletedCommandId == result.CommandId &&
            State.MissionHandsCompletedToolRequestId == result.ToolRequestId)
            return Done(State.MissionHandsCompletedResultJson == canonicalResult
                ? MissionHandsAccept(MissionHandsStatus.Completed, State.MissionHandsResultSequence)
                : MissionHandsReject("A replayed mission hands result does not exactly match the accepted result."));
        if (State.MissionHandsCompletedToolRequestId == result.ToolRequestId)
            return Done(MissionHandsReject("The mission hands result is late or uses a different command."));
        var attachment = DeserializeMissionHands(State.MissionHandsAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var outstanding = DeserializeMissionHands(State.MissionHandsRequestJson,
            ConversationContractsJsonContext.Default.MissionToolRequestWire);
        if (attachment?.AttachmentId != result.AttachmentId || outstanding is null ||
            outstanding.ToolRequestId != result.ToolRequestId || outstanding.TurnAttemptId != result.TurnAttemptId ||
            !State.MissionHandsInFlight)
            return Done(MissionHandsReject("The mission hands result is wrong, late, or detached."));
        if (ConversationBodyJson.Reference(State.MissionHandsContinuationBodyJson) is null)
            return Done(MissionHandsReject("The outstanding mission hands request has no saved continuation; retry the turn."));

        var startCommand = JsonSerializer.Deserialize(State.ActiveStartCommandJson
                ?? throw new InvalidOperationException("No active generic start command for a mission hands result."),
            ConversationContractsJsonContext.Default.ConversationCommand)
            ?? throw new InvalidOperationException("Active generic start command deserialized to null.");
        var continuationContent = result.Outcome is MissionToolOutcome.DeniedByPolicy
            or MissionToolOutcome.DeniedOutOfProfile or MissionToolOutcome.DeniedByOperator
            ? null : result.Content ?? result.Reason;
        // The continuation keeps the start command's MissionInput reference: the same history body,
        // already written at the start send, so a resumed run keeps the chat history (Phase 58).
        var continuation = startCommand with
        {
            CommandId = ConversationDeterministicIds.MissionHandsContinuation(result.ToolRequestId),
            Kind = ConversationCommandKind.ContinueAfterTool,
            ToolResult = new ConversationToolResultWire(result.ToolRequestId, continuationContent,
                result.Outcome != MissionToolOutcome.Succeeded),
            OpaqueContinuation = ConversationBodyJson.Reference(State.MissionHandsContinuationBodyJson),
            ProducedFiles = ConversationBodyJson.Reference(State.MissionHandsProducedFilesBodyJson),
            ProviderToolCallId = outstanding.ProviderToolCallId,
        };
        var fact = new ConversationEvent(result.CommandId, 1, Address.ConversationId, State.ActiveRunId,
            State.LastSequence + 1, ConversationEventKind.MissionHandsResult, ConversationParticipant.Forge,
            null, null, null, null, null, DateTimeOffset.UtcNow,
            MissionHandsOutcome: result.Outcome);
        // The result's command id is client-chosen and becomes an event id: a reuse of any recorded
        // event id is a typed rejection, never a storage failure.
        if (await eventStore.FindByEventIdAsync(Address, result.CommandId, CancellationToken.None) is not null)
            return Done(MissionHandsReject("The mission hands result command id was already used."));
        // The one deterministic continuation is owed in the same transition that terminalizes the
        // request, so no second result can ever reach a later dispatch.
        return new(MissionHandsAccept(MissionHandsStatus.Completed, fact.Sequence), EventTransition(fact,
            new ConversationEventBodies(Text: result.Content, Reason: result.Reason),
            new HandsResultAccepted(result.ToolRequestId, result.CommandId, canonicalResult, fact.Sequence, continuation.CommandId),
            Owed(continuation)));
    }

    /// <summary>Returns the one Host-owned outstanding request only to its exact live
    /// Application attachment.  This is deliberately a grain query rather than an adapter
    /// reconstruction: a caller cannot manufacture a tool name, arguments, continuation, or
    /// correlation that Bob might execute.</summary>
    public Task<MissionHandsGrainResult> GetMissionHandsWorkAsync(MissionHandsJsonInput input)
    {
        var query = JsonSerializer.Deserialize(input.Json, ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest);
        var attachment = DeserializeMissionHands(State.MissionHandsAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var pendingAttachment = DeserializeMissionHands(State.MissionHandsPendingAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var outstanding = DeserializeMissionHands(State.MissionHandsRequestJson,
            ConversationContractsJsonContext.Default.MissionToolRequestWire);
        if (!Exists || query is null || query.ConversationId != Address.ConversationId)
            return Task.FromResult(MissionHandsWorkReject("The mission hands attachment is stale or foreign."));
        if (State.MissionHandsInFlight && pendingAttachment?.AttachmentId == query.AttachmentId &&
            pendingAttachment.ApplicationSessionId == query.ApplicationSessionId)
            return Task.FromResult(MissionHandsWork(MissionHandsStatus.InFlight, pendingAttachment, null, State.LastSequence));
        if (attachment?.AttachmentId != query.AttachmentId || attachment.ApplicationSessionId != query.ApplicationSessionId)
            return Task.FromResult(MissionHandsWorkReject("The mission hands attachment is stale or foreign."));


        var status = State.MissionHandsCancelled ? MissionHandsStatus.Cancelled :
            State.MissionHandsInterrupted ? MissionHandsStatus.Interrupted :
            outstanding is null ? MissionHandsStatus.Completed :
            State.MissionHandsInFlight ? MissionHandsStatus.InFlight : MissionHandsStatus.Attached;
        return Task.FromResult(MissionHandsWork(status, attachment, outstanding, State.LastSequence, State.MissionHandsTerminalReason));
    }

    /// <summary>Atomically transitions the exact Host-owned outstanding request to in-flight.
    /// Only the caller receiving its payload may admit Bob; concurrent callers receive no
    /// payload. A replacement attachment remains payload-free until Application has drained Bob
    /// and the active attachment has durably detached.</summary>
    public Task<MissionHandsGrainResult> ClaimMissionHandsWorkAsync(MissionHandsJsonInput input) =>
        CommitTransitionAsync(() => DecideClaimMissionHandsWorkAsync(input));

    private async Task<Decision<MissionHandsGrainResult>> DecideClaimMissionHandsWorkAsync(MissionHandsJsonInput input)
    {
        var query = JsonSerializer.Deserialize(input.Json, ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest);
        var attachment = DeserializeMissionHands(State.MissionHandsAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var pendingAttachment = DeserializeMissionHands(State.MissionHandsPendingAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var outstanding = DeserializeMissionHands(State.MissionHandsRequestJson,
            ConversationContractsJsonContext.Default.MissionToolRequestWire);
        if (!Exists || query is null || query.ConversationId != Address.ConversationId)
            return Done(ClaimReject("There is no current mission hands request for this attachment."));
        if (State.MissionHandsInFlight && pendingAttachment?.AttachmentId == query.AttachmentId &&
            pendingAttachment.ApplicationSessionId == query.ApplicationSessionId)
            return Done(ClaimResult(MissionHandsStatus.InFlight, null));
        if (attachment?.AttachmentId != query.AttachmentId || attachment.ApplicationSessionId != query.ApplicationSessionId ||
            outstanding is null || State.MissionHandsCancelled)
            return Done(ClaimReject("There is no current mission hands request for this attachment."));
        if (State.MissionHandsInFlight)
            return Done(ClaimResult(MissionHandsStatus.InFlight, null));

        var fact = new ConversationEvent(ConversationDeterministicIds.MissionHandsClaim(outstanding.ToolRequestId, attachment.AttachmentId), 1,
            Address.ConversationId, State.ActiveRunId, State.LastSequence + 1,
            ConversationEventKind.MissionHandsInFlight, ConversationParticipant.Forge, null,
            "Mission hands request claimed for Bob.", null, null, null, DateTimeOffset.UtcNow);
        // The claim id is (request, attachment): an attachment re-registered under the same id after
        // a detach cannot claim the same request twice.
        if (await eventStore.FindByEventIdAsync(Address, fact.EventId, CancellationToken.None) is not null)
            return Done(ClaimReject("This attachment already claimed this mission hands request; attach with a new id."));
        // B13: the claim reply carries no payload. Only the winning claim names the request; Bob
        // then reads it, arguments included, through GetMissionHandsWork.
        return new(ClaimResult(MissionHandsStatus.InFlight, outstanding.ToolRequestId),
            EventTransition(fact, new HandsClaimed()));
    }

    public Task<MissionHandsGrainResult> CancelMissionHandsAttemptAsync(MissionHandsJsonInput input) =>
        CommitTransitionAsync(() => Task.FromResult(DecideCancelMissionHandsAttempt(input)));

    private Decision<MissionHandsGrainResult> DecideCancelMissionHandsAttempt(MissionHandsJsonInput input)
    {
        var request = JsonSerializer.Deserialize(input.Json, ConversationContractsJsonContext.Default.CancelMissionHandsAttemptIngress);
        var attachment = DeserializeMissionHands(State.MissionHandsAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var outstanding = DeserializeMissionHands(State.MissionHandsRequestJson,
            ConversationContractsJsonContext.Default.MissionToolRequestWire);
        if (!Exists || request is null || request.ConversationId != Address.ConversationId || request.Reason is null ||
            attachment?.AttachmentId != request.AttachmentId)
            return Done(MissionHandsReject("The mission hands cancellation is stale, foreign, or already terminal."));
        if (State.MissionHandsCancelled)
            return Done(State.MissionHandsCompletedToolRequestId == request.ToolRequestId
                ? MissionHandsAccept(MissionHandsStatus.Cancelled, State.MissionHandsResultSequence)
                : MissionHandsReject("The mission hands cancellation is stale, foreign, or already terminal."));
        if (outstanding?.ToolRequestId != request.ToolRequestId || outstanding.TurnAttemptId != request.TurnAttemptId)
            return Done(MissionHandsReject("The mission hands cancellation is stale, foreign, or already terminal."));

        var cancellation = new SubmitMissionToolResultIngress(Address.ConversationId, request.AttachmentId, request.TurnAttemptId,
            ConversationDeterministicIds.MissionHandsCancellation(request.ToolRequestId), request.ToolRequestId,
            MissionToolOutcome.Cancelled, null, request.Reason);
        var fact = new ConversationEvent(cancellation.CommandId, 1, Address.ConversationId, State.ActiveRunId,
            State.LastSequence + 1, ConversationEventKind.MissionHandsCancelled, ConversationParticipant.Forge,
            null, null, null, null, null, DateTimeOffset.UtcNow, MissionHandsOutcome: MissionToolOutcome.Cancelled);
        var resultJson = JsonSerializer.Serialize(cancellation, ConversationContractsJsonContext.Default.SubmitMissionToolResultIngress);
        return new(MissionHandsAccept(MissionHandsStatus.Cancelled, fact.Sequence),
            EventTransition(fact, new ConversationEventBodies(Reason: request.Reason),
                new HandsCancelled(request.ToolRequestId, cancellation.CommandId, resultJson, fact.Sequence)));
    }

    /// <summary>Terminalizes unknown in-flight work after a fresh attachment has reconnected but
    /// cannot prove the old Bob drained. Unlike a clean detach, this never redelivers the request:
    /// a possibly executed operation is recorded once as interrupted and any old late result is
    /// conflict/no-op.</summary>
    public Task<MissionHandsGrainResult> RecoverMissionHandsInFlightAsync(MissionHandsJsonInput input) =>
        CommitTransitionAsync(() => Task.FromResult(DecideRecoverMissionHandsInFlight(input)));

    private Decision<MissionHandsGrainResult> DecideRecoverMissionHandsInFlight(MissionHandsJsonInput input)
    {
        var recovery = JsonSerializer.Deserialize(input.Json, ConversationContractsJsonContext.Default.RecoverMissionHandsInFlightRequest);
        var activeAttachment = DeserializeMissionHands(State.MissionHandsAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var pendingAttachment = DeserializeMissionHands(State.MissionHandsPendingAttachmentJson,
            ConversationContractsJsonContext.Default.MissionHandsAttachment);
        var outstanding = DeserializeMissionHands(State.MissionHandsRequestJson,
            ConversationContractsJsonContext.Default.MissionToolRequestWire);
        if (!Exists || recovery is null || recovery.ConversationId != Address.ConversationId)
            return Done(MissionHandsReject("The mission hands recovery attachment is stale or foreign."));
        if (State.MissionHandsInterrupted && activeAttachment?.AttachmentId == recovery.AttachmentId &&
            activeAttachment.ApplicationSessionId == recovery.ApplicationSessionId)
            return Done(MissionHandsAccept(MissionHandsStatus.Interrupted, State.MissionHandsResultSequence));
        if (pendingAttachment?.AttachmentId != recovery.AttachmentId ||
            pendingAttachment.ApplicationSessionId != recovery.ApplicationSessionId)
            return Done(MissionHandsReject("The mission hands recovery attachment is stale or foreign."));
        if (!State.MissionHandsInFlight || outstanding is null)
            return Done(MissionHandsReject("There is no unknown in-flight mission hands request to recover."));

        const string reason = "Mission hands execution was interrupted before Host could prove the prior Bob stopped.";
        // The fixed reason is Forge text, not a body: it lives on the event and the fact, not the result record.
        var terminal = new SubmitMissionToolResultIngress(Address.ConversationId, recovery.AttachmentId,
            outstanding.TurnAttemptId, ConversationDeterministicIds.MissionHandsInterruption(outstanding.ToolRequestId),
            outstanding.ToolRequestId, MissionToolOutcome.Interrupted, null, null);
        var fact = new ConversationEvent(terminal.CommandId, 1, Address.ConversationId, State.ActiveRunId,
            State.LastSequence + 1, ConversationEventKind.MissionHandsInterrupted, ConversationParticipant.Forge,
            null, null, reason, null, null, DateTimeOffset.UtcNow,
            MissionHandsOutcome: MissionToolOutcome.Interrupted);
        // The fresh attachment is promoted in the same transition as the terminal fact. It can
        // observe the outcome and later receive a newly requested operation, never this one.
        var interrupted = new HandsInterrupted(outstanding.ToolRequestId, terminal.CommandId,
            JsonSerializer.Serialize(terminal, ConversationContractsJsonContext.Default.SubmitMissionToolResultIngress),
            reason, fact.Sequence,
            JsonSerializer.Serialize(pendingAttachment, ConversationContractsJsonContext.Default.MissionHandsAttachment));
        return new(MissionHandsAccept(MissionHandsStatus.Interrupted, fact.Sequence), EventTransition(fact, interrupted));
    }

    // -- Runner progress --

    public async Task<ConversationProgressAcceptance> RecordProgressAsync(ConversationProgressInput input)
    {
        var progress = JsonSerializer.Deserialize(input.ProgressJson, ConversationContractsJsonContext.Default.ConversationProgress)
            ?? throw new InvalidOperationException("ProgressJson deserialized to null.");

        return progress.Kind == ConversationEventKind.MissionHandsRequested
            ? await CommitTransitionAsync(() => DecideProgressHandsRequestAsync(progress, input.IntakeFailureReason))
            : await CommitTransitionAsync(() => DecideProgressAsync(progress, input.ForgeReason));
    }

    /// <summary>Checks that apply to every progress fact before it may touch this conversation.</summary>
    private ConversationProgressAcceptance? RejectProgress(ConversationProgress progress)
    {
        if (State.LocalRun is not null)
            return ProgressRejected("Runner progress is not accepted for a local run.");

        // Structural backstop (Phase 53.8): a delta is live-only and must never become a stored fact.
        if (progress.Kind == ConversationEventKind.ParticipantDelta)
            return ProgressRejected("A participant delta is live-only and is never recorded.");

        if (progress.ConversationId != Address.ConversationId)
            return ProgressRejected("Progress does not match this conversation.");

        if (progress.RunId is null || progress.RunId != State.ActiveRunId)
            return ProgressRejected("Progress does not match this conversation's active run.");

        return null;
    }

    /// <summary>A Core root pause is represented as a runner progress fact, but only the Host turns it
    /// into the canonical MissionHandsRequested/AwaitingHands sequence. The runner supplies opaque
    /// continuation content; it cannot sequence, attach Bob, or dispatch a result.</summary>
    private async Task<Decision<ConversationProgressAcceptance>> DecideProgressHandsRequestAsync(
        ConversationProgress progress, string? intakeFailureReason)
    {
        if (RejectProgress(progress) is { } rejected) return Done(rejected);
        if (!IsCorrelatedMissionPause(progress))
            return Done(ProgressRejected("The mission hands request is not correlated to the current Host-dispatched generic command."));
        var input = new MissionHandsRequestInput(JsonSerializer.Serialize(progress.MissionHandsRequest,
            ConversationContractsJsonContext.Default.MissionToolRequestWire),
            ConversationBodyJson.Serialize(progress.OpaqueContinuation), ConversationBodyJson.Serialize(progress.ProducedFiles));
        if (ReplayMissionHandsRequest(input, progress.MissionHandsRequest!) is { } replay)
            return Done(PauseAcceptance(replay));
        if (intakeFailureReason is not null)
            return Done(new ConversationProgressAcceptance(ConversationProgressOutcome.InvalidMissionPause, null, intakeFailureReason));

        var decision = DecideMissionHandsRequest(input);
        if (decision.Transition is null) return Done(PauseAcceptance(decision.Result));
        if (await ProducedFilesFailureAsync(progress) is { } invalid)
            return Done(new ConversationProgressAcceptance(ConversationProgressOutcome.InvalidMissionPause, null, invalid));
        return new(PauseAcceptance(decision.Result), decision.Transition);
    }

    private bool IsCorrelatedMissionPause(ConversationProgress progress)
    {
        if (progress.MissionHandsRequest is not { } request || progress.EventId != request.ToolRequestId ||
            request.ConversationId != Address.ConversationId || request.ToolRequestId == Guid.Empty ||
            request.TurnAttemptId == Guid.Empty || string.IsNullOrWhiteSpace(request.ToolName)) return false;
        var activeStart = State.ActiveStartCommandJson is { } json
            ? JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationCommand) : null;
        var pinned = DeserializeMissionHands(State.MissionHandsLaunchJson, ConversationContractsJsonContext.Default.DurableMissionLaunch);
        return State.MissionHandsExpectedCommandId == request.TurnAttemptId && activeStart?.Launch is not null &&
            pinned is not null && DurableMissionLaunchComparison.SameLaunch(activeStart.Launch, pinned);
    }

    private static ConversationProgressAcceptance PauseAcceptance(MissionHandsGrainResult result) => result.Accepted
        ? new(ConversationProgressOutcome.Appended, JsonSerializer.Deserialize(result.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsResult)!.AcceptedSequence, null)
        : ProgressRejected("Mission hands request was rejected.");

    private async Task<string?> ProducedFilesFailureAsync(ConversationProgress progress)
    {
        var artifacts = new List<ConversationEvent>();
        await foreach (var row in eventStore.ReadAfterAsync(Address, 0, CancellationToken.None))
            if (row.Event.RunId == progress.RunId && row.Event.Kind == ConversationEventKind.Artifact && row.Event.Artifact?.Content is not null)
                artifacts.Add(row.Event);
        try
        {
            var files = progress.ProducedFiles is { } reference
                ? MissionProducedFiles.Parse(progress.RunId!.Value, await bodies.ReadAsync(Address, reference, CancellationToken.None)) : [];
            return MissionProducedFilesAdmission.Matches(files, artifacts) ? null : "Produced-file manifest does not match canonical output artifacts.";
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return "Produced-file manifest is invalid.";
        }
    }

    private async Task<Decision<ConversationProgressAcceptance>> DecideProgressAsync(ConversationProgress progress, string? forgeReason)
    {
        if (RejectProgress(progress) is { } rejected)
            return Done(rejected);

        var (planned, plannedBodies) = ProgressEvent(progress, State.LastSequence + 1, forgeReason);

        var existing = await eventStore.FindByEventIdAsync(Address, progress.EventId, CancellationToken.None);
        if (existing is not null)
        {
            var existingJson = JsonSerializer.Serialize(existing.Event, ConversationContractsJsonContext.Default.ConversationEvent);
            var plannedAtExistingSequence = JsonSerializer.Serialize(
                planned with { Sequence = existing.Event.Sequence }, ConversationContractsJsonContext.Default.ConversationEvent);
            var sameBodies = ConversationBodyJson.Serialize(existing.Bodies) == ConversationBodyJson.Serialize(plannedBodies);

            return Done(sameBodies && string.Equals(existingJson, plannedAtExistingSequence, StringComparison.Ordinal)
                ? new ConversationProgressAcceptance(ConversationProgressOutcome.AlreadyRecorded, existing.Event.Sequence, null)
                : ProgressRejected("Event ID already recorded with different content."));
        }

        var appended = new ConversationProgressAcceptance(ConversationProgressOutcome.Appended, planned.Sequence, null);
        if (progress.Artifact?.Content is { } output && await OutputLimitReasonAsync(progress.RunId!.Value, output) is { } limit)
            return Done(ProgressRejected(limit));
        return new(appended, EventTransition(planned, plannedBodies));
    }

    private async Task<string?> OutputLimitReasonAsync(Guid runId, MissionContentReference candidate)
    {
        var (_, exceedsLimit) = await ReadOutputUsageAsync(runId, candidate);
        return exceedsLimit ? ProducedOutputLimitReason : null;
    }

    private const string ProducedOutputLimitReason = "Produced files exceed the run's 32-file or 100 MiB limit.";

    private async Task<(bool AlreadyPublished, bool ExceedsLimit)> ReadOutputUsageAsync(Guid runId, MissionContentReference candidate)
    {
        var count = 1;
        var bytes = candidate.ByteLength;
        var alreadyPublished = false;
        await foreach (var row in eventStore.ReadAfterAsync(Address, 0, CancellationToken.None))
        {
            if (row.Event.RunId != runId || row.Event.Artifact?.Content is not { } content) continue;
            count++;
            bytes += content.ByteLength;
            alreadyPublished |= content.ContentId == candidate.ContentId;
        }
        return (alreadyPublished, count > MissionProducedFiles.MaxFiles || bytes > MissionContentLimits.MaxContentBytes);
    }

    // -- Live observers (Phase 54 F1): synchronous, in-memory only, so they may interleave --

    public Task SubscribeAsync(IConversationEventObserver observer)
    {
        _observers.Subscribe(observer, observer);
        return Task.CompletedTask;
    }

    public Task UnsubscribeAsync(IConversationEventObserver observer)
    {
        _observers.Unsubscribe(observer);
        return Task.CompletedTask;
    }

    /// <summary>One-way to every live observer; expired and failed observers are dropped by the
    /// manager. Synchronous, so an interleaving subscribe never changes the set mid-notify.</summary>
    private void NotifyObservers(ConversationEventBatch batch) =>
        _observers.Notify(observer => observer.OnEventsAsync(batch).Ignore());

    public Task<ConversationProgressAcceptance> PublishDeltaAsync(ConversationProgressInput input)
    {
        var progress = JsonSerializer.Deserialize(input.ProgressJson, ConversationContractsJsonContext.Default.ConversationProgress)
            ?? throw new InvalidOperationException("ProgressJson deserialized to null.");

        if (State.LocalRun is not null || progress.Kind != ConversationEventKind.ParticipantDelta
            || progress.ConversationId != Address.ConversationId
            || progress.RunId is null || progress.RunId != State.ActiveRunId)
            return Task.FromResult(new ConversationProgressAcceptance(
                ConversationProgressOutcome.Rejected, null, "Delta does not match this conversation's active run."));

        var delta = new ConversationEvent(
            progress.EventId, 1, progress.ConversationId, progress.RunId, State.LastSequence,
            progress.Kind, progress.Participant, progress.Attempt, progress.DeltaText, null, null, null, progress.OccurredAtUtc);
        NotifyObservers(new ConversationEventBatch([SerializeEvent(delta)], [null]));
        return Task.FromResult(new ConversationProgressAcceptance(
            ConversationProgressOutcome.Published, State.LastSequence, null));
    }

    public async Task<string?> ReadContentReferenceAsync(Guid contentId)
    {
        await foreach (var row in eventStore.ReadAfterAsync(Address, 0, CancellationToken.None))
        {
            if (row.Event.Kind == ConversationEventKind.Artifact && row.Event.Artifact?.Content is { } output && output.ContentId == contentId)
                return JsonSerializer.Serialize(output, ConversationContractsJsonContext.Default.MissionContentReference);
            if (row.Event.Kind != ConversationEventKind.UserMessage) continue;
            var stored = await eventStore.FindByEventIdAsync(Address, row.Event.EventId, CancellationToken.None);
            var command = stored?.AcceptedCommandJson is null ? null : JsonSerializer.Deserialize(
                stored.AcceptedCommandJson, ConversationContractsJsonContext.Default.ConversationCommand);
            if (command?.NamedInputs is not { } named) continue;
            var inputs = await ReadNamedInputsAsync(named, CancellationToken.None)
                ?? throw new ConversationBodyUnavailableException("Canonical named inputs could not be read.");
            var reference = inputs.Artifacts.Values.FirstOrDefault(item => item.ContentId == contentId);
            if (reference is not null)
                return JsonSerializer.Serialize(reference, ConversationContractsJsonContext.Default.MissionContentReference);
        }
        return null;
    }
    public Task<ConversationSnapshotResult> GetSnapshotAsync()
    {
        var snapshot = new ConversationSnapshot(
            Address.ConversationId, State.ActiveRunId, State.LastSequence, State.Status, State.UpdatedAtUtc,
            State.Purpose, State.ProjectId,
            DeserializeMissionHands(State.MissionConversationLaunchJson, ConversationContractsJsonContext.Default.DurableMissionLaunch));
        return Task.FromResult(new ConversationSnapshotResult(
            JsonSerializer.Serialize(snapshot, ConversationContractsJsonContext.Default.ConversationSnapshot)));
    }

    public async Task<ConversationEventBatch> ReadAfterAsync(long sequence)
    {
        var events = new List<string>();
        var bodyJson = new List<string?>();
        await foreach (var row in eventStore.ReadAfterAsync(Address, sequence, CancellationToken.None))
        {
            events.Add(JsonSerializer.Serialize(row.Event, ConversationContractsJsonContext.Default.ConversationEvent));
            bodyJson.Add(ConversationBodyJson.Serialize(row.Bodies));
        }

        return new ConversationEventBatch([.. events], [.. bodyJson]);
    }

    // -- Mission Conversation memory (Phase 53.3, bodies Phase 54 Task 8) ---------------------------

    private const int MissionMemoryPageSize = 200;
    private const int MissionMemoryMinimumBytes = 1024;

    /// <summary>One prior turn as stored: its latest attempt's user message body, terminal status,
    /// and last participant message body.</summary>
    private sealed record MissionMemoryTurnBodies(ConversationBodyReference? User, ConversationRunStatus? Status, ConversationBodyReference? Answer)
    {
        public int Bytes => (User?.Utf8Bytes ?? 0) + (Answer?.Utf8Bytes ?? 0);
    }

    /// <summary>One prior turn as the model sees it.</summary>
    private sealed record MissionMemoryTurn(string UserText, ConversationRunStatus? Status, string? Answer);

    /// <summary>Composes the history for a new Mission Conversation turn: the earlier turns, oldest
    /// first, as a <see cref="MissionHistory"/> body (Phase 58). The new message is not in it; it
    /// stays in <see cref="ConversationCommand.Goal"/>. The goal plus the history JSON fit the fixed
    /// <see cref="ConversationJsonLimits.MaxMissionInputBytes"/> budget (B14); the oldest turns are
    /// dropped first and a turn larger than the budget is left out. Null when the new message leaves
    /// under <see cref="MissionMemoryMinimumBytes"/>, or no earlier turn fits. Reads bodies only; the
    /// composed JSON is written to Blob at send (D10).</summary>
    private async Task<(ConversationBodyReference Reference, string Text)?> ComposeMissionInputAsync(
        ConversationCommand command, Guid turnId, CancellationToken ct)
    {
        var available = ConversationJsonLimits.MaxMissionInputBytes - command.Goal.Utf8Bytes;
        if (available < MissionMemoryMinimumBytes)
            return null;

        var turns = await ReadRecentMissionTurnsAsync(available, turnId, ct);
        var history = FitMissionHistory(turns, available);
        if (history is null)
            return null;
        var reference = ConversationBodies.Reference(
            ConversationDeterministicIds.Body(command.CommandId, ConversationBodyFields.MissionInput), Encoding.UTF8.GetBytes(history));
        return (reference, history);
    }

    /// <summary>Pages backward from the latest sequence, keeping only each turn's latest attempt,
    /// until the collected body sizes exceed the budget, then reads those bodies. Excludes
    /// <paramref name="currentTurnId"/> so a retried turn is not also its own history.</summary>
    private async Task<List<MissionMemoryTurn>> ReadRecentMissionTurnsAsync(int available, Guid currentTurnId, CancellationToken ct)
    {
        var attempts = new Dictionary<Guid, (ConversationRunStatus? Status, ConversationBodyReference? Answer)>();
        var seenTurns = new HashSet<Guid>();
        var newestFirst = new List<MissionMemoryTurnBodies>();
        long rawBytes = 0;
        var through = State.LastSequence;
        while (through > 0 && rawBytes < available)
        {
            var after = Math.Max(0, through - MissionMemoryPageSize);
            var page = await eventStore.ReadRangeAsync(Address, after, through, MissionMemoryPageSize, ct);
            for (var i = page.Length - 1; i >= 0; i--)
            {
                var turn = await FoldMissionMemoryEventAsync(page[i], attempts, seenTurns, currentTurnId, ct);
                if (turn is null || turn.Bytes > available)
                    continue; // B14: a turn larger than the whole budget is left out of memory.
                newestFirst.Add(turn);
                rawBytes += turn.Bytes;
            }
            through = after;
        }

        newestFirst.Reverse();
        return await ReadMissionTurnsAsync(newestFirst, ct);
    }

    private async Task<List<MissionMemoryTurn>> ReadMissionTurnsAsync(List<MissionMemoryTurnBodies> turns, CancellationToken ct)
    {
        var read = new List<MissionMemoryTurn>(turns.Count);
        foreach (var turn in turns)
        {
            var user = turn.User is null ? string.Empty : await bodies.ReadAsync(Address, turn.User, ct);
            var answer = turn.Answer is null ? null : await bodies.ReadAsync(Address, turn.Answer, ct);
            read.Add(new MissionMemoryTurn(user, turn.Status, answer));
        }
        return read;
    }

    /// <summary>Folds one event, read newest first, into its attempt. Returns a turn only when the
    /// event is the <c>UserMessage</c> of a turn's latest attempt, by which point every later
    /// event of that attempt has already been folded.</summary>
    private async Task<MissionMemoryTurnBodies?> FoldMissionMemoryEventAsync(ConversationEventRow row,
        Dictionary<Guid, (ConversationRunStatus? Status, ConversationBodyReference? Answer)> attempts, HashSet<Guid> seenTurns,
        Guid currentTurnId, CancellationToken ct)
    {
        var item = row.Event;
        if (item.RunId is not { } attemptId)
            return null;
        attempts.TryGetValue(attemptId, out var attempt);
        switch (item.Kind)
        {
            case ConversationEventKind.RunStatus when attempt.Status is null && item.RunStatus is { } status && ConversationState.IsTerminal(status):
                attempts[attemptId] = attempt with { Status = status };
                return null;
            case ConversationEventKind.ParticipantMessage when attempt.Answer is null && row.Bodies?.Text is { } answer:
                attempts[attemptId] = attempt with { Answer = answer };
                return null;
            case ConversationEventKind.UserMessage:
                var stored = await eventStore.FindByEventIdAsync(Address, item.EventId, ct);
                var command = stored?.AcceptedCommandJson is null ? null : JsonSerializer.Deserialize(
                    stored.AcceptedCommandJson, ConversationContractsJsonContext.Default.ConversationCommand);
                if (command?.TurnId is not { } turnId || turnId == currentTurnId || !seenTurns.Add(turnId))
                    return null;
                return new MissionMemoryTurnBodies(row.Bodies?.Text, attempt.Status, attempt.Answer);
            default:
                return null;
        }
    }

    /// <summary>Drops whole oldest turns until the history JSON fits <paramref name="available"/>
    /// bytes. Null when no turn fits.</summary>
    private static string? FitMissionHistory(IReadOnlyList<MissionMemoryTurn> turns, int available)
    {
        for (var skip = 0; skip < turns.Count; skip++)
        {
            var history = MissionHistoryJson.Serialize(new MissionHistory([.. turns.Skip(skip).SelectMany(RenderMissionTurn)]));
            if (Encoding.UTF8.GetByteCount(history) <= available)
                return history;
        }

        return null;
    }

    /// <summary>Every turn is the user's text and then one assistant message, so roles alternate:
    /// the answer when the turn completed with one, otherwise a fixed placeholder reply so the model
    /// does not assume it answered.</summary>
    private static MissionHistoryMessage[] RenderMissionTurn(MissionMemoryTurn turn) =>
    [
        new(MissionHistoryRole.User, turn.UserText),
        new(MissionHistoryRole.Assistant, turn is { Status: ConversationRunStatus.Completed, Answer: { } answer } ? answer : NoReplyText(turn.Status)),
    ];

    private static string NoReplyText(ConversationRunStatus? status) => status switch
    {
        ConversationRunStatus.Completed => "(no reply)",
        ConversationRunStatus.Failed => "(no reply: run failed)",
        ConversationRunStatus.Rejected => "(no reply: rejected)",
        _ => "(no reply: run interrupted)",
    };

    /// <summary>Terminal cancellation is a durable no-op. The caller receives the already-stored
    /// status only when both the turn and attempt are the canonical pair.</summary>
    private async Task<ConversationEvent?> ReadTerminalMissionTurnAsync(Guid turnId, Guid attemptId, CancellationToken ct)
    {
        var matched = false;
        await foreach (var row in eventStore.ReadAfterAsync(Address, 0, ct))
        {
            var item = row.Event;
            if (item.Kind != ConversationEventKind.UserMessage || item.RunId != attemptId)
                continue;
            var stored = await eventStore.FindByEventIdAsync(Address, item.EventId, ct);
            var command = stored?.AcceptedCommandJson is null ? null : JsonSerializer.Deserialize(
                stored.AcceptedCommandJson, ConversationContractsJsonContext.Default.ConversationCommand);
            if (command?.TurnId == turnId)
            {
                matched = true;
                break;
            }
        }
        if (!matched) return null;
        var latest = await eventStore.ReadLatestForRunAsync(Address, attemptId, ct);
        return latest is { RunStatus: { } status } && ConversationState.IsTerminal(status) ? latest : null;
    }

    // -- The commit protocol (Phase 54, D6–D11) --

    /// <summary>What one decision produced: a final answer with nothing to commit, or the answer a
    /// transition earns once it is confirmed.</summary>
    private readonly record struct Decision<T>(T Result, ConversationTransition? Transition);

    private static Decision<T> Done<T>(T result) => new(result, null);

    /// <summary>
    /// Decides against the confirmed state, validates, raises the transition as a conditional event
    /// and, once confirmed, publishes its events and drains the outbox. A conditional event that
    /// loses (the stored version moved — another writer, or an ambiguous commit that actually landed)
    /// is re-decided once against the freshly read state, where the receipt row decides "already
    /// accepted"; a second loss throws so the caller's message is redelivered.
    /// </summary>
    private async Task<T> CommitTransitionAsync<T>(Func<Task<Decision<T>>> decide)
    {
        for (var attempt = 1; ; attempt++)
        {
            var decision = await decide();
            if (decision.Transition is not { } transition)
            {
                await DrainOutboxAsync(unregisterWhenEmpty: false);
                return decision.Result;
            }

            await ValidateTransitionAsync(transition);

            // Registered BEFORE the raise: once durable state says a command is owed, a reminder
            // already exists to retry it even if this activation never sends it itself.
            if (transition.Facts.Any(fact => fact is DispatchOwed))
                await this.RegisterOrUpdateReminder(OutboxReminderName, OutboxReminderDueTime, OutboxReminderPeriod);
            if (transition.Facts.Any(fact => fact is LocalRunStarted))
                await this.RegisterOrUpdateReminder(LocalRunReminderName, LocalRunReminderPeriod, LocalRunReminderPeriod);

            if (await RaiseConditionalEvent(transition))
            {
                PublishConfirmed(transition);
                await DrainOutboxAsync(unregisterWhenEmpty: false);
                return decision.Result;
            }

            if (attempt == 2)
                throw new InvalidOperationException(
                    $"Conversation '{Address}' lost two consecutive conditional commits; retry the message.");
        }
    }

    /// <summary>
    /// The containment for writes Orleans would otherwise retry forever (D7, D13): every event id is
    /// unrecorded, every string fits its Table property, and the next state fits its row. A failure
    /// here throws at the grain boundary, before anything reaches storage. Command paths reject a
    /// client-caused violation as a typed outcome during their decision, so on a command path this
    /// is only a backstop; on the runner-progress path the throw is the rejection (dead-letter).
    /// </summary>
    private async Task ValidateTransitionAsync(ConversationTransition transition)
    {
        foreach (var item in transition.Events)
        {
            var byteCount = Encoding.UTF8.GetByteCount(item.EventJson);
            var @event = DeserializeEvent(item.EventJson);
            if (byteCount > ConversationJsonLimits.MaxInlineEventJsonBytes)
                throw new InvalidOperationException(
                    $"ConversationEvent {@event.EventId} serializes to {byteCount} bytes, exceeding the " +
                    $"{ConversationJsonLimits.MaxInlineEventJsonBytes}-byte inline limit.");
            if (item.AcceptedCommandJson is { } commandJson &&
                Encoding.UTF8.GetByteCount(commandJson) > ConversationJsonLimits.MaxStartCommandJsonBytes)
                throw new InvalidOperationException(
                    $"The command accepted with event {@event.EventId} exceeds the {ConversationJsonLimits.MaxStartCommandJsonBytes}-byte limit.");
            ConversationJsonLimits.ValidateLocalRunFactReceipt(item.LocalRunFactReceiptJson, @event.EventId);
            if (await eventStore.FindByEventIdAsync(Address, @event.EventId, CancellationToken.None) is not null)
                throw new InvalidOperationException(
                    $"Event {@event.EventId} was already recorded with different content — refusing to " +
                    "silently accept a mismatched retry.");
        }

        var stateBytes = ConversationStateCodec.Serialize(ConversationStateCodec.NextState(State, [transition])).Length;
        if (stateBytes > ConversationJsonLimits.MaxStateJsonBytes)
            throw new InvalidOperationException(
                $"Conversation '{Address}' state would be {stateBytes} bytes, exceeding the " +
                $"{ConversationJsonLimits.MaxStateJsonBytes}-byte limit.");
    }

    /// <summary>Only a confirmed transition's own events are published (D11); an ambiguous commit
    /// publishes nothing, and a subscriber catches up from the Table.</summary>
    private void PublishConfirmed(ConversationTransition transition)
    {
        if (transition.Events.Length == 0)
            return;

        NotifyObservers(new ConversationEventBatch(
            [.. transition.Events.Select(item => item.EventJson)],
            [.. transition.Events.Select(item => item.BodiesJson)]));
    }

    /// <summary>
    /// Sends every owed mission command (a resend is safe: the queue dedupes on <c>MessageId</c> =
    /// <c>CommandId</c>), recording each as sent. A send failure propagates — the command stays owed
    /// and the reminder retries it. A lost <see cref="DispatchSent"/> commit stops the drain; the
    /// freshly read state and the reminder handle whatever remains.
    /// </summary>
    private async Task DrainOutboxAsync(bool unregisterWhenEmpty)
    {
        var sentAny = false;
        foreach (var owed in State.OwedDispatches.ToArray())
        {
            var command = JsonSerializer.Deserialize(owed.CommandJson, ConversationContractsJsonContext.Default.ConversationCommand)
                ?? throw new InvalidOperationException("Owed command JSON deserialized to null.");

            // Host-composed memory is written from committed state just before the send, so every
            // writer stores identical content under the command's reference (Phase 54 Task 8).
            if (owed.MissionInputText is { } missionInput)
                await bodies.WriteAsync(Address, command.MissionInput
                    ?? throw new InvalidOperationException("Owed command has memory text but no reference."), missionInput, CancellationToken.None);

            // Every command is stamped with the conversation's owner at dispatch, so forge-runner
            // settles each run segment to that member (Phase 52.1). The owed JSON is unchanged.
            await dispatcher.SendAsync(Address, command with { MemberId = Address.MemberId }, CancellationToken.None);
            sentAny = true;

            if (!await RaiseConditionalEvent(new ConversationTransition([], [new DispatchSent(owed.CommandId)], null)))
                return;
        }

        if ((sentAny || unregisterWhenEmpty) && State.OwedDispatches.Count == 0)
            await UnregisterOutboxReminderAsync();
    }

    private async Task UnregisterOutboxReminderAsync()
    {
        var reminder = await this.GetReminder(OutboxReminderName);
        if (reminder is not null)
            await this.UnregisterReminder(reminder);
    }

    private Decision<ConversationCommandOutcomeResult> PlanRunStart(ConversationCommand command, params ConversationFact[] leadingFacts) =>
        PlanRunStart(command, null, leadingFacts);

    private Decision<ConversationCommandOutcomeResult> PlanRunStart(
        ConversationCommand command, string? missionInputText, ConversationFact[] leadingFacts)
    {
        var commandJson = JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand);
        var started = new RunStarted(commandJson, command.Launch?.Package is null ? null : command.CommandId);
        return PlanRunStartTransition(command, commandJson, ConversationRunStatus.Queued, DateTimeOffset.UtcNow,
            [.. leadingFacts, started, new DispatchOwed(command.CommandId, commandJson, missionInputText)]);
    }

    /// <summary>Plans a new run: the <c>UserMessage</c> (its event id is the command id, its body
    /// is the goal, and its receipt carries the accepted command) and the paired
    /// run status at the next two sequences, the retained start command, and either the local
    /// run marker or the owed StartMission send with any composed memory in one transition.
    /// The goal is a stored body, so only the command's own fixed bound is checked here.</summary>
    private Decision<ConversationCommandOutcomeResult> PlanRunStartTransition(
        ConversationCommand command, string commandJson, ConversationRunStatus status, DateTimeOffset now,
        ConversationFact[] facts, DateTimeOffset? expiresAt = null)
    {
        var byteCount = Encoding.UTF8.GetByteCount(commandJson);
        if (byteCount > ConversationJsonLimits.MaxStartCommandJsonBytes)
            return CommandOutcome(ConversationCommandOutcome.Invalid,
                $"Start command JSON ({byteCount} bytes) exceeds the {ConversationJsonLimits.MaxStartCommandJsonBytes}-byte limit.");

        var userMessage = new ConversationEvent(
            command.CommandId, 1, Address.ConversationId, command.RunId, State.LastSequence + 1,
            ConversationEventKind.UserMessage, ConversationParticipant.User, null, null, null, null, null, now);
        var runStatus = new ConversationEvent(
            Guid.NewGuid(), 1, Address.ConversationId, command.RunId, userMessage.Sequence + 1,
            ConversationEventKind.RunStatus, ConversationParticipant.Forge, null, null, null, null, status, now);
        var transition = new ConversationTransition(
            [new ConversationTransitionEvent(SerializeEvent(userMessage), commandJson,
                ConversationBodyJson.Serialize(new ConversationEventBodies(Text: command.Goal))), ToTransitionEvent(runStatus)],
            facts, now);

        return new(new ConversationCommandOutcomeResult(ConversationCommandOutcome.Accepted,
                new ConversationCommandAcceptance(Address.ConversationId, command.RunId, runStatus.Sequence,
                    status, command.TurnId, expiresAt), null),
            transition);
    }

    /// <summary>The stored event a progress fact becomes, with its body slots: every body field is
    /// left empty in the event and named in the slots. <paramref name="forgeReason"/> is Host-authored
    /// fixed text, which stays inline.</summary>
    private static (ConversationEvent Event, ConversationEventBodies Bodies) ProgressEvent(
        ConversationProgress progress, long sequence, string? forgeReason = null)
    {
        var @event = new ConversationEvent(
            progress.EventId, 1, progress.ConversationId, progress.RunId, sequence,
            progress.Kind, progress.Participant, progress.Attempt, null, forgeReason,
            progress.Artifact, progress.RunStatus,
            progress.OccurredAtUtc, MissionHandsRequest: progress.MissionHandsRequest is { } hands ? ClientRequest(hands) : null);
        return (@event, new ConversationEventBodies(progress.Text, progress.Reason, progress.MissionHandsRequest?.Arguments));
    }

    /// <summary>The client-facing request with its arguments left for hydration.</summary>
    private static MissionToolRequest ClientRequest(MissionToolRequestWire wire) => new(
        wire.ToolRequestId, wire.ConversationId, wire.TurnAttemptId, wire.MissionLocation, wire.AgentLocation,
        wire.ProviderToolCallId, wire.ToolName, NoArguments);

    /// <summary>The placeholder a stored event holds where its arguments body belongs.</summary>
    private static readonly JsonElement NoArguments = JsonSerializer.Deserialize("null", ConversationContractsJsonContext.Default.JsonElement);

    private static ConversationBodyReference BodyRef(string? json) =>
        ConversationBodyJson.Reference(json) ?? throw new InvalidOperationException("A required body reference is missing.");

    private static ConversationTransition EventTransition(ConversationEvent @event, params ConversationFact[] facts) =>
        new([ToTransitionEvent(@event)], facts, @event.OccurredAtUtc);

    private static ConversationTransition EventTransition(ConversationEvent @event, ConversationEventBodies bodies, params ConversationFact[] facts) =>
        new([ToTransitionEvent(@event, bodies)], facts, @event.OccurredAtUtc);

    private static ConversationTransitionEvent ToTransitionEvent(ConversationEvent @event, ConversationEventBodies? bodies = null) =>
        new(SerializeEvent(@event), null, ConversationBodyJson.Serialize(bodies));

    private static DispatchOwed Owed(ConversationCommand command) =>
        new(command.CommandId, JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand));

    private static Decision<ConversationCommandOutcomeResult> CommandOutcome(ConversationCommandOutcome outcome, string? reason) =>
        Done(new ConversationCommandOutcomeResult(outcome, null, reason));

    private static ConversationProgressAcceptance ProgressRejected(string reason) =>
        new(ConversationProgressOutcome.Rejected, null, reason);

    private static string SerializeEvent(ConversationEvent @event) =>
        JsonSerializer.Serialize(@event, ConversationContractsJsonContext.Default.ConversationEvent);

    private static ConversationEvent DeserializeEvent(string json) =>
        JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)
        ?? throw new InvalidOperationException("Transition EventJson deserialized to null.");

    // -- Journaled-grain plumbing: the pure fold and the CustomStorage adapter (D2, D4) --

    protected override void TransitionState(ConversationState state, ConversationTransition @event) => state.Apply(@event);

    async Task<KeyValuePair<int, ConversationState>> ICustomStorageInterface<ConversationState, ConversationTransition>.ReadStateFromStorage()
    {
        var stored = await eventStore.ReadStateAsync(Address, CancellationToken.None);
        _stateToken = stored.Token;
        return new(stored.Version, stored.State);
    }

    /// <summary>One entity-group transaction per batch. False means the stored version moved; Orleans
    /// then re-reads and drops the conditional event. Any other failure is logged and rethrown —
    /// Orleans retries it with backoff (D9); pre-validation keeps permanent failures from reaching here.</summary>
    async Task<bool> ICustomStorageInterface<ConversationState, ConversationTransition>.ApplyUpdatesToStorage(
        IReadOnlyList<ConversationTransition> updates, int expectedVersion)
    {
        if ((_stateToken?.Version ?? 0) != expectedVersion)
            return false;

        try
        {
            var token = await eventStore.CommitAsync(Address, _stateToken, State, updates, CancellationToken.None);
            if (token is null)
                return false;

            _stateToken = token;
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Conversation {Address} failed to commit {Count} transition(s) at version {Version}.",
                Address, updates.Count, expectedVersion);
            throw;
        }
    }

    private bool Exists => State.Purpose == ConversationPurpose.MissionConversation && State.ProjectId is not null;

    public Task<bool> IsHostedRunEligibleAsync() =>
        Task.FromResult(Exists && State.LastSequence > 0 && State.LocalRun is null);

    private static bool ValidMissionHandsLaunch(DurableMissionLaunch launch)
    {
        if (launch.MissionVersionId == Guid.Empty || launch.VersionNumber <= 0 ||
            string.IsNullOrWhiteSpace(launch.Definition) || launch.Definition.Length > 256 * 1024 || !Enum.IsDefined(launch.Profile))
            return false;
        var expected = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(launch.Definition))).ToLowerInvariant();
        return string.Equals(expected, launch.DefinitionHash, StringComparison.Ordinal) &&
            // Schema-4 pre-generic launches remain attachable for historic read/reconnect. Any
            // package-bearing attachment is independently parsed before Host persists it.
            (launch.Package is null || DurableMissionPackageAdmission.TryValidate(launch, out _));
    }

    private MissionHandsGrainResult MissionHandsAccept(MissionHandsStatus status, long? sequence) => new(
        JsonSerializer.Serialize(new MissionHandsResult(status, sequence), ConversationContractsJsonContext.Default.MissionHandsResult), true);

    private MissionHandsGrainResult MissionHandsReject(string reason) => new(
        JsonSerializer.Serialize(new MissionHandsResult(MissionHandsStatus.AwaitingHands, null, reason),
            ConversationContractsJsonContext.Default.MissionHandsResult), false);

    /// <summary>A work item whose request arguments the query adapter hydrates from <see cref="MissionHandsGrainResult.ArgumentsBodyJson"/>.</summary>
    private MissionHandsGrainResult MissionHandsWork(MissionHandsStatus status, MissionHandsAttachment attachment,
        MissionToolRequestWire? request, long sequence, string? reason = null) => new(
        JsonSerializer.Serialize(new MissionHandsWorkItem(status, attachment, request is null ? null : ClientRequest(request), sequence, reason),
            ConversationContractsJsonContext.Default.MissionHandsWorkItem), true, ConversationBodyJson.Serialize(request?.Arguments));

    /// <summary>A claim acknowledgement (B13): status and, only for the winning claim, the request id.</summary>
    private static MissionHandsGrainResult ClaimResult(MissionHandsStatus status, Guid? toolRequestId) => new(
        JsonSerializer.Serialize(new ClaimMissionHandsWorkResponse(status, null, toolRequestId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkResponse), true);

    private static MissionHandsGrainResult ClaimReject(string reason) => new(
        JsonSerializer.Serialize(new ClaimMissionHandsWorkResponse(MissionHandsStatus.AwaitingHands, reason, null),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkResponse), false);

    private MissionHandsGrainResult MissionHandsWorkReject(string reason) => new(
        JsonSerializer.Serialize(new MissionHandsWorkItem(MissionHandsStatus.AwaitingHands, null, null, null, reason),
            ConversationContractsJsonContext.Default.MissionHandsWorkItem), false);

    private static T? DeserializeMissionHands<T>(string? json,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize(json, type);
}
