using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;

namespace ForgeMission.ConversationHost.Tests;

[Collection("Azurite")]
public sealed class ConversationLocalRunTests(AzuriteFixture fixture)
{
    private const string ReminderName = "local-run-lease";
    private static readonly ConversationContractsJsonContext Json = ConversationContractsJsonContext.Default;
    private static readonly MissionModelSelection Subscription = new("claude-cli", "claude-opus-5-5");

    [Fact]
    public async Task StartLocalTurn_RecordsRunningAndRejectsRunnerProgressWithoutDispatch()
    {
        var clock = new LocalRunClock();
        await using var host = await fixture.StartHostAsync(timeProvider: clock);
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var input = await PrepareTurnAsync(grain, address);

        var accepted = await StartAsync(grain, input);
        var events = await ReadEventsAsync(grain);
        var runId = ConversationDeterministicIds.MissionTurnAttempt(input.CommandId);

        Assert.Equal(address.ConversationId, accepted.ConversationId);
        Assert.Equal(runId, accepted.RunId);
        Assert.Equal(ConversationDeterministicIds.MissionTurn(input.CommandId), accepted.TurnId);
        Assert.Equal(ConversationRunStatus.Running, accepted.Status);
        Assert.Equal(2, accepted.AcceptedSequence);
        Assert.Equal(clock.GetUtcNow().AddMinutes(5), accepted.ExpiresAtUtc);
        Assert.Equal([ConversationEventKind.UserMessage, ConversationEventKind.RunStatus], events.Select(e => e.Kind));
        Assert.Equal(input.CommandId, events[0].EventId);
        Assert.Equal(ConversationRunStatus.Running, events[1].RunStatus);
        var state = (await host.EventStore.ReadStateAsync(address, default)).State;
        Assert.Empty(state.OwedDispatches);
        Assert.Null(state.MissionHandsExpectedCommandId);
        Assert.Empty(host.Dispatcher.Sent);
        Assert.NotNull(await ReadReminderAsync(host, grain));

        var progress = new ConversationProgress(Guid.NewGuid(), address.ConversationId, runId,
            ConversationEventKind.RunStatus, ConversationParticipant.Forge, null, null, null, null,
            null, null, null, ConversationRunStatus.Completed, clock.GetUtcNow());
        Assert.Equal(ConversationProgressOutcome.Rejected, (await grain.RecordProgressAsync(ProgressInput(progress))).Outcome);
        var delta = progress with { Kind = ConversationEventKind.ParticipantDelta, RunStatus = null, DeltaText = "runner text" };
        Assert.Equal(ConversationProgressOutcome.Rejected, (await grain.PublishDeltaAsync(ProgressInput(delta))).Outcome);
        Assert.Equal(events, await ReadEventsAsync(grain));
    }

    [Fact]
    public async Task LocalStartReplay_RequiresTheOriginalInputShapeAndNeverEntersTheHostedPath()
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var input = await PrepareTurnAsync(grain, address);
        var accepted = await StartAsync(grain, input);
        Assert.Equal(accepted, await StartAsync(grain, input));

