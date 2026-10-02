using System.Text;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Phase 54 Task 8, B7: block-blob assembly against real Azurite — out-of-order and
/// redelivered chunks, missing blocks, mismatched content, and create-only commits.</summary>
[Collection("Azurite")]
public class ConversationBodyStoreTests(AzuriteFixture fixture)
{
    private static ConversationAddress NewAddress() => new(Guid.NewGuid().ToString("N"), Guid.NewGuid());

    private static ConversationBody LargeBody(string seed = "a") =>
        ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text,
            string.Concat(Enumerable.Repeat(seed + "0123456789", 45_000))); // ~450 KB: three chunks

    [Fact]
    public async Task OutOfOrderAndRedeliveredChunks_CommitToTheExactBody()
    {
        var store = fixture.BodyStore();
        var address = NewAddress();
        var body = LargeBody();
        var chunks = ConversationBodies.Chunks(body).ToArray();
        Assert.Equal(3, chunks.Length);

        foreach (var chunk in chunks.Reverse().Concat([chunks[1], chunks[0]]))
            await store.StageAsync(address, body.Reference.BodyId, chunk.Index, chunk.Bytes, default);

        var committed = await store.CommitAsync(address, body.Reference, default);

        Assert.Equal(BodyCommitOutcome.Committed, committed.Outcome);
        Assert.Equal(Encoding.UTF8.GetString(body.Utf8.Span), committed.Text);
        Assert.Equal(committed.Text, await store.ReadAsync(address, body.Reference, default));

        // A chunk redelivered after the commit changes nothing; a repeated commit re-verifies.
        await store.StageAsync(address, body.Reference.BodyId, 0, chunks[0].Bytes, default);
        Assert.Equal(BodyCommitOutcome.Committed, (await store.CommitAsync(address, body.Reference, default)).Outcome);
    }

    [Fact]
    public async Task MissingChunk_IsIncomplete_AndNothingIsStored()
    {
        var store = fixture.BodyStore();
        var address = NewAddress();
        var body = LargeBody();
        foreach (var chunk in ConversationBodies.Chunks(body).Where(chunk => chunk.Index != 1))
            await store.StageAsync(address, body.Reference.BodyId, chunk.Index, chunk.Bytes, default);

        Assert.Equal(BodyCommitOutcome.Incomplete, (await store.CommitAsync(address, body.Reference, default)).Outcome);
        Assert.Null(await store.ReadRawAsync(address, body.Reference.BodyId, default));
        await Assert.ThrowsAsync<ConversationBodyUnavailableException>(() => store.ReadAsync(address, body.Reference, default));
    }

    [Fact]
    public async Task NoChunkAtAll_IsIncomplete()
    {
        var store = fixture.BodyStore();
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, "never sent");
        Assert.Equal(BodyCommitOutcome.Incomplete, (await store.CommitAsync(NewAddress(), body.Reference, default)).Outcome);
    }

    [Fact]
    public async Task ChunksThatDoNotHashToTheReference_AreIncomplete_AndTheBlobIsRemoved()
    {
        var store = fixture.BodyStore();
        var address = NewAddress();
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, "expected text");
        var forged = Encoding.UTF8.GetBytes("forged  text!");
        Assert.Equal(body.Reference.Utf8Bytes, forged.Length);
        await store.StageAsync(address, body.Reference.BodyId, 0, forged, default);

        Assert.Equal(BodyCommitOutcome.Incomplete, (await store.CommitAsync(address, body.Reference, default)).Outcome);
        Assert.Null(await store.ReadRawAsync(address, body.Reference.BodyId, default));
    }

    [Fact]
    public async Task ADifferentBodyUnderACommittedId_IsAConflict_AndTheFirstBodyStays()
    {
        var store = fixture.BodyStore();
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var first = ConversationBodies.Create(owner, ConversationBodyFields.Text, "first");
        var second = ConversationBodies.Create(owner, ConversationBodyFields.Text, "second, different");
        await TestBodies.StageAsync(store, address, first);
        Assert.Equal(BodyCommitOutcome.Committed, (await store.CommitAsync(address, first.Reference, default)).Outcome);

        await TestBodies.StageAsync(store, address, second);
        Assert.Equal(BodyCommitOutcome.Conflict, (await store.CommitAsync(address, second.Reference, default)).Outcome);
        Assert.Equal("first", await store.ReadAsync(address, first.Reference, default));
    }

    [Fact]
    public async Task EmptyBody_CommitsAsAnEmptyBlob()
    {
        var store = fixture.BodyStore();
        var address = NewAddress();
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Content, "");
        await TestBodies.StageAsync(store, address, body);

        var committed = await store.CommitAsync(address, body.Reference, default);

        Assert.Equal(BodyCommitOutcome.Committed, committed.Outcome);
        Assert.Equal("", committed.Text);
    }

    [Fact]
    public async Task HostComposedWrite_IsIdempotent_AndBodiesAreScopedByTenant()
    {
        var store = fixture.BodyStore();
        var address = NewAddress();
        var history = MissionHistoryJson.Serialize(new MissionHistory(
            [new(MissionHistoryRole.User, "hi"), new(MissionHistoryRole.Assistant, "hello")]));
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.MissionInput, history);

        await store.WriteAsync(address, body.Reference, history, default);
        await store.WriteAsync(address, body.Reference, history, default);

        Assert.Equal(history, await store.ReadAsync(address, body.Reference, default));
        var otherTenant = new ConversationAddress(Guid.NewGuid().ToString("N"), address.ConversationId);
        Assert.Null(await store.ReadRawAsync(otherTenant, body.Reference.BodyId, default));
    }
}
