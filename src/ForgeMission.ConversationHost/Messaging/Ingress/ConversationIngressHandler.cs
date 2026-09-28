using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Api;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Messaging.Ingress;

/// <summary>What the consumer does with an ingress message once it has been handled.</summary>
public enum ConversationIngressOutcome
{
    /// <summary>The command ran and its reply was sent: complete the message.</summary>
    Replied,

    /// <summary>The message is poison (a trusted-edge contract violation): dead-letter it. When a
    /// reply session exists the edge has already been sent a 400 so it does not wait out its timeout.</summary>
    DeadLettered,
}

/// <summary><paramref name="Reason"/> is a fixed poison category when dead-lettered, never a raw
/// property or body value.</summary>
public sealed record ConversationIngressResult(ConversationIngressOutcome Outcome, string? Reason);

/// <summary>
/// The typed adapter between one <c>conversation-ingress</c> message and
/// <see cref="ConversationCommandMessages"/>. It validates the trusted edge's envelope (reply
/// session, message name, platform member, body), runs the command as that member, and replies.
/// A failure while running the command (storage or Orleans unavailable) is not caught: it reaches
/// the consumer, which abandons the message for broker retry. Commands are idempotent by their own
/// ids, so a redelivery repeats the same acceptance and sends the same reply again.
/// </summary>
public sealed class ConversationIngressHandler(ConversationCommandMessages commands, IConversationReplySender replies)
{
    public async Task<ConversationIngressResult> HandleAsync(ServiceBusReceivedMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.ReplyToSessionId))
            return Poison("missingReplySession");

        if (!TryReadMember(message, out var member))
            return await RejectAsync(message, "missingMember", "memberRequired", "The trusted edge must set member_id.", ct);

        var name = message.ApplicationProperties.TryGetValue(ConversationBusProperties.MessageName, out var raw) ? raw as string : null;
        Task<ConversationCommandReply>? command;
        try
        {
            command = name is null ? null : commands.DispatchAsync(name, member, message.Body);
        }
        catch (JsonException)
        {
            return await RejectAsync(message, "invalidBody", "invalidRequest", "The message body is not the named request.", ct);
        }

        if (command is null)
            return await RejectAsync(message, "unknownMessage", "unknownMessage", "The message name is not a Conversation command.", ct);

        var reply = (await command).Reply;
        await replies.SendAsync(message.ReplyToSessionId, message.MessageId, reply, ct);
        return new ConversationIngressResult(ConversationIngressOutcome.Replied, null);
    }

    private static bool TryReadMember(ServiceBusReceivedMessage message, out Guid member)
    {
        member = Guid.Empty;
        return message.ApplicationProperties.TryGetValue(ConversationBusProperties.MemberId, out var raw) &&
            Guid.TryParse(raw?.ToString(), out member) && member != Guid.Empty;
    }

    private async Task<ConversationIngressResult> RejectAsync(
        ServiceBusReceivedMessage message, string category, string code, string text, CancellationToken ct)
    {
        await replies.SendAsync(message.ReplyToSessionId, message.MessageId,
            new ConversationReply(400, null, new ConversationApiError(code, text)), ct);
        return Poison(category);
    }

    private static ConversationIngressResult Poison(string category) => new(ConversationIngressOutcome.DeadLettered, category);
}
