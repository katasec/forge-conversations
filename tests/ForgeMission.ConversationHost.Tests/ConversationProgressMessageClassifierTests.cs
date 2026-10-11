using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Messaging;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Pure classification tests — no grain, no Service Bus connection. Synthetic
/// <see cref="ServiceBusReceivedMessage"/> instances via <see cref="ServiceBusModelFactory"/>
/// (Phase 43.16 Task 8c).</summary>
public class ConversationProgressMessageClassifierTests
{
    [Fact]
    public void Output_chunk_uses_run_identity_and_preserves_raw_binary_bytes()
    {
        var chunk = OutputChunk(Guid.NewGuid(), Guid.NewGuid(), [0, 255, 128]);
        var classified = Assert.IsType<AddressableContentChunk>(ConversationProgressMessageClassifier.Classify(ContentMessage(chunk)));
        Assert.Equal(chunk.OwnerCommandId, classified.Chunk.OwnerCommandId);
        Assert.Equal(chunk.Reference, classified.Chunk.Reference);
        Assert.Equal(chunk.Bytes.ToArray(), classified.Chunk.Bytes.ToArray());
    }

    [Theory]
    [InlineData("session")]
    [InlineData("message")]
    [InlineData("count")]
    [InlineData("input")]
    public void Invalid_output_chunk_is_unaddressable(string fault)
    {
        var chunk = OutputChunk(Guid.NewGuid(), Guid.NewGuid(), [1, 2]);
        if (fault == "count") chunk = chunk with { Count = 2 };
        if (fault == "input") chunk = chunk with { Reference = chunk.Reference with { Kind = MissionContentKind.Input } };
        Assert.IsType<UnaddressableProgress>(ConversationProgressMessageClassifier.Classify(ContentMessage(chunk,
            fault == "session" ? Guid.NewGuid().ToString("N") : null,
            fault == "message" ? Guid.NewGuid().ToString("N") : null)));
    }

    internal static MissionContentChunkEnvelope OutputChunk(Guid conversation, Guid run, byte[] bytes)
    {
        var slot = "output/" + new string('a', 64) + "/1/result.bin";
        var reference = new MissionContentReference(ConversationDeterministicIds.Body(run, "mission-content/" + slot),
            bytes.LongLength, ConversationBodies.Sha256Hex(bytes), "application/octet-stream", MissionContentKind.Output);
        return new(conversation, run, slot, reference, 0, 1, bytes);
    }

