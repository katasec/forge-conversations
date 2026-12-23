using System.Security.Cryptography;
using System.Text;

namespace ForgeMission.Conversations.Contracts;

// Claim-check bodies (Phase 54 Task 8). Every string whose size a user, model or tool decides is a
// body: it is stored once in the Host-owned Blob container and travels between services as a
// ConversationBodyReference. Producers send a body as 1..N ordered chunk messages before the fact
// or command that references it. Client-facing events and snapshots keep their inline shape: the
// Host fills the text back in (hydration) when it serves them.

/// <summary>A reference to one stored body. <see cref="BodyId"/> is
/// <see cref="ConversationDeterministicIds.Body"/> of the owning fact or command and the field name,
/// so a retry always names the same blob. <see cref="Sha256"/> is 64 lowercase hex characters over
/// the UTF-8 bytes.</summary>
public sealed record ConversationBodyReference(Guid BodyId, int Utf8Bytes, string Sha256);

/// <summary>Fixed body bounds (B2, B6).</summary>
public static class ConversationBodyLimits
{
    /// <summary>The largest body any producer may send, enforced at intake.</summary>
    public const int MaxBodyBytes = 4 * 1024 * 1024;

    /// <summary>The largest chunk message body: fits the 256 KB Service Bus message cap without base64.</summary>
    public const int ChunkBytes = 192 * 1024;

    /// <summary>How many chunks carry a body of <paramref name="utf8Bytes"/>: at least one, so an
    /// empty body still travels as one empty chunk.</summary>
    public static int ChunkCount(int utf8Bytes) => utf8Bytes <= 0 ? 1 : (utf8Bytes + ChunkBytes - 1) / ChunkBytes;

    /// <summary>The exact length of chunk <paramref name="index"/> of a body of <paramref name="utf8Bytes"/>.</summary>
    public static int ChunkLength(int utf8Bytes, int index) =>
        Math.Max(0, Math.Min(ChunkBytes, utf8Bytes - index * ChunkBytes));
}

/// <summary>Application-property names on a body chunk message, on both the progress and the
/// ingress queue. A chunk's Service Bus body is the raw UTF-8 bytes of that chunk. Its
/// <c>MessageId</c> is the producer's choice and the Host never checks it (B6): the runner uses
/// <see cref="ConversationDeterministicIds.BodyChunk"/>; the edge uses a fresh id per chunk.</summary>
public static class ConversationBodyChunkProperties
{
    public const string MessageKind = "message_kind";
    public const string BodyChunk = "bodyChunk";
    public const string BodyId = "body_id";
    public const string ChunkIndex = "chunk_index";
    public const string ChunkCount = "chunk_count";
    public const string BodyBytes = "body_bytes";
    public const string BodySha256 = "body_sha256";

    /// <summary>Ingress chunks only: the conversation the body belongs to. Progress chunks use
    /// the message's <c>SessionId</c>.</summary>
    public const string ConversationId = "conversation_id";
}

/// <summary>The field names that, with an owner id, derive a <see cref="ConversationBodyReference.BodyId"/>.</summary>
public static class ConversationBodyFields
{
    public const string Text = "text";
    public const string Reason = "reason";
    public const string Goal = "goal";
    public const string Content = "content";
    public const string Arguments = "arguments";
    public const string Continuation = "continuation";
    public const string MissionInput = "missionInput";
    public const string MissionInputs = "mission-inputs";
    public const string MissionWorkspace = "mission-workspace";
    public const string MissionProducedFiles = "mission-produced-files";

    public const string LocalRunText = "local-run-text";
    public const string LocalRunReason = "local-run-reason";

    public static string LocalRunFact(LocalRunFactKind kind) =>
        kind is LocalRunFactKind.ModelFailed or LocalRunFactKind.StepFailed or LocalRunFactKind.RunFailed
            ? LocalRunReason : LocalRunText;
}

/// <summary>A body with its bytes, as a producer holds it before sending. Never serialized.</summary>
public sealed record ConversationBody(ConversationBodyReference Reference, ReadOnlyMemory<byte> Utf8);

/// <summary>One chunk message of a body, as a producer sends it. Never serialized.</summary>
public sealed record ConversationBodyChunk(Guid MessageId, int Index, int Count, ReadOnlyMemory<byte> Bytes);

/// <summary>Raw binary content on the existing ingress queue; never serialized as a JSON body.</summary>
public sealed record MissionContentChunkEnvelope(
    Guid ConversationId, Guid OwnerCommandId, string Slot, MissionContentReference Reference,
    int Index, int Count, ReadOnlyMemory<byte> Bytes);

