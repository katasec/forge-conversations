using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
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
///
/// A body chunk (Phase 54 Task 8, <c>message_kind=bodyChunk</c>) is staged in Blob and answered
/// with its own 202 reply, so the edge sends the next chunk, and finally the command, only after the
/// Host holds the previous one. A chunk with a bad envelope is poison: 400 and dead-letter.
/// </summary>
public sealed class ConversationIngressHandler(
    ConversationCommandMessages commands, IConversationReplySender replies, IConversationBodyStore bodies)
{
    public async Task<ConversationIngressResult> HandleAsync(ServiceBusReceivedMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.ReplyToSessionId))
            return Poison("missingReplySession");

        if (!TryReadMember(message, out var member))
            return await RejectAsync(message, "missingMember", "memberRequired", "The trusted edge must set member_id.", ct);

        if (LocalRunFactChunkProperties.IsChunk(message.ApplicationProperties))
            return await StageLocalChunkAsync(message, member, ct);

        if (ConversationBodyChunkMessage.IsChunk(message.ApplicationProperties))
            return await StageChunkAsync(message, member, ct);

        if (message.ApplicationProperties.TryGetValue(MissionContentChunkProperties.MessageKind, out var kind) &&
            kind is MissionContentChunkProperties.ContentChunk)
            return await StageContentChunkAsync(message, member, ct);

        var name = message.ApplicationProperties.TryGetValue(ConversationBusProperties.MessageName, out var raw) ? raw as string : null;
        if (name is ConversationMessageNames.StartLocalMissionTurn or ConversationMessageNames.AppendLocalRunFact or ConversationMessageNames.RenewLocalRun &&
            message.Body.ToMemory().Length > LocalRunFactChunkProperties.MaxIngressBytes)
            return await ReplyAsync(message, LocalIngressTooLarge(), ct);
        Task<ConversationReply>? command;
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

        return await ReplyAsync(message, await command, ct);
    }

    private async Task<ConversationIngressResult> StageLocalChunkAsync(ServiceBusReceivedMessage message, Guid member, CancellationToken ct)
    {
        var bytes = message.Body.ToMemory();
        if (LocalRunFactChunkProperties.ExceedsLimits(message.ApplicationProperties, bytes.Length))
            return await ReplyAsync(message, LocalIngressTooLarge(), ct);
        if (!LocalRunFactChunkProperties.TryRead(message.ApplicationProperties, bytes, out var chunk))
            return await RejectAsync(message, "invalidLocalFactChunk", "invalidRequest", "The local fact chunk envelope is invalid.", ct);
        return await ReplyAsync(message, await commands.StageLocalRunFactChunkAsync(member, chunk), ct);
    }

    private static ConversationReply LocalIngressTooLarge() =>
        new(413, null, new ConversationApiError("contentTooLarge", "The local run ingress message exceeds its size limit."));

    private async Task<ConversationIngressResult> ReplyAsync(ServiceBusReceivedMessage message, ConversationReply reply, CancellationToken ct)
    {
        await replies.SendAsync(message.ReplyToSessionId, message.MessageId, reply, ct);
        return new(ConversationIngressOutcome.Replied, null);
    }

    private async Task<ConversationIngressResult> StageChunkAsync(ServiceBusReceivedMessage message, Guid member, CancellationToken ct)
    {
        var chunk = ConversationBodyChunkMessage.TryRead(message.ApplicationProperties, message.Body.ToMemory());
        if (chunk is null ||
            !ConversationBodyChunkMessage.TryGuid(message.ApplicationProperties, ConversationBodyChunkProperties.ConversationId, out var conversationId))
            return await RejectAsync(message, "invalidChunk", "invalidRequest", "The body chunk envelope is invalid.", ct);

        await bodies.StageAsync(ConversationAddress.ForMember(member, conversationId), chunk.BodyId, chunk.Index, chunk.Bytes, ct);
        await replies.SendAsync(message.ReplyToSessionId, message.MessageId, new ConversationReply(202, null, null), ct);
        return new ConversationIngressResult(ConversationIngressOutcome.Replied, null);
    }

    private async Task<ConversationIngressResult> StageContentChunkAsync(ServiceBusReceivedMessage message, Guid member, CancellationToken ct)
    {
        if (!MissionContentChunkProperties.TryRead(message.ApplicationProperties, message.Body.ToMemory(), out var chunk))
            return await RejectAsync(message, "invalidContentChunk", "invalidRequest", "The content chunk envelope is invalid.", ct);
        var reply = await commands.StageMissionContentChunkAsync(member, chunk, ct);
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