    internal static ServiceBusReceivedMessage ContentMessage(MissionContentChunkEnvelope chunk, string? session = null, string? message = null) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(chunk.Bytes),
            sessionId: session ?? chunk.ConversationId.ToString("N"),
            messageId: message ?? ConversationDeterministicIds.BodyChunk(chunk.Reference.ContentId, chunk.Index).ToString("N"),
            properties: new Dictionary<string, object>
            {
                ["tenant_id"] = "dev", [MissionContentChunkProperties.MessageKind] = MissionContentChunkProperties.ContentChunk,
                [MissionContentChunkProperties.ConversationId] = chunk.ConversationId.ToString("N"),
                [MissionContentChunkProperties.RunId] = chunk.OwnerCommandId.ToString("N"), [MissionContentChunkProperties.Slot] = chunk.Slot,
                [MissionContentChunkProperties.ContentId] = chunk.Reference.ContentId.ToString("N"),
                [MissionContentChunkProperties.ContentBytes] = chunk.Reference.ByteLength, [MissionContentChunkProperties.ContentSha256] = chunk.Reference.Sha256,
                [MissionContentChunkProperties.ContentType] = chunk.Reference.ContentType, [MissionContentChunkProperties.ContentKind] = chunk.Reference.Kind == MissionContentKind.Output ? "output" : "input",
                [MissionContentChunkProperties.ChunkIndex] = chunk.Index, [MissionContentChunkProperties.ChunkCount] = chunk.Count,
            });

    private static ConversationProgress ValidProgress(Guid conversationId, Guid eventId) => new(
        eventId, conversationId, Guid.NewGuid(), ConversationEventKind.RunStatus, ConversationParticipant.Forge,
        null, null, null, null, null, null, null, ConversationRunStatus.Completed, DateTimeOffset.UtcNow);

    private static ServiceBusReceivedMessage RawMessage(string body, string? sessionId = null, string? messageId = null, IDictionary<string, object>? properties = null) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(body),
            messageId: messageId ?? Guid.NewGuid().ToString("N"),
            sessionId: sessionId ?? "kind-verifier-00000000-0000-0000-0000-000000000000",
            properties: properties ?? new Dictionary<string, object> { ["tenant_id"] = "dev" });

    [Fact]
    public void InvalidJsonBody_ClassifiesUnaddressable_InvalidJson()
    {
        // The exact real-incident shape: a raw, non-JSON kind-verifier-<uuid> probe body.
        var message = RawMessage("kind-verifier-8b6b3a8e-3f2b-4a9f-8f7b-2f7c1a2b3c4d");

        var classification = ConversationProgressMessageClassifier.Classify(message);

        var unaddressable = Assert.IsType<UnaddressableProgress>(classification);
        Assert.Equal(ConversationProgressUnaddressableCategory.InvalidJson, unaddressable.Category);
    }

    [Fact]
    public void NullJsonBody_ClassifiesUnaddressable_NullBody()
    {
        var message = RawMessage("null");

        var classification = ConversationProgressMessageClassifier.Classify(message);

        var unaddressable = Assert.IsType<UnaddressableProgress>(classification);
        Assert.Equal(ConversationProgressUnaddressableCategory.NullBody, unaddressable.Category);
    }

    [Fact]
    public void MissingTenantIdProperty_ClassifiesUnaddressable_MissingTenantProperty()
    {
        var conversationId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var progress = ValidProgress(conversationId, eventId);
        var body = System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        var message = RawMessage(body, sessionId: conversationId.ToString("N"), messageId: eventId.ToString("N"), properties: new Dictionary<string, object>());

        var classification = ConversationProgressMessageClassifier.Classify(message);

        var unaddressable = Assert.IsType<UnaddressableProgress>(classification);
        Assert.Equal(ConversationProgressUnaddressableCategory.MissingTenantProperty, unaddressable.Category);
    }

    [Fact]
    public void SessionIdMismatch_ClassifiesUnaddressable_SessionIdMismatch()
    {
        var conversationId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var progress = ValidProgress(conversationId, eventId);
        var body = System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        var message = RawMessage(body, sessionId: Guid.NewGuid().ToString("N"), messageId: eventId.ToString("N"));

        var classification = ConversationProgressMessageClassifier.Classify(message);

        var unaddressable = Assert.IsType<UnaddressableProgress>(classification);
        Assert.Equal(ConversationProgressUnaddressableCategory.SessionIdMismatch, unaddressable.Category);
    }

    [Fact]
    public void MessageIdMismatch_ClassifiesUnaddressable_MessageIdMismatch()
    {
        var conversationId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var progress = ValidProgress(conversationId, eventId);
        var body = System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        var message = RawMessage(body, sessionId: conversationId.ToString("N"), messageId: Guid.NewGuid().ToString("N"));

        var classification = ConversationProgressMessageClassifier.Classify(message);

        var unaddressable = Assert.IsType<UnaddressableProgress>(classification);
        Assert.Equal(ConversationProgressUnaddressableCategory.MessageIdMismatch, unaddressable.Category);
    }

    [Fact]
    public void ValidEnvelope_ClassifiesAddressable()
    {
        var conversationId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var progress = ValidProgress(conversationId, eventId);
        var body = System.Text.Json.JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        var message = RawMessage(body, sessionId: conversationId.ToString("N"), messageId: eventId.ToString("N"));

        var classification = ConversationProgressMessageClassifier.Classify(message);

        var addressable = Assert.IsType<AddressableProgress>(classification);
        Assert.Equal("dev", addressable.TenantId);
        Assert.Equal(eventId, addressable.Progress.EventId);
    }
}
