using System.Reflection;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging;
using ForgeMission.Conversations.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Incident 2026-09-30 containment: the progress consumer's settlement decision. A thrown
/// handler failure is explicitly abandoned (so the broker counts the delivery and eventually
/// dead-letters it) and never completed; every handled outcome completes and never abandons.</summary>
public class ConversationProgressConsumerTests
{
    [Fact]
    public async Task HandlerThrows_AbandonsOnce_NeverCompletes()
    {
        var settled = await ProcessAsync(ThrowingConversationGrainFactory(), AddressableMessage());

        Assert.Equal(["abandon"], settled);
    }

    [Fact]
    public async Task EveryHandledOutcome_CompletesOnce_NeverAbandons()
    {
        var unaddressable = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString("not json"), messageId: Guid.NewGuid().ToString("N"),
            sessionId: Guid.NewGuid().ToString("N"), properties: new Dictionary<string, object> { ["tenant_id"] = "dev" });

        Assert.Equal(["complete"], await ProcessAsync(FixedOutcomeGrainFactory(ConversationProgressOutcome.Appended), AddressableMessage()));
        Assert.Equal(["complete"], await ProcessAsync(FixedOutcomeGrainFactory(ConversationProgressOutcome.Rejected), AddressableMessage()));
        Assert.Equal(["complete"], await ProcessAsync(new ThrowingGrainFactory(), unaddressable));
    }

    private static async Task<List<string>> ProcessAsync(Orleans.IGrainFactory grainFactory, ServiceBusReceivedMessage message)
    {
        // The client is never connected: only the SDK-independent core runs.
        await using var client = new ServiceBusClient(
            "Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dW51c2Vk");
        var consumer = new ConversationProgressConsumer(client, new ConversationServiceBusOptions(),
            new ConversationProgressHandler(grainFactory, UnusedBodyStore), NullLogger<ConversationProgressConsumer>.Instance);

        var settled = new List<string>();
        await consumer.ProcessCoreAsync(message,
            completeAsync: _ => { settled.Add("complete"); return Task.CompletedTask; },
            abandonAsync: _ => { settled.Add("abandon"); return Task.CompletedTask; },
            CancellationToken.None);
        return settled;
    }

    /// <summary>These facts carry no body, so the store is never reached.</summary>
    private static readonly ForgeMission.ConversationHost.Persistence.IConversationBodyStore UnusedBodyStore =
        new ForgeMission.ConversationHost.Persistence.AzureBlobConversationBodyStore(
            new Azure.Storage.Blobs.BlobServiceClient("UseDevelopmentStorage=true"),
            new ForgeMission.ConversationHost.Persistence.ConversationStorageOptions());

    private static ServiceBusReceivedMessage AddressableMessage()
    {
        var progress = new ConversationProgress(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationEventKind.RunStatus, ConversationParticipant.Forge,
            null, null, null, null, null, null, null, ConversationRunStatus.Completed, DateTimeOffset.UtcNow);
        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress)),
            messageId: progress.EventId.ToString("N"),
            sessionId: progress.ConversationId.ToString("N"),
            properties: new Dictionary<string, object> { ["tenant_id"] = "dev" });
    }

    private static Orleans.IGrainFactory ThrowingConversationGrainFactory() =>
        DispatchProxy.Create<Orleans.IGrainFactory, ConversationProgressHandlerTests.ThrowingGrainFactoryProxy>();

    private static Orleans.IGrainFactory FixedOutcomeGrainFactory(ConversationProgressOutcome outcome)
    {
        var factory = DispatchProxy.Create<Orleans.IGrainFactory, FixedOutcomeGrainFactoryProxy>();
        ((FixedOutcomeGrainFactoryProxy)(object)factory).Outcome = outcome;
        return factory;
    }

    /// <summary>Every GetGrain returns a conversation grain whose RecordProgressAsync answers
    /// <see cref="Outcome"/>.</summary>
    public class FixedOutcomeGrainFactoryProxy : DispatchProxy
    {
        public ConversationProgressOutcome Outcome { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var grain = DispatchProxy.Create<IConversationGrain, FixedOutcomeGrainProxy>();
            ((FixedOutcomeGrainProxy)(object)grain).Outcome = Outcome;
            return grain;
        }
    }

    public class FixedOutcomeGrainProxy : DispatchProxy
    {
        public ConversationProgressOutcome Outcome { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IConversationGrain.IsHostedRunEligibleAsync) => Task.FromResult(true),
            nameof(IConversationGrain.RecordProgressAsync) => Task.FromResult(new ConversationProgressAcceptance(
                    Outcome, Outcome == ConversationProgressOutcome.Appended ? 1 : null,
                    Outcome == ConversationProgressOutcome.Rejected ? "rejected" : null)),
            _ => throw new InvalidOperationException($"Unexpected grain call {targetMethod?.Name}."),
        };
    }
}
