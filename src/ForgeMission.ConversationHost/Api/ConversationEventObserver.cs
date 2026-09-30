using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Api;

/// <summary>
/// This Host's grain observer for one conversation (Phase 54 F1): turns each notified batch into
/// rows and hands them to the local hub. Orleans delivers one call at a time per observer.
/// </summary>
internal sealed class ConversationEventObserver(Action<ConversationEventRow> publish) : IConversationEventObserver
{
    public Task OnEventsAsync(ConversationEventBatch batch)
    {
        for (var i = 0; i < batch.EventJson.Length; i++)
            publish(new ConversationEventRow(DeserializeEvent(batch.EventJson[i]), ConversationBodyJson.DeserializeEvent(batch.BodiesJson[i])));
        return Task.CompletedTask;
    }

    private static ConversationEvent DeserializeEvent(string json) =>
        JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)
        ?? throw new InvalidOperationException("Observed EventJson deserialized to null.");
}
