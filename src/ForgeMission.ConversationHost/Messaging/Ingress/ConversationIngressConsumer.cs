using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ForgeMission.ConversationHost.Messaging.Ingress;

/// <summary>
/// The Service Bus SDK adapter for <c>conversation-ingress</c>: peek-lock, auto-complete off.
/// The queue is not session-enabled; each conversation grain already serializes its own commands.
/// Completes a replied message, dead-letters poison, and abandons anything that throws so the
/// broker redelivers it and eventually dead-letters it. A consumer fault is logged and contained:
/// it never stops the Host's query routes or its internal queues.
/// </summary>
public sealed class ConversationIngressConsumer(
    ServiceBusClient client,
    ConversationIngressOptions options,
    ConversationIngressHandler handler,
    ILogger<ConversationIngressConsumer> logger)
    : BackgroundService
{
    /// <summary>Commands for different conversations run in parallel; grains order each one.</summary>
    private const int MaxConcurrentCalls = 16;

    private ServiceBusProcessor? processor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            processor = client.CreateProcessor(options.IngressQueueName, new ServiceBusProcessorOptions
            {
                AutoCompleteMessages = false,
                ReceiveMode = ServiceBusReceiveMode.PeekLock,
                MaxConcurrentCalls = MaxConcurrentCalls,
            });
            processor.ProcessMessageAsync += ProcessMessageAsync;
            processor.ProcessErrorAsync += ProcessErrorAsync;

            await processor.StartProcessingAsync(stoppingToken);
            logger.LogInformation("Conversation ingress consumer started on '{Queue}'.", options.IngressQueueName);
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Conversation ingress consumer faulted; commands are not being received until the Host restarts.");
        }
        finally
        {
            if (processor is not null)
                await processor.StopProcessingAsync(CancellationToken.None);
        }
    }

    private async Task ProcessMessageAsync(ProcessMessageEventArgs args)
    {
        ConversationIngressResult result;
        try
        {
            result = await handler.HandleAsync(args.Message, args.CancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Ingress message '{MessageId}' failed; abandoning for broker retry.", args.Message.MessageId);
            await args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken);
            return;
        }

        if (result.Outcome == ConversationIngressOutcome.DeadLettered)
        {
            logger.LogError("Ingress message '{MessageId}' dead-lettered: {Category}.", args.Message.MessageId, result.Reason);
            await args.DeadLetterMessageAsync(args.Message, result.Reason, cancellationToken: args.CancellationToken);
            return;
        }

        await args.CompleteMessageAsync(args.Message, args.CancellationToken);
    }

    private Task ProcessErrorAsync(ProcessErrorEventArgs args)
    {
        logger.LogError(args.Exception, "Conversation ingress processor error from {ErrorSource}.", args.ErrorSource);
        return Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (processor is not null)
            await processor.DisposeAsync();
        await base.StopAsync(cancellationToken);
    }
}
