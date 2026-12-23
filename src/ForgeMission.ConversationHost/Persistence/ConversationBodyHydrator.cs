using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>
/// The one place a stored body becomes client-facing text again (Phase 54 Task 8, B11). Every
/// event read and SSE use it to preserve the client-facing <see cref="ConversationEvent"/> JSON.
/// A missing or
/// mismatched body throws <see cref="ConversationBodyUnavailableException"/>; nothing is served half-filled.
/// </summary>
public sealed class ConversationBodyHydrator(IConversationBodyStore bodies)
{
    public Task<ConversationEvent> HydrateAsync(ConversationAddress address, ConversationEventRow row, CancellationToken ct) =>
        HydrateAsync(address, row.Event, row.Bodies, ct);

    public async Task<ConversationEvent> HydrateAsync(
        ConversationAddress address, ConversationEvent @event, ConversationEventBodies? slots, CancellationToken ct)
    {
        if (slots is null || slots.IsEmpty)
            return @event;

        return @event with
        {
            Text = await TextOrAsync(address, slots.Text, @event.Text, ct),
            Reason = await TextOrAsync(address, slots.Reason, @event.Reason, ct),
            MissionHandsRequest = @event.MissionHandsRequest is { } hands && slots.HandsArguments is { } handsArguments
                ? hands with { Arguments = await JsonAsync(address, handsArguments, ct) }
                : @event.MissionHandsRequest,
        };
    }

    private async Task<string?> TextOrAsync(ConversationAddress address, ConversationBodyReference? reference, string? inline, CancellationToken ct) =>
        reference is null ? inline : await bodies.ReadAsync(address, reference, ct);

    private async Task<JsonElement> JsonAsync(ConversationAddress address, ConversationBodyReference reference, CancellationToken ct) =>
        ParseArguments(await bodies.ReadAsync(address, reference, ct), reference);

    private static JsonElement ParseArguments(string text, ConversationBodyReference reference)
    {
        try
        {
            return JsonSerializer.Deserialize(text, ConversationContractsJsonContext.Default.JsonElement);
        }
        catch (JsonException)
        {
            throw new ConversationBodyUnavailableException($"Arguments body {reference.BodyId} is not JSON.");
        }
    }
}
