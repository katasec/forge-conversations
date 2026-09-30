using System.Threading.Channels;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;

namespace ForgeMission.ConversationHost.Api;

/// <summary>
/// This Host's live feed of one conversation's events for its SSE readers (Phase 54 F1). Not
/// transcript storage: the Table stays the recovery source. The SSE writer is the only consumer;
/// <see cref="ConversationEventHub"/> is the one implementation.
/// </summary>
public interface IConversationEventFeed
{
    /// <summary>Returns once this Host's observer is subscribed on the conversation's grain, so any
    /// commit confirmed after this call reaches the subscription.</summary>
    ValueTask<IConversationEventSubscription> SubscribeAsync(ConversationAddress address, CancellationToken ct);
}

/// <summary>One reader's live subscription, backed by a fixed bounded channel. A full channel
/// completes the subscription rather than blocking the publisher or growing unbounded.</summary>
public interface IConversationEventSubscription : IAsyncDisposable
{
    ChannelReader<ConversationLiveItem> Reader { get; }
}

/// <summary>One live item: a committed event or delta (<see cref="Row"/>), or a catch-up signal
/// (F2) telling the reader to replay the Table from its cursor.</summary>
public readonly record struct ConversationLiveItem(ConversationEventRow? Row)
{
    public static ConversationLiveItem CatchUp => default;

    public bool IsCatchUp => Row is null;
}
