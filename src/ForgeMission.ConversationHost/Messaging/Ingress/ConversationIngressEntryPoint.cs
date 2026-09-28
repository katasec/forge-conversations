using Azure.Identity;
using Azure.Messaging.ServiceBus;

namespace ForgeMission.ConversationHost.Messaging.Ingress;

/// <summary>Registers the <c>conversation-ingress</c> consumer and <c>conversation-reply</c>
/// sender only when the edge-facing namespace is configured (the same pattern as forge-runner's
/// queue entry points). Without it the Host serves its HTTP routes only.</summary>
public static class ConversationIngressEntryPoint
{
    public static void AddConversationIngress(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(ConversationIngressOptions.SectionName).Get<ConversationIngressOptions>()
            ?? new ConversationIngressOptions();
        if (!options.IsConfigured)
        {
            Console.Error.WriteLine("ConversationHost: conversation ingress disabled (no ConversationIngress:FullyQualifiedNamespace).");
            return;
        }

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
