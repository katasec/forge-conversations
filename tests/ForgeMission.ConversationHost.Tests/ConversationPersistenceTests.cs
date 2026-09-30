using System.Text;
using System.Text.Json;
using Azure.Data.Tables;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Store-level tests against real Azurite — no Orleans Silo needed. Each test uses a
/// fresh, unique <see cref="ConversationAddress"/> so tests never interfere with each other in the
/// shared event table/artifact container.</summary>
[Collection("Azurite")]
public class ConversationPersistenceTests(AzuriteFixture fixture)
{
    private IConversationEventStore CreateEventStore()
        => new AzureTableConversationEventStore(
            new TableServiceClient(fixture.ConnectionString),
            new ConversationStorageOptions { ConnectionString = fixture.ConnectionString });

    private static ConversationAddress NewAddress() => new("dev", Guid.NewGuid());

    private static ConversationEvent UserMessage(ConversationAddress address, Guid runId, long sequence, string text = "hello")
        => new(Guid.NewGuid(), 1, address.ConversationId, runId, sequence, ConversationEventKind.UserMessage,
               ConversationParticipant.User, null, text, null, null, null, null, null, null, DateTimeOffset.UtcNow);

    private static ConversationEvent RunStatusEvent(ConversationAddress address, Guid runId, long sequence, ConversationRunStatus status)
        => new(Guid.NewGuid(), 1, address.ConversationId, runId, sequence, ConversationEventKind.RunStatus,
               ConversationParticipant.Forge, null, null, null, null, null, null, null, status, DateTimeOffset.UtcNow);

    private static ConversationTransition Transition(params ConversationEvent[] events) => new(
        [.. events.Select(e => new ConversationTransitionEvent(
            JsonSerializer.Serialize(e, ConversationContractsJsonContext.Default.ConversationEvent), null))],
        [], DateTimeOffset.UtcNow);

    /// <summary>Commits one transition on top of whatever the partition holds and returns the token.</summary>
    private static async Task<StoredStateToken> CommitAsync(
        IConversationEventStore store, ConversationAddress address, ConversationTransition transition)
    {
        var current = await store.ReadStateAsync(address, default);
        return await store.CommitAsync(address, current.Token, current.State, [transition], default)
            ?? throw new InvalidOperationException("Unexpected commit conflict.");
    }

    private static async Task<List<ConversationEvent>> ReadAllAsync(IConversationEventStore store, ConversationAddress address)
    {
        var events = new List<ConversationEvent>();
        await foreach (var e in store.ReadAfterAsync(address, 0, default))
            events.Add(e.Event);
        return events;
    }

    [Fact]
    public async Task CommitAsync_FirstAddsThenReplaces_StateVersionAndEventsReadBackInOrder()
    {
        var store = CreateEventStore();
        var address = NewAddress();
        var runId = Guid.NewGuid();
        var e1 = UserMessage(address, runId, 1, "first");
        var e2 = RunStatusEvent(address, runId, 2, ConversationRunStatus.Queued);
        var e3 = UserMessage(address, runId, 3, "third");

        Assert.Null((await store.ReadStateAsync(address, default)).Token);
        var first = await CommitAsync(store, address, Transition(e1, e2));
        var second = await CommitAsync(store, address, Transition(e3));

        Assert.Equal(1, first.Version);
        Assert.Equal(2, second.Version);
        var stored = await store.ReadStateAsync(address, default);
        Assert.Equal(second, stored.Token);
        Assert.Equal(3, stored.State.LastSequence);
        Assert.Equal(runId, stored.State.ActiveRunId);
        Assert.Equal([e1.EventId, e2.EventId, e3.EventId], (await ReadAllAsync(store, address)).Select(e => e.EventId));
        Assert.Equal(2, (await store.FindByEventIdAsync(address, e2.EventId, default))!.Event.Sequence);
    }

    [Fact]
    public async Task CommitAsync_StaleToken_ReturnsNull_AndWritesNoEventOrReceipt()
    {
        var store = CreateEventStore();
        var address = NewAddress();
        var runId = Guid.NewGuid();
        await CommitAsync(store, address, Transition(UserMessage(address, runId, 1)));
        var stale = await store.ReadStateAsync(address, default);
        await CommitAsync(store, address, Transition(UserMessage(address, runId, 2)));

        var loser = UserMessage(address, runId, 3);
        var result = await store.CommitAsync(address, stale.Token, stale.State, [Transition(loser)], default);

        Assert.Null(result);
        Assert.Equal(2, (await ReadAllAsync(store, address)).Count);
        Assert.Null(await store.FindByEventIdAsync(address, loser.EventId, default));
        Assert.Equal(2, (await store.ReadStateAsync(address, default)).Version);
    }

