using System.Text.Json;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;

namespace ForgeMission.ConversationHost.Grains;

public sealed partial class ConversationGrain
{
    private const string LocalRunReminderName = "local-run-lease";
    private const string OperatorCancellationReason = "Cancelled by operator.";
    private const string LocalRunExpiryReason = "Local run lease expired.";
    private static readonly TimeSpan LocalRunLeaseDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LocalRunReminderPeriod = TimeSpan.FromMinutes(1);

    public Task<ConversationCommandOutcomeResult> StartLocalMissionTurnAsync(MissionConversationTurnInput input) =>
        CommitTransitionAsync(() => DecideLocalMissionTurnAsync(input));

    public Task<LocalRunLeaseResult> RenewLocalRunAsync(LocalRunRenewalInput input) =>
        CommitTransitionAsync(() => Task.FromResult(DecideLocalRunRenewal(input)));

    private async Task<Decision<ConversationCommandOutcomeResult>> DecideLocalMissionTurnAsync(MissionConversationTurnInput input)
    {
        if (!Exists)
            return CommandOutcome(ConversationCommandOutcome.NotFound, "Conversation not found.");
        if (State.LocalRun is null && State.LastSequence != 0)
            return CommandOutcome(ConversationCommandOutcome.Conflict, "Local execution requires a new conversation.");

        var text = ConversationBodyJson.Reference(input.TextBodyJson);
        var named = ConversationBodyJson.Reference(input.InputsBodyJson);
        var workspace = ConversationBodyJson.Reference(input.WorkspaceBodyJson);
        var (invalid, launch, package, turnId) = DecideMissionTurnIdentity(input, text, named, workspace);
        if (invalid is { } rejection)
            return rejection;
        if (launch!.Profile != MissionHandsProfile.NoHands ||
            (package!.ProviderProfileNames.Count > 0 && !DurableMissionPackageAdmission.UsesClientInference(launch)))
            return CommandOutcome(ConversationCommandOutcome.Invalid,
                "Local execution requires NoHands and a pinned subscription CLI for reachable LLM steps.");

        var goal = text ?? named!;
        var goalId = ConversationDeterministicIds.Body(input.CommandId,
            text is null ? ConversationBodyFields.MissionInputs : ConversationBodyFields.Text);
        if (State.LocalRun is { } local)
            return await ResolveLocalMissionTurnReceiptAsync(local, input.CommandId, turnId, launch, goal, goalId);
        var (verified, rejected) = await AdmitTurnInputsAsync(input.CommandId, goal, named, CancellationToken.None);
        if (rejected is { } bodyRejection)
            return bodyRejection;
        var admission = await AdmitNamedInputsAsync(input.CommandId, verified!, named, package, CancellationToken.None);
        if (admission.Outcome != ConversationCommandOutcome.Accepted)
            return CommandOutcome(admission.Outcome, admission.Reason);
        var command = new ConversationCommand(input.CommandId, Address.ConversationId,
            ConversationDeterministicIds.MissionTurnAttempt(input.CommandId), ConversationCommandKind.StartMission,
            "Durable", goal, [], null, Launch: launch, TurnId: turnId, NamedInputs: admission.Reference);
        return PlanLocalRunStart(command);
    }

