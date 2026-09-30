using System.Collections.Concurrent;
using System.Threading.Channels;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using Microsoft.Extensions.Logging;
using Orleans;

namespace ForgeMission.ConversationHost.Api;

/// <summary>
/// This Host process's live fan-out to its own SSE readers (Phase 54 F1). One path:
/// grain observers → this hub → SSE. Per conversation it keeps one <see cref="Link"/>: the first
/// local reader creates an <see cref="IConversationEventObserver"/> and subscribes it on the grain,
/// and the last reader leaving unsubscribes and deletes it. Every 30 s
/// <see cref="ConversationObserverRenewal"/> resubscribes each link (the grain's list is in memory
/// and lost on reactivation) and sends every reader a catch-up item (F2), so the Table replay
/// closes whatever window a lost list left.
///
/// Each reader has a fixed bounded channel of 64 items; publishing never awaits a slow client. A
/// channel that cannot accept an item is completed and dropped — the SSE stream ends and the client
/// reconnects from its last rendered sequence via Table replay.
/// </summary>
public sealed class ConversationEventHub(IGrainFactory grains, ILogger<ConversationEventHub> logger) : IConversationEventFeed
{
    private const int ChannelCapacity = 64;

    private readonly IGrainFactory _grains = grains;
    private readonly ILogger<ConversationEventHub> _logger = logger;
    private readonly ConcurrentDictionary<string, Link> _links = new();

    public async ValueTask<IConversationEventSubscription> SubscribeAsync(ConversationAddress address, CancellationToken ct)
    {
        while (true)
        {
            var link = _links.GetOrAdd(address.PartitionKey, key => new Link(this, key));
            if (await link.TryAddReaderAsync(ct) is { } subscription)
                return subscription;
            // The link retired while this call waited for it; the next pass creates a fresh one.
        }
    }

    /// <summary>Hands one row to this Host's readers of <paramref name="address"/>. The observer's
    /// path; also the seam tests use to inject a live row directly.</summary>
    internal void Publish(ConversationAddress address, ConversationEventRow row)
    {
        if (_links.TryGetValue(address.PartitionKey, out var link))
            link.Publish(row);
    }

    /// <summary>Resubscribes every link and signals its readers to catch up (F2). Never throws for
    /// one conversation's failure; only shutdown cancels it.</summary>
    public Task RenewAllAsync(CancellationToken ct) =>
        Task.WhenAll(_links.Values.Select(link => link.RenewAsync(ct)));

    /// <summary>One conversation's observer on this Host and its local readers. The gate serialises
    /// the reference-count transitions (attach on the first reader, detach on the last, renew).</summary>
    private sealed class Link(ConversationEventHub hub, string partitionKey)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly ConcurrentDictionary<Subscription, byte> _readers = new();
        private readonly IConversationGrain _grain = hub._grains.GetGrain<IConversationGrain>(partitionKey);
        private int _count;
        private bool _retired;

        // Orleans holds a local observer weakly; the link keeps it alive while the reference exists.
        private ConversationEventObserver? _observer;
        private IConversationEventObserver? _reference;

        public async Task<IConversationEventSubscription?> TryAddReaderAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (_retired)
                    return null;
                if (_count == 0)
                    await AttachAsync();
                _count++;
                var subscription = new Subscription(this);
                _readers[subscription] = 0;
                return subscription;
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Publish(ConversationEventRow row) => Send(new ConversationLiveItem(row));

        public async Task RenewAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (_retired)
                    return;
                await ResubscribeAsync();
            }
            finally
            {
                _gate.Release();
            }

            // Sent even when the resubscribe failed: the Table may hold events this Host missed.
            Send(ConversationLiveItem.CatchUp);
        }

        private async Task AttachAsync()
        {
            _observer = new ConversationEventObserver(Publish);
            _reference = hub._grains.CreateObjectReference<IConversationEventObserver>(_observer);
            try
            {
                await _grain.SubscribeAsync(_reference);
            }
            catch
            {
                // The first reader could not attach: retire this link so the next reader starts clean.
                DeleteReference();
                Retire();
                throw;
            }
        }

        private async Task ResubscribeAsync()
        {
            try
            {
                await _grain.SubscribeAsync(_reference!);
            }
            catch (Exception ex)
            {
                hub._logger.LogWarning(ex, "Observer resubscribe failed for {Address}; retrying next renewal.", partitionKey);
            }
        }

        private async Task ReleaseReaderAsync(Subscription subscription)
        {
            DropReader(subscription);
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                if (--_count > 0)
                    return;
                Retire();
                await DetachAsync();
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Best effort: the grain's 2-minute lease removes an observer this cannot.</summary>
        private async Task DetachAsync()
        {
            try
            {
                await _grain.UnsubscribeAsync(_reference!);
            }
            catch (Exception ex)
            {
                hub._logger.LogWarning(ex, "Observer unsubscribe failed for {Address}; its lease will expire.", partitionKey);
            }
            finally
            {
                DeleteReference();
            }
        }

        private void DeleteReference()
        {
            hub._grains.DeleteObjectReference<IConversationEventObserver>(_reference!);
            _reference = null;
            _observer = null;
        }

        private void Retire()
        {
            _retired = true;
            hub._links.TryRemove(new KeyValuePair<string, Link>(partitionKey, this));
        }

        private void Send(ConversationLiveItem item)
        {
            foreach (var reader in _readers.Keys)
            {
                if (!reader.Writer.TryWrite(item))
                    DropReader(reader); // Full/closed channel: complete and drop it, never block.
            }
        }

        private void DropReader(Subscription subscription)
        {
            subscription.Writer.TryComplete();
            _readers.TryRemove(subscription, out _);
        }

        private sealed class Subscription(Link link) : IConversationEventSubscription
        {
            private readonly Channel<ConversationLiveItem> _channel = Channel.CreateBounded<ConversationLiveItem>(
                new BoundedChannelOptions(ChannelCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });
            private int _disposed;

            public ChannelWriter<ConversationLiveItem> Writer => _channel.Writer;

            public ChannelReader<ConversationLiveItem> Reader => _channel.Reader;

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    await link.ReleaseReaderAsync(this);
            }
        }
    }
}
