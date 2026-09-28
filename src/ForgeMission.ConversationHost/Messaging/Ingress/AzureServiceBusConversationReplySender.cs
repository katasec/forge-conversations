using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Messaging.Ingress;

/// <summary>Sends replies on the session-enabled <c>conversation-reply</c> queue.</summary>
public sealed class AzureServiceBusConversationReplySender(ServiceBusSender sender) : IConversationReplySender
{
    /// <summary>A reply nobody collects (the edge already timed out) expires instead of piling up.</summary>
    private static readonly TimeSpan ReplyTimeToLive = TimeSpan.FromMinutes(5);

    public Task SendAsync(string replySessionId, string correlationId, ConversationReply reply, CancellationToken ct)
    {
        var message = new ServiceBusMessage(JsonSerializer.SerializeToUtf8Bytes(reply, ConversationContractsJsonContext.Default.ConversationReply))
        {
            SessionId = replySessionId,
            CorrelationId = correlationId,
            ContentType = "application/json",
            TimeToLive = ReplyTimeToLive,
        };
        return sender.SendMessageAsync(message, ct);
    }
}
