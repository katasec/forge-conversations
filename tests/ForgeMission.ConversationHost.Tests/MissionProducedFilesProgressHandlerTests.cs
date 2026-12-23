using System.Reflection;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Controlled adapter checks; real grain correlation/storage is covered by Azurite tests.</summary>
public class MissionProducedFilesProgressHandlerTests
{
    [Theory]
    [InlineData(ConversationProgressOutcome.InvalidMissionPause, 3)]
    [InlineData(ConversationProgressOutcome.Rejected, 1)]
    [InlineData(ConversationProgressOutcome.Appended, 1)]
    public async Task Only_typed_invalid_pause_records_error_and_failed(ConversationProgressOutcome outcome, int calls)
    {
        var harness = new Harness(outcome, BodyCommitOutcome.Committed);
        await harness.Handler.HandleAsync(Message(harness.Pause), default);
        Assert.Equal(calls, harness.Grain.Calls.Count);
        if (calls == 1) return;
        Assert.Equal([ConversationEventKind.MissionHandsRequested, ConversationEventKind.Error, ConversationEventKind.RunStatus],
            harness.Grain.Calls.Select(p => JsonSerializer.Deserialize(p.ProgressJson,
                ConversationContractsJsonContext.Default.ConversationProgress)!.Kind));
        Assert.Equal(ConversationRunStatus.Failed, JsonSerializer.Deserialize(harness.Grain.Calls[2].ProgressJson,
            ConversationContractsJsonContext.Default.ConversationProgress)!.RunStatus);
    }

    [Theory]
    [InlineData(BodyCommitOutcome.Incomplete)]
    [InlineData(BodyCommitOutcome.Committed)]
    public async Task Invalid_intake_passes_original_pause_and_reason_to_correlation_guard(BodyCommitOutcome intake)
    {
        var harness = new Harness(ConversationProgressOutcome.Rejected, intake);
        harness.Store.Text = "{";
        var result = await harness.Handler.HandleAsync(Message(harness.Pause), default);
        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, result.Outcome);
        var call = Assert.Single(harness.Grain.Calls);
        Assert.NotNull(call.IntakeFailureReason);
        Assert.Equal(harness.Pause, JsonSerializer.Deserialize(call.ProgressJson, ConversationContractsJsonContext.Default.ConversationProgress));
    }

    [Fact]
    public async Task Conflict_never_reaches_grain_and_outages_propagate()
    {
        var conflict = new Harness(ConversationProgressOutcome.InvalidMissionPause, BodyCommitOutcome.Conflict);
        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, (await conflict.Handler.HandleAsync(Message(conflict.Pause), default)).Outcome);
        Assert.Empty(conflict.Grain.Calls);
        var outage = new Harness(ConversationProgressOutcome.Appended, BodyCommitOutcome.Committed);
        outage.Store.Throw = true;
        await Assert.ThrowsAsync<TimeoutException>(() => outage.Handler.HandleAsync(Message(outage.Pause), default));
        Assert.Empty(outage.Grain.Calls);
        outage.Store.Throw = false;
        outage.Grain.Throw = true;
        await Assert.ThrowsAsync<TimeoutException>(() => outage.Handler.HandleAsync(Message(outage.Pause), default));
    }

    private static ServiceBusReceivedMessage Message(ConversationProgress pause) => ServiceBusModelFactory.ServiceBusReceivedMessage(
        body: BinaryData.FromString(JsonSerializer.Serialize(pause, ConversationContractsJsonContext.Default.ConversationProgress)),
        messageId: pause.EventId.ToString("N"), sessionId: pause.ConversationId.ToString("N"),
        properties: new Dictionary<string, object> { ["tenant_id"] = "dev" });

    private sealed class Harness
    {
        public ConversationProgressHandler Handler { get; }
        public GrainProxy Grain { get; }
        public BodyProxy Store { get; }
        public ConversationProgress Pause { get; }

        public Harness(ConversationProgressOutcome outcome, BodyCommitOutcome intake)
        {
            var grain = DispatchProxy.Create<IConversationGrain, GrainProxy>();
            Grain = (GrainProxy)(object)grain;
            Grain.Outcome = outcome;
            var factory = DispatchProxy.Create<IGrainFactory, FactoryProxy>();
            ((FactoryProxy)(object)factory).Grain = grain;
            var store = DispatchProxy.Create<IConversationBodyStore, BodyProxy>();
            Store = (BodyProxy)(object)store;
            Store.Outcome = intake;
            var id = Guid.NewGuid();
            var body = ConversationBodies.Create(id, ConversationBodyFields.MissionProducedFiles, "[]");
            Pause = new(id, Guid.NewGuid(), Guid.NewGuid(), ConversationEventKind.MissionHandsRequested, ConversationParticipant.Forge,
                1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow, ProducedFiles: body.Reference);
            Handler = new(factory, store);
        }
    }

    public class FactoryProxy : DispatchProxy
    {
        public IConversationGrain Grain { get; set; } = null!;
        protected override object Invoke(MethodInfo? method, object?[]? args) => Grain;
    }

    public class GrainProxy : DispatchProxy
    {
        public ConversationProgressOutcome Outcome { get; set; }
        public bool Throw { get; set; }
        public List<ConversationProgressInput> Calls { get; } = [];
        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IConversationGrain.IsHostedRunEligibleAsync))
                return Task.FromResult(true);
            if (Throw) throw new TimeoutException();
            var input = (ConversationProgressInput)args![0]!;
            Calls.Add(input);
            return Task.FromResult(new ConversationProgressAcceptance(Calls.Count == 1 ? Outcome : ConversationProgressOutcome.Appended, 1, "invalid"));
        }
    }

    public class BodyProxy : DispatchProxy
    {
        public BodyCommitOutcome Outcome { get; set; }
        public string Text { get; set; } = "[]";
        public bool Throw { get; set; }
        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            if (Throw) throw new TimeoutException();
            if (method?.Name != nameof(IConversationBodyStore.CommitAsync)) throw new InvalidOperationException();
            return Task.FromResult(new BodyCommitResult(Outcome, Outcome == BodyCommitOutcome.Committed ? Text : null));
        }
    }
}
