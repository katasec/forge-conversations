using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ForgeMission.ConversationHost.Messaging;

/// <summary>
/// The Service Bus SDK adapter for the <c>conversation-progress</c> queue: peek-lock,
/// auto-complete false, one call per session (session = conversation, so each conversation's
/// progress stays in order) and <see cref="MaxConcurrentSessions"/> sessions at once, so one wedged
/// conversation cannot stall every other conversation's progress (Incident 2026-09-30).
/// Completes only what <see cref="ConversationProgressHandler"/> reports as safe to complete;
/// anything it throws is logged and explicitly abandoned. Abandon counts a delivery, so exhausted
/// input reaches the queue's max delivery count and is dead-lettered for
/// <see cref="ConversationProgressDeadLetterConsumer"/> — an unsettled message on this session
/// queue was observed never to reach it, retrying forever.
/// </summary>
public sealed class ConversationProgressConsumer(
    ServiceBusClient client,
    ConversationServiceBusOptions options,
    ConversationProgressHandler handler,
    ILogger<ConversationProgressConsumer> logger)
    : BackgroundService
{
    /// <summary>The Service Bus SDK's own default; far above dev load, and a wedged session holds
    /// at most one slot until its messages are abandoned into the dead-letter queue.</summary>
    internal const int MaxConcurrentSessions = 8;

    private ServiceBusSessionProcessor? processor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        processor = client.CreateSessionProcessor(options.ProgressQueueName, new ServiceBusSessionProcessorOptions
        {
            AutoCompleteMessages = false,
            ReceiveMode = ServiceBusReceiveMode.PeekLock,
            MaxConcurrentSessions = MaxConcurrentSessions,
            MaxConcurrentCallsPerSession = 1,
        });

        processor.ProcessMessageAsync += ProcessMessageAsync;
        processor.ProcessErrorAsync += ProcessErrorAsync;

        await processor.StartProcessingAsync(stoppingToken);
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await processor.StopProcessingAsync(CancellationToken.None);
        }
    }

    private Task ProcessMessageAsync(ProcessSessionMessageEventArgs args) =>
        ProcessCoreAsync(
            args.Message,
            completeAsync: ct => args.CompleteMessageAsync(args.Message, ct),
            abandonAsync: ct => args.AbandonMessageAsync(args.Message, cancellationToken: ct),
            args.CancellationToken);

    /// <summary>SDK-independent core: settlement is passed in as delegates so a test can prove which
    /// one runs without a real <see cref="ProcessSessionMessageEventArgs"/>.</summary>
    internal async Task ProcessCoreAsync(
        ServiceBusReceivedMessage message,
        Func<CancellationToken, Task> completeAsync,
        Func<CancellationToken, Task> abandonAsync,
        CancellationToken ct)
    {
        ConversationProgressHandlingResult result;
        try
        {
            result = await handler.HandleAsync(message, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Unhandled failure processing progress message '{MessageId}'; abandoning for broker retry.",
                message.MessageId);
            await abandonAsync(ct);
            return;
        }

        switch (result.Outcome)
        {
            case ConversationProgressHandlingOutcome.Discarded:
                logger.LogWarning(
                    "Progress message '{MessageId}' discarded as unaddressable: {Category}.",
                    message.MessageId, result.Reason);
                break;
            case ConversationProgressHandlingOutcome.Rejected:
                logger.LogWarning(
                    "Progress message '{MessageId}' rejected by grain: {Reason}",
                    message.MessageId, result.Reason);
                break;
            case ConversationProgressHandlingOutcome.Applied:
                break;
        }

        // Every outcome above completes — Discarded and Rejected never retry, matching a
        // dead-lettered message's own terminal handling (Phase 43.16 Task 8c). Only a thrown
        // exception (caught above) is abandoned for broker retry.
        await completeAsync(ct);
    }

    private Task ProcessErrorAsync(ProcessErrorEventArgs args)
    {
        logger.LogError(args.Exception, "Progress session processor error from {ErrorSource}.", args.ErrorSource);
        return Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (processor is not null)
            await processor.DisposeAsync();
        await base.StopAsync(cancellationToken);
    }
}
