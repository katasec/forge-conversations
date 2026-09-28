using Azure.Identity;
using Azure.Messaging.ServiceBus;

namespace ForgeMission.ConversationHost.Messaging.Ingress;

/// <summary>Registers the <c>conversation-ingress</c> consumer and <c>conversation-reply</c>
/// sender. Ingress is the Host's only command path (Phase 52.1 Task 7), so the edge-facing
/// namespace is required: a Host without it fails startup instead of running with no way to
/// accept a command.</summary>
public static class ConversationIngressEntryPoint
{
    public static void AddConversationIngress(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(ConversationIngressOptions.SectionName).Get<ConversationIngressOptions>()
            ?? new ConversationIngressOptions();
        if (!options.IsConfigured)
            throw new InvalidOperationException(
                $"{ConversationIngressOptions.SectionName}:{nameof(ConversationIngressOptions.FullyQualifiedNamespace)} is required.");

        var client = new ServiceBusClient(options.FullyQualifiedNamespace!, new DefaultAzureCredential());
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IConversationReplySender>(
            new AzureServiceBusConversationReplySender(client.CreateSender(options.ReplyQueueName)));
        builder.Services.AddSingleton<ConversationIngressHandler>();
        builder.Services.AddHostedService(sp => new ConversationIngressConsumer(
            client, options, sp.GetRequiredService<ConversationIngressHandler>(),
            sp.GetRequiredService<ILogger<ConversationIngressConsumer>>()));
    }
}
