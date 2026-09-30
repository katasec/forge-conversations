using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>
/// The one place a stored body becomes client-facing text again (Phase 54 Task 8, B11). Every
/// serving point — the events route, SSE replay and live, snapshots and the evaluation projection,
/// Project run history, and the hands work query — passes its event, snapshot or work item through
/// here, so the client-facing <see cref="ConversationEvent"/> JSON is unchanged. A missing or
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
            ToolRequest = @event.ToolRequest is { } request && slots.ToolArguments is { } arguments
                ? request with { Arguments = await JsonAsync(address, arguments, ct) }
                : @event.ToolRequest,
            ToolResult = @event.ToolResult is { } result && slots.ToolContent is { } content
                ? result with { Content = await bodies.ReadAsync(address, content, ct) }
                : @event.ToolResult,
            MissionHandsRequest = @event.MissionHandsRequest is { } hands && slots.HandsArguments is { } handsArguments
                ? hands with { Arguments = await JsonAsync(address, handsArguments, ct) }
                : @event.MissionHandsRequest,
        };
    }

    public async Task<ConversationSnapshot> HydrateAsync(
        ConversationAddress address, ConversationSnapshot snapshot, ConversationSnapshotBodies? slots, CancellationToken ct)
    {
        if (slots is null)
            return snapshot;
        return snapshot with
        {
            EvaluationSummary = await TextOrAsync(address, slots.EvaluationSummary, snapshot.EvaluationSummary, ct),
            EvaluationReason = await TextOrAsync(address, slots.EvaluationReason, snapshot.EvaluationReason, ct),
        };
    }

    /// <summary>The hands work item with its request's arguments read from <paramref name="arguments"/>.</summary>
    public async Task<MissionHandsWorkItem> HydrateAsync(
        ConversationAddress address, MissionHandsWorkItem item, ConversationBodyReference? arguments, CancellationToken ct) =>
        item.Request is { } request && arguments is not null
            ? item with { Request = request with { Arguments = await JsonAsync(address, arguments, ct) } }
            : item;

    /// <summary>The text of <paramref name="reference"/>, or null when there is none.</summary>
    public async Task<string?> TextAsync(ConversationAddress address, ConversationBodyReference? reference, CancellationToken ct) =>
        reference is null ? null : await bodies.ReadAsync(address, reference, ct);

    private async Task<string?> TextOrAsync(ConversationAddress address, ConversationBodyReference? reference, string? inline, CancellationToken ct) =>
        reference is null ? inline : await bodies.ReadAsync(address, reference, ct);

    private async Task<JsonElement> JsonAsync(ConversationAddress address, ConversationBodyReference reference, CancellationToken ct) =>
        ParseArguments(await bodies.ReadAsync(address, reference, ct), reference);

    /// <summary>Arguments bodies are JSON by contract; intake verifies it before anything is stored.</summary>
    public static JsonElement ParseArguments(string text, ConversationBodyReference reference)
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
