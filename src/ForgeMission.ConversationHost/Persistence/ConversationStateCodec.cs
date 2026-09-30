using System.Text.Json;
using ForgeMission.ConversationHost.Grains;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>The <c>s-state</c> payload encoding and the one way to compute a next state from a
/// confirmed state and its transitions — shared by the grain's pre-validation and the store's commit,
/// so both size and write exactly what Orleans will confirm.</summary>
internal static class ConversationStateCodec
{
    public static ConversationState NextState(ConversationState confirmed, IReadOnlyList<ConversationTransition> updates)
    {
        var next = Deserialize(Serialize(confirmed));
        foreach (var update in updates)
            next.Apply(update);
        return next;
    }

    public static byte[] Serialize(ConversationState state) =>
        JsonSerializer.SerializeToUtf8Bytes(state, ConversationStateJsonContext.Default.ConversationState);

    public static ConversationState Deserialize(byte[] json) =>
        JsonSerializer.Deserialize(json, ConversationStateJsonContext.Default.ConversationState)
        ?? throw new InvalidOperationException("Stored conversation state deserialized to null.");
}
