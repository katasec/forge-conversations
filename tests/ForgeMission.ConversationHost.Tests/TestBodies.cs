using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Stores and reads claim-check bodies the way producers and the Host do (Phase 54 Task 8),
/// and builds the chunk messages a producer sends.</summary>
public static class TestBodies
{
    /// <summary>Stages <paramref name="text"/> in chunks as <paramref name="ownerId"/>'s
    /// <paramref name="field"/> body, commits it, and returns its reference.</summary>
    public static async Task<ConversationBodyReference> PutAsync(
        this ConversationHostInstance host, ConversationAddress address, Guid ownerId, string field, string text)
    {
        var body = ConversationBodies.Create(ownerId, field, text);
        await StageAsync(host.Bodies, address, body);
        var result = await host.Bodies.CommitAsync(address, body.Reference, default);
        Assert.Equal(BodyCommitOutcome.Committed, result.Outcome);
        return body.Reference;
    }

    /// <summary>The text body of a progress fact.</summary>
    public static Task<ConversationBodyReference> TextAsync(this ConversationHostInstance host, ConversationAddress address, Guid eventId, string text) =>
        host.PutAsync(address, eventId, ConversationBodyFields.Text, text);

    public static async Task StageAsync(IConversationBodyStore store, ConversationAddress address, ConversationBody body)
    {
        foreach (var chunk in ConversationBodies.Chunks(body))
            await store.StageAsync(address, body.Reference.BodyId, chunk.Index, chunk.Bytes, default);
    }

    public static Task<string> ReadAsync(this ConversationHostInstance host, ConversationAddress address, ConversationBodyReference reference) =>
        host.Bodies.ReadAsync(address, reference, default);

    /// <summary>The ingress chunk messages that carry <paramref name="body"/>, as the edge sends them.</summary>
    public static IEnumerable<ServiceBusReceivedMessage> IngressChunks(ConversationBody body, Guid conversationId, Guid member) =>
        ConversationBodies.Chunks(body).Select(chunk => ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromBytes(chunk.Bytes),
            messageId: chunk.MessageId.ToString("N"),
            replyToSessionId: Guid.NewGuid().ToString("N"),
            properties: ChunkProperties(body, chunk, new Dictionary<string, object>
            {
                [ConversationBusProperties.MemberId] = member.ToString(),
                [ConversationBodyChunkProperties.ConversationId] = conversationId.ToString("N"),
            })));

    public static IEnumerable<ServiceBusReceivedMessage> LocalFactChunks(
        ConversationBody body, AppendLocalRunFactIngress request, Guid member) =>
        ConversationBodies.Chunks(body).Select(chunk => LocalFactChunkMessage(
            new(request.ConversationId, request.RunId, request.Ordinal, request.FactHeader, chunk.Index, chunk.Count, chunk.Bytes), member));

    public static ServiceBusReceivedMessage LocalFactChunkMessage(StageLocalRunFactChunk chunk, Guid? member,
        Action<Dictionary<string, object>>? change = null)
    {
        var properties = LocalRunFactChunkProperties.Create(chunk);
        if (member is { } id)
            properties[ConversationBusProperties.MemberId] = id.ToString("D");
        change?.Invoke(properties);
        return ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromBytes(chunk.Bytes),
            messageId: Guid.NewGuid().ToString("N"), replyToSessionId: Guid.NewGuid().ToString("N"), properties: properties);
    }

    public static Dictionary<string, object> ChunkProperties(ConversationBody body, ConversationBodyChunk chunk, Dictionary<string, object> envelope)
    {
        envelope[ConversationBodyChunkProperties.MessageKind] = ConversationBodyChunkProperties.BodyChunk;
        envelope[ConversationBodyChunkProperties.BodyId] = body.Reference.BodyId.ToString("N");
        envelope[ConversationBodyChunkProperties.ChunkIndex] = chunk.Index;
        envelope[ConversationBodyChunkProperties.ChunkCount] = chunk.Count;
        envelope[ConversationBodyChunkProperties.BodyBytes] = body.Reference.Utf8Bytes;
        envelope[ConversationBodyChunkProperties.BodySha256] = body.Reference.Sha256;
        return envelope;
    }
}