        var mutated = ConversationBodies.Create(input.CommandId, ConversationBodyFields.Text, "edited goal");
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.StartLocalMissionTurnAsync(
            input with { TextBodyJson = ConversationBodyJson.Serialize(mutated.Reference) })).Outcome);

        var stored = await host.EventStore.FindByEventIdAsync(address, input.CommandId, default);
        Assert.NotNull(stored?.AcceptedCommandJson);
        var command = JsonSerializer.Deserialize(stored.AcceptedCommandJson, Json.ConversationCommand);
        Assert.NotNull(command?.NamedInputs);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.StartLocalMissionTurnAsync(
            input with { TextBodyJson = null, InputsBodyJson = ConversationBodyJson.Serialize(command.NamedInputs) })).Outcome);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.AcceptMissionConversationTurnAsync(input)).Outcome);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.StartLocalMissionTurnAsync(
            await TextInputAsync(address))).Outcome);
        Assert.Equal(2, (await ReadEventsAsync(grain)).Length);
        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task LocalStartRejectsAHostedStartReceipt()
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var input = await PrepareTurnAsync(grain, address);

        var hosted = await grain.AcceptMissionConversationTurnAsync(input);
        Assert.Equal(ConversationRunStatus.Queued, hosted.Acceptance?.Status);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.StartLocalMissionTurnAsync(input)).Outcome);
        Assert.Single(host.Dispatcher.Sent);
        Assert.Null((await host.EventStore.ReadStateAsync(address, default)).State.LocalRun);
    }

    [Theory]
    [InlineData(MissionHandsProfile.NoHands, null, null)]
    [InlineData(MissionHandsProfile.NoHands, "openai", "gpt-6-luna")]
    [InlineData(MissionHandsProfile.ProjectWorkspace, null, null)]
    public async Task LocalStartRejectsUnpinnedLlmCloudPinOrHandsLaunch(MissionHandsProfile profile, string? provider, string? model)
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var launch = TestLaunches.Launch(profile, provider is null ? null : new(provider, model!));
        var input = await PrepareTurnAsync(grain, address, launch);

        var result = await grain.StartLocalMissionTurnAsync(input);
        Assert.Equal(ConversationCommandOutcome.Invalid, result.Outcome);
        Assert.Empty(await ReadEventsAsync(grain));
        Assert.Null(await ReadReminderAsync(host, grain));
        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task LocalStartAdmitsNamedInputsWithoutASubscriptionWhenNoLlmIsReachable()
    {
        const string expert = """
            ---
            name: Researcher
            kind: exec
            command: echo
            inputKeys: [{task: string}]
            outputKeys: [{echoed: string}]
            input: task
            output: answer
            ---
            Echo the task.
            """;
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var launch = TestLaunches.Launch(MissionHandsProfile.NoHands, expertMarkdown: expert);
        Assert.True(DurableMissionPackageAdmission.TryValidate(launch, out var reason), reason);
        await TestRuns.CreateAsync(grain, launch);
        var commandId = Guid.NewGuid();
        var named = new MissionNamedInputs(new() { ["task"] = "hello" }, []);
        var body = ConversationBodies.Create(commandId, ConversationBodyFields.MissionInputs,
            JsonSerializer.Serialize(named, Json.MissionNamedInputs));
        await fixture.StoreAsync(address, body);
        var input = new MissionConversationTurnInput(commandId, null, ConversationBodyJson.Serialize(body.Reference));

        var accepted = await StartAsync(grain, input);
        Assert.Equal(ConversationRunStatus.Running, accepted.Status);
        Assert.Equal(accepted, await StartAsync(grain, input));
        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task RenewalIsSequentialAndEventlessAndReminderExpiresTheLatestPersistedDeadline()
    {
        var clock = new LocalRunClock();
        var address = TestRuns.NewAddress();
        MissionConversationTurnInput input;
        ConversationCommandAcceptance started;
        DateTimeOffset? renewedExpiry;
        await using (var host = await fixture.StartHostAsync(timeProvider: clock))
        {
            var grain = host.GetConversationGrain(address);
            input = await PrepareTurnAsync(grain, address);
            started = await StartAsync(grain, input);
            var run = started.RunId!.Value;

            Assert.Equal(ConversationCommandOutcome.Invalid, (await grain.RenewLocalRunAsync(new(run, 0))).Outcome);
            Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.RenewLocalRunAsync(new(run, 2))).Outcome);
            clock.AdvanceMinutes(1);
            var first = await grain.RenewLocalRunAsync(new(run, 1));
            Assert.Equal(ConversationCommandOutcome.Accepted, first.Outcome);
            Assert.Equal(clock.GetUtcNow().AddMinutes(5), first.ExpiresAtUtc);
            clock.AdvanceMinutes(1);
            Assert.Equal(first, await grain.RenewLocalRunAsync(new(run, 1)));
            var second = await grain.RenewLocalRunAsync(new(run, 2));
            Assert.Equal(new LocalRunLeaseResult(ConversationCommandOutcome.Accepted, clock.GetUtcNow().AddMinutes(5)), second);
            renewedExpiry = second.ExpiresAtUtc;
            Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.RenewLocalRunAsync(new(run, 1))).Outcome);
            Assert.Equal(2, (await ReadEventsAsync(grain)).Length);
        }

        await using var restarted = await fixture.StartHostAsync(timeProvider: clock);
        var reactivated = restarted.GetConversationGrain(address);
        var runId = started.RunId!.Value;
        Assert.NotNull(await ReadReminderAsync(restarted, reactivated));
        clock.AdvanceMinutes(3);
        await TickAsync(reactivated, clock);
        Assert.Equal(2, (await ReadEventsAsync(reactivated)).Length);
        Assert.Equal(renewedExpiry, (await reactivated.RenewLocalRunAsync(new(runId, 2))).ExpiresAtUtc);

        clock.AdvanceMinutes(2);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await reactivated.RenewLocalRunAsync(new(runId, 3))).Outcome);
        await TickAsync(reactivated, clock);
        var terminal = (await ReadEventsAsync(reactivated))[^1];
        Assert.Equal(ConversationRunStatus.Interrupted, terminal.RunStatus);
        Assert.Equal("Local run lease expired.", terminal.Reason);
        var terminalVersion = (await restarted.EventStore.ReadStateAsync(address, default)).Version;
        clock.AdvanceMinutes(1);
        Assert.Equal(new LocalRunLeaseResult(ConversationCommandOutcome.Accepted, renewedExpiry),
            await reactivated.RenewLocalRunAsync(new(runId, 2)));
        Assert.Equal(ConversationCommandOutcome.Conflict, (await reactivated.RenewLocalRunAsync(new(Guid.NewGuid(), 2))).Outcome);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await reactivated.RenewLocalRunAsync(new(runId, 3))).Outcome);
        Assert.Equal(terminalVersion, (await restarted.EventStore.ReadStateAsync(address, default)).Version);
        Assert.Null(await ReadReminderAsync(restarted, reactivated));
        Assert.Equal(started, await StartAsync(reactivated, input));
        Assert.Equal(ConversationCommandOutcome.Conflict, (await reactivated.StartLocalMissionTurnAsync(
            await TextInputAsync(address))).Outcome);

        var cancel = new MissionConversationCancelInput(Guid.NewGuid(), started.TurnId!.Value, runId);
        var alreadyTerminal = await reactivated.CancelMissionConversationTurnAsync(cancel);
        Assert.Equal(terminal.Sequence, alreadyTerminal.Acceptance?.AcceptedSequence);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await reactivated.CancelMissionConversationTurnAsync(
            cancel with { CommandId = terminal.EventId })).Outcome);
        Assert.Equal(3, (await ReadEventsAsync(reactivated)).Length);
        Assert.Empty(restarted.Dispatcher.Sent);
    }

    [Fact]
    public async Task LocalCancelOnlyReplaysItsOwnCanonicalReceiptAndPreventsLaterExpiry()
    {
        var clock = new LocalRunClock();
        await using var host = await fixture.StartHostAsync(timeProvider: clock);
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var input = await PrepareTurnAsync(grain, address);
        var accepted = await StartAsync(grain, input);
        var cancel = new MissionConversationCancelInput(Guid.NewGuid(), accepted.TurnId!.Value, accepted.RunId!.Value);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.CancelMissionConversationTurnAsync(
            cancel with { CommandId = input.CommandId })).Outcome);

        var cancelled = await grain.CancelMissionConversationTurnAsync(cancel);
        Assert.Equal(ConversationCommandOutcome.Accepted, cancelled.Outcome);
        Assert.Equal(ConversationRunStatus.Interrupted, cancelled.Acceptance?.Status);
        Assert.Equal(cancelled, await grain.CancelMissionConversationTurnAsync(cancel));
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.CancelMissionConversationTurnAsync(
            cancel with { TurnId = Guid.NewGuid() })).Outcome);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.CancelMissionConversationTurnAsync(
            cancel with { TurnAttemptId = Guid.NewGuid() })).Outcome);
        Assert.Null(await ReadReminderAsync(host, grain));

        clock.AdvanceMinutes(5);
        await TickAsync(grain, clock);
        Assert.Equal(ConversationCommandOutcome.Conflict, (await grain.RenewLocalRunAsync(new(cancel.TurnAttemptId, 1))).Outcome);
        var events = await ReadEventsAsync(grain);
        Assert.Equal(3, events.Length);
        Assert.Equal(cancel.CommandId, events[^1].EventId);
        Assert.Equal("Cancelled by operator.", events[^1].Reason);
    }

    private async Task<MissionConversationTurnInput> PrepareTurnAsync(IConversationGrain grain, ConversationAddress address,
        DurableMissionLaunch? launch = null)
    {
        await TestRuns.CreateAsync(grain, launch ?? TestLaunches.Launch(MissionHandsProfile.NoHands, Subscription));
        return await TextInputAsync(address);
    }

    private async Task<MissionConversationTurnInput> TextInputAsync(ConversationAddress address)
    {
        var commandId = Guid.NewGuid();
        var body = await fixture.BodyAsync(address, "goal", commandId);
        return new(commandId, ConversationBodyJson.Serialize(body));
    }

    private static async Task<ConversationCommandAcceptance> StartAsync(IConversationGrain grain, MissionConversationTurnInput input)
    {
        var result = await grain.StartLocalMissionTurnAsync(input);
        Assert.True(result.Outcome == ConversationCommandOutcome.Accepted, result.Reason);
        return Assert.IsType<ConversationCommandAcceptance>(result.Acceptance);
    }

    private static async Task<ConversationEvent[]> ReadEventsAsync(IConversationGrain grain) =>
        (await grain.ReadAfterAsync(0)).EventJson.Select(e => JsonSerializer.Deserialize(e, Json.ConversationEvent)!).ToArray();

    private static ConversationProgressInput ProgressInput(ConversationProgress progress) =>
        new(JsonSerializer.Serialize(progress, Json.ConversationProgress));

    private static Task<ReminderEntry?> ReadReminderAsync(ConversationHostInstance host, IConversationGrain grain) =>
        host.Services.GetRequiredService<IReminderTable>().ReadRow(grain.GetGrainId(), ReminderName);

    private static Task TickAsync(IConversationGrain grain, LocalRunClock clock) =>
        grain.AsReference<IRemindable>().ReceiveReminder(ReminderName,
            new TickStatus(clock.GetUtcNow().UtcDateTime, TimeSpan.FromMinutes(1), clock.GetUtcNow().UtcDateTime));

    private sealed class LocalRunClock : TimeProvider
    {
        private long _utcTicks = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void AdvanceMinutes(int minutes) => Interlocked.Add(ref _utcTicks, TimeSpan.FromMinutes(minutes).Ticks);
    }
}
