using System.Globalization;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Messaging;

/// <summary>A body chunk message's validated envelope.</summary>
public sealed record ConversationBodyChunkEnvelope(Guid BodyId, int Index, int Count, int BodyBytes, ReadOnlyMemory<byte> Bytes);

/// <summary>
/// The one reader of a body chunk message (Phase 54 Task 8, B6), shared by the progress and
/// ingress consumers. A chunk is valid only when every property is present and consistent: the
/// count matches the body size, the index is in range, and the bytes are exactly that chunk's
/// length. The <c>MessageId</c> is the producer's choice and never checked (B6, amended): the runner
/// uses <see cref="ConversationDeterministicIds.BodyChunk"/> so the broker drops a resend, while the
/// edge uses a fresh id so a client retry is not dropped by ingress duplicate detection. Put Block
/// (block id = index) makes any resend harmless.
/// </summary>
public static class ConversationBodyChunkMessage
{
    public static bool IsChunk(IReadOnlyDictionary<string, object> properties) =>
        properties.TryGetValue(ConversationBodyChunkProperties.MessageKind, out var kind) &&
        kind as string == ConversationBodyChunkProperties.BodyChunk;

    public static ConversationBodyChunkEnvelope? TryRead(IReadOnlyDictionary<string, object> properties, ReadOnlyMemory<byte> bytes)
    {
        if (!TryGuid(properties, ConversationBodyChunkProperties.BodyId, out var bodyId) ||
            !TryInt(properties, ConversationBodyChunkProperties.ChunkIndex, out var index) ||
            !TryInt(properties, ConversationBodyChunkProperties.ChunkCount, out var count) ||
            !TryInt(properties, ConversationBodyChunkProperties.BodyBytes, out var bodyBytes) ||
            !properties.TryGetValue(ConversationBodyChunkProperties.BodySha256, out var hash))
            return null;

        var reference = new ConversationBodyReference(bodyId, bodyBytes, hash as string ?? string.Empty);
        var consistent = ConversationBodies.IsValid(reference) &&
            count == ConversationBodyLimits.ChunkCount(bodyBytes) && index >= 0 && index < count &&
            bytes.Length == ConversationBodyLimits.ChunkLength(bodyBytes, index);
        return consistent ? new ConversationBodyChunkEnvelope(bodyId, index, count, bodyBytes, bytes) : null;
    }

    public static bool TryGuid(IReadOnlyDictionary<string, object> properties, string name, out Guid value)
    {
        value = Guid.Empty;
        return properties.TryGetValue(name, out var raw) && Guid.TryParse(raw?.ToString(), out value) && value != Guid.Empty;
    }

    private static bool TryInt(IReadOnlyDictionary<string, object> properties, string name, out int value)
    {
        value = 0;
        return properties.TryGetValue(name, out var raw) && raw switch
        {
            int i => (value = i) == i,
            long l when l is >= int.MinValue and <= int.MaxValue => (value = (int)l) == l,
            string s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }
}
