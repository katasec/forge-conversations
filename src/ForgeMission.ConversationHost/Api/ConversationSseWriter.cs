using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ForgeMission.ConversationHost.Api;

/// <summary>
/// Owns SSE response framing and the replay/live handoff for
/// <c>GET /conversations/{conversationId}/events</c> (Task 6). Table remains the recovery source:
/// a Host restart, a lost observer, a full client channel, and an ordinary network disconnect are all
/// reconnect conditions, never data loss.
///
/// Fixed ordering, carrying one local <c>cursor</c> starting at the caller's requested
/// <c>after</c>: (1) read and emit durable Table events with <c>Sequence &gt; cursor</c>, advancing
/// <c>cursor</c> after each; (2) subscribe to the address's hub BEFORE the final catch-up; (3) read
/// and emit durable events after the new cursor again, skipping anything already emitted; (4) drain
/// the subscription under the gap rule below. Subscribing waits until this Host's observer is on the
/// grain (Phase 54 F1), so the second read is also the first catch-up; each later catch-up item
/// (sent after every 30 s resubscribe, F2) replays the Table from the cursor the same way. The first replay supplies history;
/// subscribing before the second read closes the append race (an event appended between step 1 and
/// the subscribe would otherwise never publish to a not-yet-existing subscription); the second
/// durable read closes the subscribe race (an event appended between subscribe and the second read
/// would otherwise arrive only via the live channel, which this second read already covers); the
/// cursor removes the harmless duplicate an append landing in both sources could otherwise produce.
///
/// Gap rule (Phase 54 E5): sequences are contiguous, so a live event is written only when it is
/// <c>cursor + 1</c>. One at or below the cursor is skipped. One further ahead means a publish was
/// missed (an ambiguous commit publishes nothing), so the missing range is replayed from the Table
/// first; writing it directly would move the reader's <c>id:</c> past an event it never received,
/// and a reconnect would never replay it. If the Table still lacks the live event, the stream ends
/// and the client reconnects from its last <c>id:</c>.
///
/// Live-only deltas (Phase 53.8): written only when the reader asked for them and only when the
/// delta's sequence equals the cursor (it belongs after the last event this reader has seen). A
/// delta never advances the cursor and has no <c>id:</c> line, so a reconnect resumes from the last
/// durable event. A redelivered delta (same <c>EventId</c>, Phase 54 F4) is written once per
/// connection: the writer remembers its last 128 written delta ids.
///
/// Bodies (Phase 54 Task 8): replayed and live rows carry body references; each event is hydrated
/// before it is written, so the client sees the unchanged event JSON. A body that cannot be read
/// ends the stream (logged); the client reconnects from its last <c>id:</c>.
/// </summary>
public sealed class ConversationSseWriter(
    IConversationEventStore eventStore, IConversationEventFeed feed, ConversationBodyHydrator hydrator,
    ILogger<ConversationSseWriter> logger)
{
    public async Task WriteAsync(HttpResponse response, ConversationAddress address, long after, bool includeDeltas, CancellationToken ct)
    {
        response.Headers.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        // StartAsync only commits the headers; Kestrel sends them on the first flush. Flush now so a
        // client using HttpCompletionOption.ResponseHeadersRead (and ForgeAPI's proxy, which
        // forwards headers only once ours arrive) gets 200 on an idle conversation, not with the
        // first event (Phase 57 S1).
        await response.StartAsync(ct);
        await response.Body.FlushAsync(ct);

        try
        {
            await StreamAsync(response, address, after, includeDeltas, ct);
        }
        catch (ConversationBodyUnavailableException ex)
        {
            logger.LogError(ex, "SSE for {Address} ended: a stored body could not be read.", address.PartitionKey);
        }
    }

    private const int RecentDeltaCapacity = 128;

    private async Task StreamAsync(HttpResponse response, ConversationAddress address, long after, bool includeDeltas, CancellationToken ct)
    {
        var cursor = await ReplayDurableEventsAsync(response, address, after, ct);

        await using var subscription = await feed.SubscribeAsync(address, ct);

        cursor = await ReplayDurableEventsAsync(response, address, cursor, ct);

        var writtenDeltas = new RecentIds(RecentDeltaCapacity);
        await foreach (var item in subscription.Reader.ReadAllAsync(ct))
        {
            if (item.IsCatchUp)
            {
                cursor = await ReplayDurableEventsAsync(response, address, cursor, ct);
                continue;
            }

            var row = item.Row!;
            var @event = row.Event;
            if (@event.Kind == ConversationEventKind.ParticipantDelta)
            {
                if (includeDeltas && @event.Sequence == cursor && writtenDeltas.Add(@event.EventId))
                    await WriteDeltaAsync(response, @event, ct);
                continue;
            }

            if (@event.Sequence <= cursor)
                continue; // Already emitted by a durable read — harmless overlap.

            if (@event.Sequence > cursor + 1)
            {
                cursor = await ReplayDurableEventsAsync(response, address, cursor, ct);
                if (@event.Sequence > cursor)
                {
                    LogUnreplayableGap(address, cursor, @event.Sequence);
                    return; // Never write past a gap; the client reconnects and the Table replays.
                }
                continue; // The replay covered this event.
            }

            await WriteEventAsync(response, await hydrator.HydrateAsync(address, row, ct), ct);
            cursor = @event.Sequence;
        }
    }

    private void LogUnreplayableGap(ConversationAddress address, long cursor, long liveSequence) =>
        logger.LogWarning(
            "SSE gap the Table cannot fill for {Address}: cursor {Cursor}, live sequence {LiveSequence}; ending the stream.",
            address.PartitionKey, cursor, liveSequence);

    /// <summary>Trusts <see cref="IConversationEventStore.ReadAfterAsync"/>'s own postcondition
    /// (strictly <c>Sequence &gt; after</c>, ascending) rather than re-checking it here.</summary>
    private async Task<long> ReplayDurableEventsAsync(HttpResponse response, ConversationAddress address, long after, CancellationToken ct)
    {
        var cursor = after;
        await foreach (var row in eventStore.ReadAfterAsync(address, after, ct))
        {
            await WriteEventAsync(response, await hydrator.HydrateAsync(address, row, ct), ct);
            cursor = row.Event.Sequence;
        }
        return cursor;
    }

    private static async Task WriteEventAsync(HttpResponse response, ConversationEvent @event, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(@event, ConversationContractsJsonContext.Default.ConversationEvent);
        await response.WriteAsync($"event: conversation-event\nid: {@event.Sequence}\ndata: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    private static async Task WriteDeltaAsync(HttpResponse response, ConversationEvent delta, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(delta, ConversationContractsJsonContext.Default.ConversationEvent);
        await response.WriteAsync($"event: conversation-event\ndata: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    /// <summary>A fixed-size, first-in-first-out set of ids: the per-connection delta dedupe (F4).</summary>
    private sealed class RecentIds(int capacity)
    {
        private readonly HashSet<Guid> _ids = [];
        private readonly Queue<Guid> _order = new();

        public bool Add(Guid id)
        {
            if (!_ids.Add(id))
                return false;
            _order.Enqueue(id);
            if (_order.Count > capacity)
                _ids.Remove(_order.Dequeue());
            return true;
        }
    }
}
