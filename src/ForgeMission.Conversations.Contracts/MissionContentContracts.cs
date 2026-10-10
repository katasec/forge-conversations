using System.Text.Json.Serialization;

namespace ForgeMission.Conversations.Contracts;

// Binary mission content vocabulary. The Host later validates ownership, integrity and adoption;
// these values neither authorize reads nor register a transport route.
public enum MissionContentKind
{
    [JsonStringEnumMemberName("input")] Input = 0,
    [JsonStringEnumMemberName("output")] Output = 1,
}

public sealed record MissionContentReference(
    Guid ContentId, long ByteLength, string Sha256,
    string ContentType, MissionContentKind Kind);

public sealed record MissionNamedInputs(
    Dictionary<string, string> Strings,
    Dictionary<string, MissionContentReference> Artifacts);

public sealed record MissionWorkspaceDescription(string[] Roots);

public sealed record StageMissionContentChunkRequest(
    Guid ConversationId, Guid OwnerCommandId, string Slot,
    MissionContentReference Reference, int Index, int Count, byte[] Bytes);

public sealed record GetMissionContentRequest(Guid ConversationId, Guid ContentId);

public static class MissionContentLimits
{
    public const int MaxContentBytes = 100 * 1024 * 1024;
    public const int MaxInputCount = 32;
    public const int MaxInputBytes = 100 * 1024 * 1024;
    public const int MaxDescriptorBytes = 32 * 1024;
}
