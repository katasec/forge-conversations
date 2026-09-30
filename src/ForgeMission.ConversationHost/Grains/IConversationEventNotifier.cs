using System.Threading.Channels;
using ForgeMission.ConversationHost.Persistence;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>
/// Narrow, grain-owned, post-durability live-notification seam (Task 6). This is <b>not</b>
/// transcript storage and <b>not</b> an Orleans Stream — <c>ConversationGrain</c> publishes only
/// the events of a transition Orleans has confirmed as committed (Phase 54, D11); notifier failure or an absent subscriber must never change the grain transition, its
/// outbox, or a Service Bus acknowledgement. The SSE writer is the only consumer. The one exception to
/// "post-durability" is a live-only <c>ParticipantDelta</c> (Phase 53.8), which is never stored and
/// carries the last durable sequence rather than a new one. Rows carry body references (Phase 54
/// Task 8); the SSE writer hydrates them.
/// </summary>
public interface IConversationEventNotifier
{
    IConversationEventSubscription Subscribe(ConversationAddress address);

    /// <summary>Must never await a slow or absent subscriber — publishing is fire-and-forget from
    /// the grain's perspective. An ambiguous commit publishes nothing; a client catches up from the
    /// Table by sequence.</summary>
    void Publish(ConversationAddress address, ConversationEventRow row);
}

/// <summary>One live subscription to one conversation's post-durability event stream, backed by a
/// fixed bounded channel. A full channel marks the subscription stale and completes it rather than
/// blocking the publisher or growing unbounded.</summary>
public interface IConversationEventSubscription : IAsyncDisposable
{
    ChannelReader<ConversationEventRow> Reader { get; }
}
