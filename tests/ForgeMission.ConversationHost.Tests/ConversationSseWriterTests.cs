using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 54 E5, the SSE gap rule: a live event is written only at <c>cursor + 1</c>; one further
/// ahead first replays the missing range from the Table; the stream never writes past a gap.
/// Pure unit tests: the store answers the writer's two pre-live replays with events 1–2 only, then
/// with whatever the Table "really" holds, and the live channel is loaded before the writer runs.
/// </summary>
public class ConversationSseWriterTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);
    private static readonly ConversationAddress Address = new("dev", Guid.NewGuid());

    [Fact]
    public async Task LiveEventTwoAheadOfCursor_DeliversMissingEventFromTableFirst()
    {
        var store = new StagedEventStore(tableThrough: 4);
        var live = Live(Event(4), Event(3), Delta(4));

        var (output, _) = await WriteAsync(store, live, includeDeltas: true);

        Assert.Equal([1, 2, 3, 4], Ids(output));
        Assert.Equal(5, DataLines(output)); // 4 durable events + 1 delta, nothing duplicated.
        var delta = LastBlockEvent(output, out var hasId);
        Assert.False(hasId);
        Assert.Equal((ConversationEventKind.ParticipantDelta, 4L), (delta.Kind, delta.Sequence));
    }

    [Fact]
    public async Task ContiguousLiveEvents_AreWrittenWithoutAnExtraReplay()
    {
        var store = new StagedEventStore(tableThrough: 4);
        var live = Live(Event(3), Event(4));

        var (output, _) = await WriteAsync(store, live, includeDeltas: false);

        Assert.Equal([1, 2, 3, 4], Ids(output));
        Assert.Equal(2, store.Reads);
    }

    [Fact]
    public async Task GapTheTableCannotFill_EndsTheStreamWithoutWritingPastIt()
    {
        var store = new StagedEventStore(tableThrough: 2);
        var channel = Channel.CreateUnbounded<ConversationLiveItem>();
        channel.Writer.TryWrite(Item(Event(4))); // Left open: only the gap rule can end this stream.

        var (output, logger) = await WriteAsync(store, channel, includeDeltas: false);

        Assert.Equal([1, 2], Ids(output));
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains(Address.PartitionKey, warning.Message);
        Assert.Contains("cursor 2", warning.Message);
        Assert.Contains("live sequence 4", warning.Message);
    }

    // ── Phase 54 F2/F4 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task CatchUpItem_ReplaysTheTableFromTheCursor()
    {
        var store = new StagedEventStore(tableThrough: 4);

        var (output, _) = await WriteAsync(store, LiveItems(ConversationLiveItem.CatchUp), includeDeltas: false);

        Assert.Equal([1, 2, 3, 4], Ids(output));
        Assert.Equal(3, store.Reads);
    }

    [Fact]
    public async Task RedeliveredDelta_SameEventId_IsWrittenOnce()
    {
        var store = new StagedEventStore(tableThrough: 2);
        var delta = Delta(2);

        var (output, _) = await WriteAsync(store, Live(delta, delta), includeDeltas: true);

        Assert.Equal([1, 2], Ids(output));
        Assert.Equal(3, DataLines(output)); // 2 durable events + the delta once.
    }

    private static async Task<(string Output, ListLogger Logger)> WriteAsync(
        StagedEventStore store, Channel<ConversationLiveItem> live, bool includeDeltas)
    {
        var logger = new ListLogger();
        var writer = new ConversationSseWriter(store, new SingleChannelFeed(live), new ConversationBodyHydrator(new NoBodyStore()), logger);
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;

        await writer.WriteAsync(context.Response, Address, 0, includeDeltas, CancellationToken.None).WaitAsync(Bound);
        return (Encoding.UTF8.GetString(body.ToArray()), logger);
    }

    private static Channel<ConversationLiveItem> Live(params ConversationEvent[] events) =>
        LiveItems([.. events.Select(Item)]);

    private static Channel<ConversationLiveItem> LiveItems(params ConversationLiveItem[] items)
    {
        var channel = Channel.CreateUnbounded<ConversationLiveItem>();
        foreach (var item in items)
            channel.Writer.TryWrite(item);
        channel.Writer.Complete();
        return channel;
    }

    private static ConversationLiveItem Item(ConversationEvent @event) => new(Row(@event));

    private static long[] Ids(string output) =>
        [.. Regex.Matches(output, @"^id: (\d+)$", RegexOptions.Multiline).Select(m => long.Parse(m.Groups[1].Value))];

    private static int DataLines(string output) => Regex.Matches(output, "^data: ", RegexOptions.Multiline).Count;

    private static ConversationEvent LastBlockEvent(string output, out bool hasId)
    {
        var lines = output.TrimEnd().Split("\n\n")[^1].Split('\n');
        hasId = lines.Any(line => line.StartsWith("id:", StringComparison.Ordinal));
        var json = lines.Single(line => line.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        return JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)!;
    }

    private static ConversationEvent Event(long sequence) => new(
        Guid.NewGuid(), 1, Address.ConversationId, null, sequence, ConversationEventKind.ParticipantMessage,
        ConversationParticipant.Forge, null, $"event {sequence}", null, null, null, DateTimeOffset.UnixEpoch);

    private static ConversationEventRow Row(ConversationEvent @event) => new(@event, null);

    private static ConversationEvent Delta(long sequence) =>
        Event(sequence) with { Kind = ConversationEventKind.ParticipantDelta };

    /// <summary>The Table: events 1..<paramref name="tableThrough"/>. The writer's first two reads
    /// (before it drains the live channel) see only 1–2, so every later event reaches it live.</summary>
    private sealed class StagedEventStore(long tableThrough) : IConversationEventStore
    {
        private const long VisibleBeforeLive = 2;
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public async IAsyncEnumerable<ConversationEventRow> ReadAfterAsync(
            ConversationAddress address, long sequence, [EnumeratorCancellation] CancellationToken ct)
        {
            var through = Interlocked.Increment(ref _reads) <= 2 ? VisibleBeforeLive : tableThrough;
            for (var next = sequence + 1; next <= through; next++)
                yield return Row(Event(next));
            await Task.CompletedTask;
        }

        public Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<StoredStateToken?> CommitAsync(
            ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
            IReadOnlyList<ConversationTransition> updates, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private sealed class SingleChannelFeed(Channel<ConversationLiveItem> channel) : IConversationEventFeed
    {
        public ValueTask<IConversationEventSubscription> SubscribeAsync(ConversationAddress address, CancellationToken ct) =>
            ValueTask.FromResult<IConversationEventSubscription>(new Subscription(channel.Reader));

        private sealed class Subscription(ChannelReader<ConversationLiveItem> reader) : IConversationEventSubscription
        {
            public ChannelReader<ConversationLiveItem> Reader => reader;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>These events carry no bodies, so the hydrator never reads one.</summary>
    private sealed class NoBodyStore : IConversationBodyStore
    {
        public Task StageAsync(ConversationAddress address, Guid bodyId, int index, ReadOnlyMemory<byte> bytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<BodyCommitResult> CommitAsync(ConversationAddress address, ConversationBodyReference body, CancellationToken ct) => throw new NotSupportedException();
        public Task WriteAsync(ConversationAddress address, ConversationBodyReference body, string text, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> ReadAsync(ConversationAddress address, ConversationBodyReference body, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]?> ReadRawAsync(ConversationAddress address, Guid bodyId, CancellationToken ct) => throw new NotSupportedException();
        public Task<BodyCommitOutcome> StageContentAsync(ConversationAddress address, MissionContentReference reference, int index, ReadOnlyMemory<byte> bytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<BodyCommitOutcome> CommitContentAsync(ConversationAddress address, Guid expectedOwnerId, string slot, MissionContentReference reference, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> ReadContentAsync(ConversationAddress address, MissionContentReference reference, CancellationToken ct) => throw new NotSupportedException();
        public Task DiscardLocalBodyAsync(ConversationAddress address, Guid bodyId, CancellationToken ct) => throw new NotSupportedException();
        public Task DiscardLocalOutputAsync(ConversationAddress address, MissionContentReference reference, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class ListLogger : ILogger<ConversationSseWriter>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
