using System.Text;
using System.Text.Json;
using ForgeMission.ConversationHost.Api;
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
/// to the subscribed <see cref="IConversationEventObserver"/>s (D11, Phase 54 F1).
///
/// Observers are one per Host process per conversation, held in memory only with a 2-minute lease
/// (F2): a reactivation elsewhere starts empty and each Host's 30 s resubscribe restores it. Every
/// notification is one-way, so a dead or slow Host never blocks a commit.
/// </summary>
[LogConsistencyProvider(ProviderName = LogConsistencyProviderName)]
public sealed partial class ConversationGrain(
    IConversationEventStore eventStore,
    IConversationBodyStore bodies,
    ILogger<ConversationGrain> logger,
    TimeProvider timeProvider)
    : JournaledGrain<ConversationState, ConversationTransition>, IConversationGrain, IRemindable,
      ICustomStorageInterface<ConversationState, ConversationTransition>
{
    /// <summary>The CustomStorage log-consistency provider name the composition root registers.</summary>
    public const string LogConsistencyProviderName = "conversation-state";

    /// <summary>F2: an observer a Host stops renewing is dropped after this long.</summary>
    private static readonly TimeSpan ObserverLease = TimeSpan.FromMinutes(2);

    // In memory, per activation (F1): each Host's resubscribe restores it after a reactivation.
    private readonly ObserverManager<IConversationEventObserver> _observers = new(ObserverLease, logger);

    // The s-state row version and ETag this activation last read or wrote — the concurrency proof
    // the adapter commits against. Per activation, because the store is a shared singleton.
    private StoredStateToken? _stateToken;

    private ConversationAddress Address => ConversationAddress.Parse(this.GetPrimaryKeyString());

    public Task ReceiveReminder(string reminderName, TickStatus status) =>
        reminderName == LocalRunReminderName ? ProcessLocalRunReminderAsync() : Task.CompletedTask;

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
            var pinned = Deserialize(State.MissionConversationLaunchJson,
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

    private (Decision<ConversationCommandOutcomeResult>? Rejection, DurableMissionLaunch? Launch,
        ValidatedDurableMissionPackage? Package, Guid TurnId) DecideMissionTurnIdentity(
        MissionConversationTurnInput input, ConversationBodyReference? text,
        ConversationBodyReference? named, ConversationBodyReference? workspace)
    {
        if (input.CommandId == Guid.Empty || workspace is not null || (text is null) == (named is null))
            return (CommandOutcome(ConversationCommandOutcome.Invalid,
                "A turn requires exactly one text or named-input body and no workspace."), null, null, Guid.Empty);
        var launch = Deserialize(State.MissionConversationLaunchJson,
            ConversationContractsJsonContext.Default.DurableMissionLaunch);
        if (!DurableMissionPackageAdmission.TryValidate(launch, out var package, out var reason))
            return (CommandOutcome(ConversationCommandOutcome.Conflict,
                reason ?? "The pinned launch is invalid."), null, null, Guid.Empty);
        return (null, launch, package, ConversationDeterministicIds.MissionTurn(input.CommandId));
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

    public Task<ConversationSnapshotResult> GetSnapshotAsync()
    {
        var snapshot = new ConversationSnapshot(
            Address.ConversationId, State.ActiveRunId, State.LastSequence, State.Status, State.UpdatedAtUtc,
            State.Purpose, State.ProjectId,
            Deserialize(State.MissionConversationLaunchJson, ConversationContractsJsonContext.Default.DurableMissionLaunch));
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
    /// and, once confirmed, publishes its events. A conditional event that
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
                return decision.Result;

            await ValidateTransitionAsync(transition);

            // Register before admission so a confirmed local run always has a lease reminder.
            if (transition.Facts.Any(fact => fact is LocalRunStarted))
                await this.RegisterOrUpdateReminder(LocalRunReminderName, LocalRunReminderPeriod, LocalRunReminderPeriod);

            if (await RaiseConditionalEvent(transition))
            {
                PublishConfirmed(transition);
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
    /// is only a backstop.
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

    /// <summary>Plans a new run: the <c>UserMessage</c> (its event id is the command id, its body
    /// is the goal, and its receipt carries the accepted command) and the paired
    /// run status at the next two sequences, the retained start command, and the local run marker
    /// in one transition.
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

    private static ConversationTransition EventTransition(ConversationEvent @event) =>
        new([ToTransitionEvent(@event)], [], @event.OccurredAtUtc);

    private static ConversationTransitionEvent ToTransitionEvent(ConversationEvent @event, ConversationEventBodies? bodies = null) =>
        new(SerializeEvent(@event), null, ConversationBodyJson.Serialize(bodies));

    private static Decision<ConversationCommandOutcomeResult> CommandOutcome(ConversationCommandOutcome outcome, string? reason) =>
        Done(new ConversationCommandOutcomeResult(outcome, null, reason));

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

    private static T? Deserialize<T>(string? json,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize(json, type);
}
