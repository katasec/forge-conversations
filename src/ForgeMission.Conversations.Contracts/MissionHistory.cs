using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ForgeMission.Conversations.Contracts;

// Mission Conversation history (Phase 58, Contracts 0.8.0). The Host owns this format: the
// MissionInput body of a turn's command holds the conversation's EARLIER turns as one message per
// turn side, oldest first. The new message is never in it; it stays in ConversationCommand.Goal.

/// <summary>The earlier turns of a Mission Conversation, oldest first. Roles alternate, starting
/// with <see cref="MissionHistoryRole.User"/>; a turn with no reply ends with a placeholder
/// assistant message such as <c>(no reply: run failed)</c>.</summary>
public sealed record MissionHistory(IReadOnlyList<MissionHistoryMessage> Messages);

/// <summary>One side of one earlier turn: exactly what the user or the experts wrote.</summary>
public sealed record MissionHistoryMessage(MissionHistoryRole Role, string Text);

/// <summary>Who wrote a <see cref="MissionHistoryMessage"/>.</summary>
public enum MissionHistoryRole
{
    [JsonStringEnumMemberName("user")]      User,
    [JsonStringEnumMemberName("assistant")] Assistant,
}

/// <summary>The one serialized form of a <see cref="MissionHistory"/> body. Text is written as
/// UTF-8 characters, not <c>\uXXXX</c> escapes, so non-Latin text costs no more of the Host's
/// history budget than its own bytes. The body is never embedded in HTML, so the relaxed escaping
/// is safe; it is a fixed choice, not a setting.</summary>
public static class MissionHistoryJson
{
    private static readonly JsonTypeInfo<MissionHistory> TypeInfo = CreateTypeInfo();

    public static string Serialize(MissionHistory history) => JsonSerializer.Serialize(history, TypeInfo);

    public static MissionHistory? Deserialize(string json) => JsonSerializer.Deserialize(json, TypeInfo);

    private static JsonTypeInfo<MissionHistory> CreateTypeInfo()
    {
        var options = new JsonSerializerOptions(ConversationContractsJsonContext.Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        return (JsonTypeInfo<MissionHistory>)options.GetTypeInfo(typeof(MissionHistory));
    }
}
