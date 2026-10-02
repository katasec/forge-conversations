using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 43.16 Task 5 / Phase 54 D10 — the mission-command outbox: a queued command is committed
/// as owed and sent before completion; a send failure keeps it owed, and the reminder (or the
/// redelivered command's duplicate path) resends the identical command ID; a normal completion
/// never resends on a later activation; a matching
/// ToolResult derives exactly one deterministic ContinueAfterTool command; and an unexpected tool
/// result adds neither a new event nor a command.
/// </summary>
[Collection("Azurite")]
public class ConversationGrainOutboxTests(AzuriteFixture fixture)
{
    private static ConversationAddress NewAddress() => new("dev", Guid.NewGuid());

    private static string SerializeCommand(ConversationCommand command)
        => JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand);

    private static string SerializeProgress(ConversationProgress progress)
        => JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);

    [Fact]
    public async Task AcceptCommand_SendsTheStartMissionCommand_ExactlyOnce()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", await fixture.BodyAsync(address, "goal"), [], null);

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));

        var sent = Assert.Single(host.Dispatcher.Sent);
        Assert.Equal(command.CommandId, sent.Command.CommandId);
        Assert.Equal(ConversationCommandKind.StartMission, sent.Command.Kind);
        Assert.Equal(address, sent.Address);
    }

    [Fact]
    public async Task AcceptCommand_SendFailure_KeepsTheCommandOwed_AndTheReminderResendsTheIdenticalCommandId()
    {
        var address = NewAddress();
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, Guid.NewGuid(), ConversationCommandKind.StartMission, "Janus", await fixture.BodyAsync(address, "goal"), [], null);

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        host.Dispatcher.FailNextSend = true;

        // The run is committed before the send, so the failure reaches the caller (the message is
        // abandoned for redelivery) while the command stays durably owed.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command))));
        Assert.Empty(host.Dispatcher.Sent);
        Assert.Equal(command.CommandId, Assert.Single(await OwedAsync(host, address)).CommandId);
        Assert.NotNull(await OutboxReminderAsync(host, grain));

        await grain.AsReference<IRemindable>().ReceiveReminder(
            OutboxReminderName, new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow));

        Assert.Equal(command.CommandId, Assert.Single(host.Dispatcher.Sent).Command.CommandId);
        Assert.Empty(await OwedAsync(host, address));
        Assert.Null(await OutboxReminderAsync(host, grain));
    }

    [Fact]
    public async Task AcceptCommand_SendFailure_RedeliveredCommandIsTheDuplicate_AndResendsOnce()
    {
        var address = NewAddress();
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, Guid.NewGuid(), ConversationCommandKind.StartMission, "Janus", await fixture.BodyAsync(address, "goal"), [], null);
        var input = new ConversationCommandInput(SerializeCommand(command));

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        host.Dispatcher.FailNextSend = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => grain.AcceptCommandAsync(input));

        var redelivered = await grain.AcceptCommandAsync(input);

        Assert.Equal(ConversationCommandOutcome.Accepted, redelivered.Outcome);
        Assert.Equal(command.CommandId, Assert.Single(host.Dispatcher.Sent).Command.CommandId);
        Assert.Equal(2, (await grain.ReadAfterAsync(0)).EventJson.Length);
        Assert.Empty(await OwedAsync(host, address));
    }

    private const string OutboxReminderName = "mission-command-outbox";

    private static async Task<List<OwedDispatch>> OwedAsync(ConversationHostInstance host, ConversationAddress address) =>
        (await host.EventStore.ReadStateAsync(address, default)).State.OwedDispatches;

    private static Task<ReminderEntry?> OutboxReminderAsync(ConversationHostInstance host, IConversationGrain grain) =>
        host.Services.GetRequiredService<IReminderTable>().ReadRow(grain.GetGrainId(), OutboxReminderName);

    [Fact]
    public async Task AcceptCommand_HappyPath_LeavesNothingOwed_NoResendOnALaterActivation()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", await fixture.BodyAsync(address, "goal"), [], null);

        await using (var host1 = await fixture.StartHostAsync())
        {
            var grain1 = host1.GetConversationGrain(address);
            await grain1.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));
            Assert.Single(host1.Dispatcher.Sent);
        }

        await using var host2 = await fixture.StartHostAsync();
        var grain2 = host2.GetConversationGrain(address);
        await grain2.GetSnapshotAsync(); // a fresh activation reads state only — nothing is owed.

        Assert.Empty(host2.Dispatcher.Sent);
    }

    private static readonly string EarlierHistoryJson = MissionHistoryJson.Serialize(new MissionHistory(
        [new(MissionHistoryRole.User, "earlier"), new(MissionHistoryRole.Assistant, "earlier answer")]));

    [Fact]
    public async Task MatchingToolResult_SendsOneDeterministicContinueAfterToolCommand_PreservingMissionGoalAndCapabilities()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        using var schemaDoc = JsonDocument.Parse("""{"type":"object"}""");
        var capabilities = new[] { new ConversationCapabilityDeclaration("Read", "reads a file", schemaDoc.RootElement) };
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", await fixture.BodyAsync(address, "goal text"), capabilities, null,
            MissionInput: await fixture.BodyAsync(address, EarlierHistoryJson));

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));

        using var argsDoc = JsonDocument.Parse("""{"path":"a.txt"}""");
        var toolRequest = new ConversationToolRequest(Guid.NewGuid(), "Read", argsDoc.RootElement);
        var toolRequestedEventId = Guid.NewGuid();
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(new ConversationProgress(
            toolRequestedEventId, address.ConversationId, runId, ConversationEventKind.ToolRequested,
            ConversationParticipant.Implementer, 1, null, null, null,
            new ConversationToolRequestWire(toolRequest.RequestId, toolRequest.ToolName,
                await fixture.BodyAsync(address, toolRequest.Arguments.GetRawText(), toolRequestedEventId, ConversationBodyFields.Arguments)),
            null, null, null, DateTimeOffset.UtcNow))));

        var toolResultEventId = Guid.NewGuid();
        var toolResult = new ConversationToolResultWire(toolRequest.RequestId,
            await fixture.BodyAsync(address, "file contents", toolResultEventId, ConversationBodyFields.Content), IsError: false);
        var acceptance = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(new ConversationProgress(
            toolResultEventId, address.ConversationId, runId, ConversationEventKind.ToolResult,
            ConversationParticipant.Forge, null, null, null, null, null, toolResult, null, null, DateTimeOffset.UtcNow))));

        Assert.Equal(ConversationProgressOutcome.Appended, acceptance.Outcome);

        // AcceptCommand's own StartMission send plus this ContinueAfterTool send.
        Assert.Equal(2, host.Dispatcher.Sent.Count);
        var continuation = host.Dispatcher.Sent[1].Command;
        Assert.Equal(ConversationDeterministicIds.Continuation(toolResultEventId), continuation.CommandId);
        Assert.Equal(ConversationCommandKind.ContinueAfterTool, continuation.Kind);
        Assert.Equal("Janus", continuation.MissionRef);
        Assert.Equal("goal text", await fixture.ReadBodyAsync(address, continuation.Goal));
        Assert.Equal(runId, continuation.RunId);
        Assert.Single(continuation.Capabilities);
        Assert.Equal("Read", continuation.Capabilities[0].Name);
        Assert.NotNull(continuation.ToolResult);
        Assert.Equal(toolRequest.RequestId, continuation.ToolResult!.RequestId);
        Assert.Equal("file contents", await fixture.ReadBodyAsync(address, continuation.ToolResult.Content!));
        // The continuation carries the start command's history reference: the same body (Phase 58).
        Assert.Equal(host.Dispatcher.Sent[0].Command.MissionInput, continuation.MissionInput);
        Assert.Equal(EarlierHistoryJson, await fixture.ReadBodyAsync(address, continuation.MissionInput!));
    }

    [Fact]
    public async Task UnexpectedToolResult_IsRejected_AddsNoEventAndNoCommand()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", await fixture.BodyAsync(address, "goal"), [], null);

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));
        var sentAfterAccept = host.Dispatcher.Sent.Count;

        // No ToolRequested was ever recorded — ExpectedToolRequestId is null — so this ToolResult
        // matches nothing.
        var toolResult = new ConversationToolResultWire(Guid.NewGuid(), await fixture.BodyAsync(address, "unsolicited"), IsError: false);
        var acceptance = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, runId, ConversationEventKind.ToolResult,
            ConversationParticipant.Forge, null, null, null, null, null, toolResult, null, null, DateTimeOffset.UtcNow))));

        Assert.Equal(ConversationProgressOutcome.Rejected, acceptance.Outcome);
        Assert.Equal(sentAfterAccept, host.Dispatcher.Sent.Count); // no new send.

        // Only AcceptCommand's own UserMessage + RunStatus(Queued) — the rejected result never
        // reached a commit, so it added no third event.
        var events = await grain.ReadAfterAsync(0);
        Assert.Equal(2, events.EventJson.Length);
    }
}
