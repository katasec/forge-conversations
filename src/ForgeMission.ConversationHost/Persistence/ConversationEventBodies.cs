using System.Text.Json;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>
/// The body slots of one stored <see cref="ConversationEvent"/> (Phase 54 Task 8): kept in the
/// event and receipt rows' <c>Bodies</c> column. The row's <c>EventJson</c> keeps the client shape
/// with each body field left empty; <c>ConversationBodyHydrator</c> fills them back in. Forge-authored
/// fixed text is not a body and stays inline in <c>EventJson</c>.
/// </summary>
public sealed record ConversationEventBodies(
    ConversationBodyReference? Text = null,
    ConversationBodyReference? Reason = null,
    ConversationBodyReference? HandsArguments = null)
{
    public bool IsEmpty => Text is null && Reason is null && HandsArguments is null;
}

/// <summary>One stored event with its body slots, as the store reads it and the grain publishes it.</summary>
public sealed record ConversationEventRow(ConversationEvent Event, ConversationEventBodies? Bodies);

/// <summary>The one JSON encoding of body slots and references inside the Host (rows, state,
/// grain inputs).</summary>
public static class ConversationBodyJson
{
    public static string? Serialize(ConversationEventBodies? bodies) =>
        bodies is null || bodies.IsEmpty ? null : JsonSerializer.Serialize(bodies, ConversationStateJsonContext.Default.ConversationEventBodies);

    public static ConversationEventBodies? DeserializeEvent(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize(json, ConversationStateJsonContext.Default.ConversationEventBodies);

    public static string? Serialize(ConversationBodyReference? reference) =>
        reference is null ? null : JsonSerializer.Serialize(reference, ConversationContractsJsonContext.Default.ConversationBodyReference);

    public static ConversationBodyReference? Reference(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationBodyReference);
}
