using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 43.16 Task 5 / Phase 54 D10 — the mission-command outbox: a queued command is committed
/// as owed and sent before completion; a send failure keeps it owed, and the reminder (or the
/// redelivered command's duplicate path) resends the identical command ID; a normal completion
/// never resends on a later activation. Each run is a Mission Conversation turn, started the
/// <c>forge run</c> way.
/// </summary>
[Collection("Azurite")]
public class ConversationGrainOutboxTests(AzuriteFixture fixture)
{
    private static ConversationAddress NewAddress() => TestRuns.NewAddress();

    /// <summary>The text turn input <see cref="TestRuns.SubmitTurnAsync"/> would send, so a test can
    /// call the grain itself and observe a throw.</summary>
    private async Task<MissionConversationTurnInput> TurnInputAsync(ConversationAddress address, Guid commandId) =>
        new(commandId, ConversationBodyJson.Serialize(await fixture.BodyAsync(address, "goal", commandId)));

    [Fact]
    public async Task MissionTurn_SendsTheStartMissionCommand_ExactlyOnce()
    {
        var address = NewAddress();
        var commandId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        var acceptance = await fixture.StartRunAsync(grain, address, commandId: commandId);

        var sent = Assert.Single(host.Dispatcher.Sent);
        Assert.Equal(commandId, sent.Command.CommandId);
        Assert.Equal(ConversationCommandKind.StartMission, sent.Command.Kind);
        Assert.Equal(acceptance.RunId, sent.Command.RunId);
        Assert.Equal(ConversationDeterministicIds.MissionTurn(commandId), sent.Command.TurnId);
        Assert.Equal("Durable", sent.Command.MissionRef);
        Assert.NotNull(sent.Command.Launch);
        Assert.Empty(sent.Command.Capabilities);
        Assert.Equal(address, sent.Address);
        Assert.Equal(TestMembers.Owner, sent.Command.MemberId);
    }

    [Fact]
    public async Task MissionTurn_SendFailure_KeepsTheCommandOwed_AndTheReminderResendsTheIdenticalCommandId()
    {
        var address = NewAddress();
        var commandId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await TestRuns.CreateAsync(grain);
        var input = await TurnInputAsync(address, commandId);
        host.Dispatcher.FailNextSend = true;

        // The run is committed before the send, so the failure reaches the caller (the message is
        // abandoned for redelivery) while the command stays durably owed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => grain.AcceptMissionConversationTurnAsync(input));
        Assert.Empty(host.Dispatcher.Sent);
        Assert.Equal(commandId, Assert.Single(await OwedAsync(host, address)).CommandId);
        Assert.NotNull(await OutboxReminderAsync(host, grain));

        await grain.AsReference<IRemindable>().ReceiveReminder(
            OutboxReminderName, new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow));

        Assert.Equal(commandId, Assert.Single(host.Dispatcher.Sent).Command.CommandId);
        Assert.Empty(await OwedAsync(host, address));
        Assert.Null(await OutboxReminderAsync(host, grain));
    }

    [Fact]
    public async Task MissionTurn_SendFailure_RedeliveredCommandIsTheDuplicate_AndResendsOnce()
    {
        var address = NewAddress();
        var commandId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await TestRuns.CreateAsync(grain);
        var input = await TurnInputAsync(address, commandId);
        host.Dispatcher.FailNextSend = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => grain.AcceptMissionConversationTurnAsync(input));

        var redelivered = await grain.AcceptMissionConversationTurnAsync(input);

        Assert.Equal(ConversationCommandOutcome.Accepted, redelivered.Outcome);
        Assert.Equal(ConversationDeterministicIds.MissionTurnAttempt(commandId), redelivered.Acceptance!.RunId);
        Assert.Equal(commandId, Assert.Single(host.Dispatcher.Sent).Command.CommandId);
        Assert.Equal(2, (await grain.ReadAfterAsync(0)).EventJson.Length);
        Assert.Empty(await OwedAsync(host, address));
    }

    private const string OutboxReminderName = "mission-command-outbox";

    private static async Task<List<OwedDispatch>> OwedAsync(ConversationHostInstance host, ConversationAddress address) =>
        (await host.EventStore.ReadStateAsync(address, default)).State.OwedDispatches;

    private static Task<ReminderEntry?> OutboxReminderAsync(ConversationHostInstance host, IConversationGrain grain) =>
        host.Services.GetRequiredService<IReminderTable>().ReadRow(grain.GetGrainId(), OutboxReminderName);

    [Fact]
    public async Task MissionTurn_HappyPath_LeavesNothingOwed_NoResendOnALaterActivation()
    {
        var address = NewAddress();

        await using (var host1 = await fixture.StartHostAsync())
        {
            await fixture.StartRunAsync(host1, address);
            Assert.Single(host1.Dispatcher.Sent);
            Assert.Empty(await OwedAsync(host1, address));
        }

        await using var host2 = await fixture.StartHostAsync();
        var grain2 = host2.GetConversationGrain(address);
        await grain2.GetSnapshotAsync(); // a fresh activation reads state only — nothing is owed.

        Assert.Empty(host2.Dispatcher.Sent);
    }
}