    [Fact]
    public async Task CommitAsync_ConcurrentFirstWrite_ReturnsNullForTheLoser()
    {
        var store = CreateEventStore();
        var address = NewAddress();
        var runId = Guid.NewGuid();
        await store.CommitAsync(address, null, new ConversationState(), [Transition(UserMessage(address, runId, 1))], default);

        var loser = UserMessage(address, runId, 1, "other");
        var result = await store.CommitAsync(address, null, new ConversationState(), [Transition(loser)], default);

        Assert.Null(result);
        Assert.Null(await store.FindByEventIdAsync(address, loser.EventId, default));
    }

    [Fact]
    public async Task CommitAsync_DuplicateReceiptUnderMatchingState_ThrowsAndChangesNothing()
    {
        var store = CreateEventStore();
        var address = NewAddress();
        var original = UserMessage(address, Guid.NewGuid(), 1, "original text");
        await CommitAsync(store, address, Transition(original));

        // Same event id at a fresh sequence: the state row matches, so this is an integrity
        // violation, never a conflict to retry.
        var reused = original with { Sequence = 2, Text = "different text" };
        var current = await store.ReadStateAsync(address, default);

        await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(
            () => store.CommitAsync(address, current.Token, current.State, [Transition(reused)], default));
        Assert.Single(await ReadAllAsync(store, address));
        Assert.Equal(1, (await store.ReadStateAsync(address, default)).Version);
    }

    [Fact]
    public async Task CommitAsync_EventJsonAtTheInlineLimit_Commits_AndOneByteOver_Throws()
    {
        var store = CreateEventStore();
        var address = NewAddress();
        var runId = Guid.NewGuid();
        var atLimit = SizedUserMessage(address, runId, 1, ConversationJsonLimits.MaxInlineEventJsonBytes);
        var overLimit = SizedUserMessage(address, runId, 2, ConversationJsonLimits.MaxInlineEventJsonBytes + 1);

        await CommitAsync(store, address, Transition(atLimit));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(store, address, Transition(overLimit)));

        var stored = Assert.Single(await ReadAllAsync(store, address));
        Assert.Equal(atLimit.Text, stored.Text);
    }

    [Fact]
    public async Task ReadStateAsync_RoundTripsAStateLargerThanOneChunk()
    {
        var store = CreateEventStore();
        var address = NewAddress();
        var command = new string('c', 100 * 1024); // > one 64 KiB chunk
        var transition = new ConversationTransition([], [new RunStarted(command, null)], DateTimeOffset.UtcNow);

        await CommitAsync(store, address, transition);

        Assert.Equal(command, (await store.ReadStateAsync(address, default)).State.ActiveStartCommandJson);
    }

    [Fact]
    public async Task ReadLatestForRunAsync_ReturnsTheLastRunStatusEvent_IgnoringOtherKinds()
    {
        var store = CreateEventStore();
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await CommitAsync(store, address, Transition(
            RunStatusEvent(address, runId, 1, ConversationRunStatus.Queued),
            RunStatusEvent(address, runId, 2, ConversationRunStatus.Running)));
        await CommitAsync(store, address, Transition(UserMessage(address, runId, 3, "not a run status")));

        var latest = await store.ReadLatestForRunAsync(address, runId, default);

        Assert.NotNull(latest);
        Assert.Equal(ConversationRunStatus.Running, latest!.RunStatus);
    }

    /// <summary>A UserMessage whose serialized EventJson is exactly <paramref name="bytes"/> UTF-8 bytes.</summary>
    private static ConversationEvent SizedUserMessage(ConversationAddress address, Guid runId, long sequence, int bytes)
    {
        var empty = UserMessage(address, runId, sequence, "");
        var overhead = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(empty, ConversationContractsJsonContext.Default.ConversationEvent));
        var sized = empty with { Text = new string('x', bytes - overhead) };
        Assert.Equal(bytes, Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(sized, ConversationContractsJsonContext.Default.ConversationEvent)));
        return sized;
    }
}