    private Decision<ConversationCommandOutcomeResult> PlanLocalRunStart(ConversationCommand command)
    {
        var commandJson = JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand);
        var now = timeProvider.GetUtcNow();
        var expiresAt = now + LocalRunLeaseDuration;
        return PlanRunStartTransition(command, commandJson, ConversationRunStatus.Running, now,
            [new RunStarted(commandJson, null), new LocalRunStarted(command.CommandId, expiresAt)], expiresAt);
    }

    private async Task<Decision<ConversationCommandOutcomeResult>> ResolveLocalMissionTurnReceiptAsync(
        LocalRunCheckpoint local, Guid commandId, Guid turnId, DurableMissionLaunch launch,
        ConversationBodyReference goal, Guid goalId)
    {
        if (local.StartCommandId != commandId)
            return CommandOutcome(ConversationCommandOutcome.Conflict, "This conversation already has a local run.");

        var receipt = await eventStore.FindByEventIdAsync(Address, commandId, CancellationToken.None);
        var accepted = DeserializeMissionHands(receipt?.AcceptedCommandJson,
            ConversationContractsJsonContext.Default.ConversationCommand);
        if (receipt is not { Event.Kind: ConversationEventKind.UserMessage } ||
            accepted is not { Kind: ConversationCommandKind.StartMission, Workspace: null } ||
            receipt.Event.EventId != commandId || receipt.Event.RunId != accepted.RunId ||
            receipt.Event.ConversationId != Address.ConversationId || goal.BodyId != goalId ||
            !ConversationBodies.Same(accepted.Goal, goal) || !SameMissionTurnIdentity(accepted, commandId, turnId, launch))
            return CommandOutcome(ConversationCommandOutcome.Conflict, "The command id was already used differently.");

        return Done(new ConversationCommandOutcomeResult(ConversationCommandOutcome.Accepted,
            new ConversationCommandAcceptance(Address.ConversationId, accepted.RunId, receipt.Event.Sequence + 1,
                ConversationRunStatus.Running, accepted.TurnId, local.InitialExpiresAtUtc), null));
    }

    private Decision<LocalRunLeaseResult> DecideLocalRunRenewal(LocalRunRenewalInput input)
    {
        if (input.RunId == Guid.Empty || input.RenewalNumber <= 0)
            return Done(new LocalRunLeaseResult(ConversationCommandOutcome.Invalid, null, "A run ID and positive renewal number are required."));
        if (!Exists)
            return Done(new LocalRunLeaseResult(ConversationCommandOutcome.NotFound, null, "Conversation not found."));
        if (State.LocalRun is not { } local || input.RunId != ConversationDeterministicIds.MissionTurnAttempt(local.StartCommandId))
            return Done(new LocalRunLeaseResult(ConversationCommandOutcome.Conflict, null, "The renewal does not match the accepted local run."));
        if (input.RenewalNumber == local.RenewalNumber)
            return Done(new LocalRunLeaseResult(ConversationCommandOutcome.Accepted, local.ExpiresAtUtc));

        var now = timeProvider.GetUtcNow();
        if (State.ActiveRunId != input.RunId || now >= local.ExpiresAtUtc)
            return Done(new LocalRunLeaseResult(ConversationCommandOutcome.Conflict, null, "The local run lease is no longer active."));
        if (input.RenewalNumber - 1 != local.RenewalNumber)
            return Done(new LocalRunLeaseResult(ConversationCommandOutcome.Conflict, null, "The renewal number is out of order."));

        var expiry = now + LocalRunLeaseDuration;
        return new(new LocalRunLeaseResult(ConversationCommandOutcome.Accepted, expiry),
            new ConversationTransition([], [new LocalRunRenewed(input.RenewalNumber, expiry)], null));
    }

    private async Task ProcessLocalRunReminderAsync()
    {
        await CommitTransitionAsync(() => Task.FromResult(DecideLocalRunExpiry()));
        await FinishInactiveLocalRunAsync();
    }

    private Decision<bool> DecideLocalRunExpiry()
    {
        var now = timeProvider.GetUtcNow();
        if (State.LocalRun is not { } local || State.ActiveRunId is not { } runId || now < local.ExpiresAtUtc)
            return Done(false);
        return new(true, EventTransition(PlanRunInterruption(Guid.NewGuid(), runId, LocalRunExpiryReason, now)));
    }

    private async Task UnregisterInactiveLocalRunReminderAsync()
    {
        if ((State.LocalRun is null || State.ActiveRunId is null) && State.LocalRun?.Pending is null &&
            await this.GetReminder(LocalRunReminderName) is { } reminder)
            await this.UnregisterReminder(reminder);
    }

    private static bool MatchesLocalRunTurn(LocalRunCheckpoint local, MissionConversationCancelInput input) =>
        input.TurnId == ConversationDeterministicIds.MissionTurn(local.StartCommandId) &&
        input.TurnAttemptId == ConversationDeterministicIds.MissionTurnAttempt(local.StartCommandId);

    private Decision<ConversationCommandOutcomeResult> ReplayCancellation(MissionConversationCancelInput input, ConversationEvent existing)
    {
        var local = State.LocalRun is not null;
        if (local && (existing.EventId != input.CommandId || existing.ConversationId != Address.ConversationId ||
            existing.RunId != input.TurnAttemptId || existing.Kind != ConversationEventKind.RunStatus ||
            existing.Participant != ConversationParticipant.Forge || existing.RunStatus != ConversationRunStatus.Interrupted ||
            existing.Reason != OperatorCancellationReason))
            return CommandOutcome(ConversationCommandOutcome.Conflict, "The command id was already used differently.");

        return Done(new ConversationCommandOutcomeResult(ConversationCommandOutcome.Accepted,
            new ConversationCommandAcceptance(Address.ConversationId, input.TurnAttemptId, existing.Sequence,
                existing.RunStatus ?? State.Status, local ? input.TurnId : null), null));
    }

    private ConversationEvent PlanRunInterruption(Guid eventId, Guid runId, string reason, DateTimeOffset now) =>
        new(eventId, 1, Address.ConversationId, runId, State.LastSequence + 1, ConversationEventKind.RunStatus,
            ConversationParticipant.Forge, null, null, reason, null, ConversationRunStatus.Interrupted, now);
}