/// <summary>
/// Grain-level body helpers: store the bodies a producer would already have sent, and hydrate
/// what the grain returns, against the shared Azurite store without a Host.
/// </summary>
public static class FixtureBodies
{
    public static IConversationBodyStore BodyStore(this AzuriteFixture fixture) =>
        new AzureBlobConversationBodyStore(new BlobServiceClient(fixture.ConnectionString),
            new ConversationStorageOptions { ConnectionString = fixture.ConnectionString });

    /// <summary>Stores <paramref name="text"/> and returns its reference. A body already stored
    /// under the same id with other content keeps the first content (the Host's create-only rule).</summary>
    public static async Task<ConversationBodyReference> BodyAsync(this AzuriteFixture fixture, ConversationAddress address, string text,
        Guid? owner = null, string field = ConversationBodyFields.Text)
    {
        var body = ConversationBodies.Create(owner ?? Guid.NewGuid(), field, text);
        await fixture.StoreAsync(address, body);
        return body.Reference;
    }

    /// <summary>A stored body's reference as grain inputs carry it (JSON).</summary>
    public static async Task<string> BodyJsonAsync(this AzuriteFixture fixture, ConversationAddress address, string text) =>
        ConversationBodyJson.Serialize(await fixture.BodyAsync(address, text))!;

    public static async Task StoreAsync(this AzuriteFixture fixture, ConversationAddress address, ConversationBody body)
    {
        var store = fixture.BodyStore();
        await TestBodies.StageAsync(store, address, body);
        await store.CommitAsync(address, body.Reference, default);
    }

    public static Task<string> ReadBodyAsync(this AzuriteFixture fixture, ConversationAddress address, ConversationBodyReference reference) =>
        fixture.BodyStore().ReadAsync(address, reference, default);

    /// <summary>The events of a grain batch as a client sees them.</summary>
    public static async Task<List<ConversationEvent>> HydrateAsync(this AzuriteFixture fixture, ConversationAddress address, ConversationEventBatch batch)
    {
        var hydrator = new ConversationBodyHydrator(fixture.BodyStore());
        var events = new List<ConversationEvent>();
        for (var i = 0; i < batch.EventJson.Length; i++)
            events.Add(await hydrator.HydrateAsync(address,
                JsonSerializer.Deserialize(batch.EventJson[i], ConversationContractsJsonContext.Default.ConversationEvent)!,
                ConversationBodyJson.DeserializeEvent(batch.BodiesJson[i]), default));
        return events;
    }

}

/// <summary>
/// The edge's conversion (B9) of a client request into the ingress command it sends after the
/// request's body chunks. Null for a command that carries no body: it travels unchanged.
/// </summary>
public static class EdgeConversion
{
    public sealed record Converted(BinaryData Command, Guid ConversationId, ConversationBody[] Bodies,
        AppendLocalRunFactIngress? LocalFact = null);

    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;

    public static Converted? TryConvert(object request) => request switch
    {
        SubmitMissionTurnRequest r => Of(ConversationIngressBodies.SubmitMissionTurn(r)!, Json.SubmitMissionTurnIngress),
        AppendLocalRunFactRequest r => LocalFact(ConversationIngressBodies.AppendLocalRunFact(r)!),
        _ => null,
    };

    private static Converted Of<T>(ConversationIngressExtraction<T> extraction, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        new(BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(extraction.Command, type)), extraction.ConversationId, extraction.Bodies);

    private static Converted LocalFact(ConversationIngressExtraction<AppendLocalRunFactIngress> extraction) =>
        Of(extraction, ConversationContractsJsonContext.StrictLocalRun.AppendLocalRunFactIngress) with { LocalFact = extraction.Command };
}
