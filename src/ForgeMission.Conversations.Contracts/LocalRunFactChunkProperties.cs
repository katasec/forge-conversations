using System.Text;
using System.Text.Json;

namespace ForgeMission.Conversations.Contracts;

/// <summary>The metadata on a local fact chunk. The AMQP body carries the raw bytes.</summary>
public static class LocalRunFactChunkProperties
{
    public const int MaxPropertyBytes = 32 * 1024;
    public const int MaxIngressBytes = 256 * 1024;
    public const string MessageKind = ConversationBodyChunkProperties.MessageKind;
    public const string FactChunk = "localRunFactChunk";
    public const string ConversationId = ConversationBodyChunkProperties.ConversationId;
    public const string RunId = MissionContentChunkProperties.RunId;
    public const string Ordinal = "fact_ordinal";
    public const string FactHeader = "fact_header";
    public const string ChunkIndex = ConversationBodyChunkProperties.ChunkIndex;
    public const string ChunkCount = ConversationBodyChunkProperties.ChunkCount;

    public static Dictionary<string, object> Create(StageLocalRunFactChunk chunk) => new()
    {
        [ConversationBusProperties.MessageName] = ConversationMessageNames.StageLocalRunFactChunk,
        [MessageKind] = FactChunk,
        [ConversationId] = chunk.ConversationId.ToString("D"),
        [RunId] = chunk.RunId.ToString("D"),
        [Ordinal] = chunk.Ordinal,
        [FactHeader] = JsonSerializer.Serialize(chunk.FactHeader, ConversationContractsJsonContext.StrictLocalRun.LocalRunFactHeader),
        [ChunkIndex] = chunk.Index,
        [ChunkCount] = chunk.Count,
    };

    public static bool IsChunk(IReadOnlyDictionary<string, object> properties) =>
        properties.TryGetValue(MessageKind, out var kind) && kind is FactChunk ||
        properties.TryGetValue(ConversationBusProperties.MessageName, out var name) && name is ConversationMessageNames.StageLocalRunFactChunk;

    public static bool ExceedsLimits(IReadOnlyDictionary<string, object> properties, int byteLength) =>
        byteLength > ConversationBodyLimits.ChunkBytes ||
        properties.TryGetValue(FactHeader, out var value) && value is string json && Encoding.UTF8.GetByteCount(json) > MaxPropertyBytes;

    public static bool TryRead(IReadOnlyDictionary<string, object> properties, ReadOnlyMemory<byte> bytes,
        out StageLocalRunFactChunk chunk)
    {
        chunk = null!;
        if (ExceedsLimits(properties, bytes.Length) ||
            !properties.TryGetValue(MessageKind, out var kind) || kind is not FactChunk ||
            (properties.TryGetValue(ConversationBusProperties.MessageName, out var name) &&
                name is not ConversationMessageNames.StageLocalRunFactChunk) ||
            !MissionContentChunkProperties.TryGuid(properties, ConversationId, out var conversationId) ||
            !MissionContentChunkProperties.TryGuid(properties, RunId, out var runId) ||
            !TryInt(properties, Ordinal, out var ordinal) || ordinal <= 0 ||
            !TryInt(properties, ChunkIndex, out var index) || !TryInt(properties, ChunkCount, out var count) ||
            index < 0 || index >= count || ReadHeader(properties) is not { } header)
            return false;
        chunk = new(conversationId, runId, ordinal, header, index, count, bytes);
        return true;
    }

    private static LocalRunFactHeader? ReadHeader(IReadOnlyDictionary<string, object> properties)
    {
        if (!properties.TryGetValue(FactHeader, out var value) || value is not string json)
            return null;
        try
        {
            return JsonSerializer.Deserialize(json, ConversationContractsJsonContext.StrictLocalRun.LocalRunFactHeader);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryInt(IReadOnlyDictionary<string, object> properties, string name, out int result)
    {
        if (properties.TryGetValue(name, out var value) && value is int number)
        {
            result = number;
            return true;
        }
        result = 0;
        return false;
    }
}
