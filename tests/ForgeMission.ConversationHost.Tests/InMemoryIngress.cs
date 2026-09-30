using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Messaging.Ingress;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Records every reply the ingress handler sends, in place of the <c>conversation-reply</c> queue.</summary>
public sealed class RecordingReplySender : IConversationReplySender
{
    private readonly List<(string Session, string Correlation, ConversationReply Reply)> _sent = [];
    private readonly object _gate = new();

    public IReadOnlyList<(string Session, string Correlation, ConversationReply Reply)> Sent
    {
        get { lock (_gate) return [.. _sent]; }
    }

    public Task SendAsync(string replySessionId, string correlationId, ConversationReply reply, CancellationToken ct)
    {
        lock (_gate) _sent.Add((replySessionId, correlationId, reply));
        return Task.CompletedTask;
    }
}

/// <summary>
/// An in-memory <c>conversation-ingress</c> → <c>conversation-reply</c> round trip: builds the
/// message exactly as the trusted edge will (message name and member as application properties,
/// a per-request reply session, the request DTO as the body), runs the real
/// <see cref="ConversationIngressHandler"/> against a live test Host, and returns the correlated reply.
/// </summary>
public sealed class InMemoryIngress(ConversationHostInstance host)
{
    public RecordingReplySender Replies { get; } = new();

    private ConversationIngressHandler Handler => new(host.Commands, Replies, host.Bodies);

    /// <summary>Sends a client request as the edge does (B9): a body-bearing request's chunks
    /// first, each awaited for its 202, then the converted ingress command.</summary>
    public async Task<ConversationReply> SendAsync<T>(string messageName, T body, JsonTypeInfo<T> type, Guid? member = null)
    {
        var sender = member ?? TestMembers.Owner;
        var converted = EdgeConversion.TryConvert(body!);
        if (converted is not null)
            await SendChunksAsync(converted, sender);
        var payload = converted?.Command ?? BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(body, type));
        var (result, reply) = await SendRawAsync(Message(payload, messageName, sender));
        Assert.Equal(ConversationIngressOutcome.Replied, result.Outcome);
        return reply!;
    }

    private async Task SendChunksAsync(EdgeConversion.Converted converted, Guid member)
    {
        foreach (var body in converted.Bodies)
        {
            foreach (var chunk in TestBodies.IngressChunks(body, converted.ConversationId, member))
            {
                var (result, reply) = await SendRawAsync(chunk);
                Assert.Equal(ConversationIngressOutcome.Replied, result.Outcome);
                Assert.Equal(202, reply!.Status);
            }
        }
    }

    /// <summary>Handles <paramref name="message"/> and returns the reply correlated to it, if any.</summary>
    public async Task<(ConversationIngressResult Result, ConversationReply? Reply)> SendRawAsync(ServiceBusReceivedMessage message)
    {
        var before = Replies.Sent.Count;
        var result = await Handler.HandleAsync(message, CancellationToken.None);
        // Only this delivery's replies: a resent chunk keeps its deterministic MessageId.
        var replies = Replies.Sent.Skip(before).Where(r => r.Correlation == message.MessageId).ToList();
        if (replies.Count == 0)
            return (result, null);
        var (session, _, reply) = Assert.Single(replies);
        Assert.Equal(message.ReplyToSessionId, session);
        return (result, reply);
    }

    public static ServiceBusReceivedMessage Message(BinaryData body, string? messageName, Guid? member, string? replySession = "")
    {
        var properties = new Dictionary<string, object>();
        if (messageName is not null) properties[ConversationBusProperties.MessageName] = messageName;
        if (member is { } m) properties[ConversationBusProperties.MemberId] = m.ToString();
        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: body,
            messageId: Guid.NewGuid().ToString("N"),
            replyToSessionId: replySession == "" ? Guid.NewGuid().ToString("N") : replySession,
            properties: properties);
    }

    public static T Body<T>(ConversationReply reply, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(reply.BodyJson ?? throw new InvalidOperationException($"Reply {reply.Status} has no body: {reply.Error}"), type)!;
}

/// <summary>
/// Commands as the edge sees them: sent through the real <see cref="ConversationIngressHandler"/>
/// and rendered the way ForgeAPI renders the reply (the Host has no HTTP command routes), so a
/// test keeps asserting a status code and a typed body.
/// </summary>
public static class CommandBus
{
    public static async Task<HttpResponseMessage> SendCommandAsync<T>(
        this ConversationHostInstance host, string messageName, T body, JsonTypeInfo<T> type, Guid? member = null) =>
        AsHttp(await new InMemoryIngress(host).SendAsync(messageName, body, type, member));

    public static HttpResponseMessage AsHttp(ConversationReply reply)
    {
        var json = reply.BodyJson ?? JsonSerializer.Serialize(reply.Error!, ConversationContractsJsonContext.Default.ConversationApiError);
        return new HttpResponseMessage((System.Net.HttpStatusCode)reply.Status)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
    }
}
