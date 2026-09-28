using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Messaging.Ingress;

/// <summary>Sends one command's reply to the edge session that is waiting for it.</summary>
public interface IConversationReplySender
{
    /// <summary>Sends <paramref name="reply"/> with <c>SessionId</c> = <paramref name="replySessionId"/>
    /// and <c>CorrelationId</c> = <paramref name="correlationId"/> (the request's <c>MessageId</c>).</summary>
    Task SendAsync(string replySessionId, string correlationId, ConversationReply reply, CancellationToken ct);
}