/// <summary>The exact dependency-free AMQP schema shared by ForgeAPI and Host.</summary>
public static class MissionContentChunkProperties
{
    public const string MessageKind = ConversationBodyChunkProperties.MessageKind;
    public const string ContentChunk = "missionContentChunk";
    public const string ConversationId = ConversationBodyChunkProperties.ConversationId;
    public const string OwnerCommandId = "owner_command_id";
    public const string RunId = "run_id";
    public const string Slot = "slot";
    public const string ContentId = "content_id";
    public const string ContentBytes = "content_bytes";
    public const string ContentSha256 = "content_sha256";
    public const string ContentType = "content_type";
    public const string ContentKind = "content_kind";
    public const string ChunkIndex = ConversationBodyChunkProperties.ChunkIndex;
    public const string ChunkCount = ConversationBodyChunkProperties.ChunkCount;

    public static bool TryRead(IReadOnlyDictionary<string, object> properties, ReadOnlyMemory<byte> bytes,
        out MissionContentChunkEnvelope chunk)
    {
        chunk = null!;
        if (!properties.TryGetValue(MessageKind, out var kind) || kind is not ContentChunk ||
            !TryGuid(properties, ConversationId, out var conversation) ||
            !properties.TryGetValue(Slot, out var slot) || slot is not string slotText ||
            !TryReference(properties, out var reference) ||
            !TryGuid(properties, reference.Kind == MissionContentKind.Output ? RunId : OwnerCommandId, out var owner) ||
            !properties.TryGetValue(ChunkIndex, out var index) || index is not int indexValue ||
            !properties.TryGetValue(ChunkCount, out var count) || count is not int countValue)
            return false;
        chunk = new(conversation, owner, slotText, reference, indexValue, countValue, bytes);
        return true;
    }

    private static bool TryReference(IReadOnlyDictionary<string, object> properties, out MissionContentReference reference)
    {
        reference = null!;
        if (!TryGuid(properties, ContentId, out var id) ||
            !properties.TryGetValue(ContentBytes, out var length) || length is not long byteLength ||
            !properties.TryGetValue(ContentSha256, out var hash) || hash is not string sha256 ||
            !properties.TryGetValue(ContentType, out var type) || type is not string contentType ||
            !properties.TryGetValue(ContentKind, out var kind) || kind is not ("input" or "output"))
            return false;
        reference = new(id, byteLength, sha256, contentType, kind is "input" ? MissionContentKind.Input : MissionContentKind.Output);
        return true;
    }

    internal static bool TryGuid(IReadOnlyDictionary<string, object> properties, string name, out Guid id)
    {
        id = Guid.Empty;
        return properties.TryGetValue(name, out var raw) && raw is string text &&
            Guid.TryParse(text, out id) && id != Guid.Empty;
    }
}

/// <summary>Builds, chunks and compares bodies.</summary>
public static class ConversationBodies
{
    /// <summary>The Host's internal body query, read by forge-runner (B10).</summary>
    public const string RouteTemplate = "/conversations/{conversationId}/bodies/{bodyId}";

    public static string Route(Guid conversationId, Guid bodyId) => $"/conversations/{conversationId:N}/bodies/{bodyId:N}";

    /// <summary>The body of <paramref name="text"/> owned by <paramref name="ownerId"/>'s
    /// <paramref name="field"/>.</summary>
    public static ConversationBody Create(Guid ownerId, string field, string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        return new ConversationBody(Reference(ConversationDeterministicIds.Body(ownerId, field), utf8), utf8);
    }

    public static ConversationBodyReference Reference(Guid bodyId, ReadOnlySpan<byte> utf8) =>
        new(bodyId, utf8.Length, Sha256Hex(utf8));

    public static string Sha256Hex(ReadOnlySpan<byte> utf8) => Convert.ToHexStringLower(SHA256.HashData(utf8));

    /// <summary>The ordered chunk messages that carry <paramref name="body"/>.</summary>
    public static IEnumerable<ConversationBodyChunk> Chunks(ConversationBody body)
    {
        var count = ConversationBodyLimits.ChunkCount(body.Utf8.Length);
        for (var index = 0; index < count; index++)
        {
            var offset = index * ConversationBodyLimits.ChunkBytes;
            var bytes = body.Utf8.Slice(offset, ConversationBodyLimits.ChunkLength(body.Utf8.Length, index));
            yield return new ConversationBodyChunk(
                ConversationDeterministicIds.BodyChunk(body.Reference.BodyId, index), index, count, bytes);
        }
    }

    /// <summary>Two references name the same body content: same id, size and hash. Two nulls are the same.</summary>
    public static bool Same(ConversationBodyReference? left, ConversationBodyReference? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return left.BodyId == right.BodyId && left.Utf8Bytes == right.Utf8Bytes &&
            string.Equals(left.Sha256, right.Sha256, StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="reference"/> is well formed and within <see cref="ConversationBodyLimits.MaxBodyBytes"/>.</summary>
    public static bool IsValid(ConversationBodyReference? reference) =>
        reference is not null && reference.BodyId != Guid.Empty &&
        reference.Utf8Bytes is >= 0 and <= ConversationBodyLimits.MaxBodyBytes &&
        reference.Sha256 is { Length: 64 } hash && hash.All(IsLowerHex);

    private static bool IsLowerHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f');
}
