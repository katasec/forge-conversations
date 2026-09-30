using Orleans;
using Orleans.Concurrency;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>
/// One Host process's live listener for one conversation (Phase 54 F1). Each Host keeps one per
/// conversation its SSE readers follow and subscribes it on <see cref="IConversationGrain"/>; the
/// grain notifies it after every confirmed commit and for every live-only delta. Rows carry body
/// references (Task 8 B11); the SSE writer hydrates them.
/// </summary>
public interface IConversationEventObserver : IGrainObserver
{
    /// <summary>One-way: the grain never waits for a Host. A lost call is repaired by the Host's
    /// periodic resubscribe and Table catch-up (F2).</summary>
    [OneWay]
    Task OnEventsAsync(ConversationEventBatch batch);
}
