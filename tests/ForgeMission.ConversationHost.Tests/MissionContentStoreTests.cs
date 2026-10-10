using System.Text;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Binary integrity and immutable retries through the existing Host Blob seam and real Azurite.</summary>
[Collection("Azurite")]
public sealed class MissionContentStoreTests(AzuriteFixture fixture)
{
    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    [InlineData(4 * 1024 * 1024 + 17)]
    public async Task BinaryChunks_ReverseOrderRetriesAndFreshAdapter_PreserveExactBytes(int length)
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(length);
        var reference = Reference(owner, bytes);
        var store = fixture.BodyStore();
        await StageAllAsync(store, address, reference, bytes, reverse: true);
        await StageAllAsync(store, address, reference, bytes);

        Assert.Equal(BodyCommitOutcome.Committed, await store.CommitContentAsync(address, owner, "file", reference, default));
        var fresh = fixture.BodyStore();
        Assert.Equal(BodyCommitOutcome.Committed, await fresh.CommitContentAsync(address, owner, "file", reference, default));
        Assert.Equal(bytes, await fresh.ReadContentAsync(address, reference, default));
        Assert.Equal(reference.Sha256, ConversationBodies.Sha256Hex(await fresh.ReadContentAsync(address, reference, default)));
        await StageAllAsync(fresh, address, reference, bytes);
        Assert.Equal(BodyCommitOutcome.Committed, await fresh.CommitContentAsync(address, owner, "file", reference, default));
    }

    [Fact]
    public async Task EmptyCommit_RequiresDescriptorAndReceipt()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var reference = Reference(owner, []);
        var store = fixture.BodyStore();
        Assert.Equal(BodyCommitOutcome.Incomplete, await store.CommitContentAsync(address, owner, "file", reference, default));
        await store.StageContentAsync(address, reference, 0, ReadOnlyMemory<byte>.Empty, default);
        await Blob(address, reference, "receipts/000000").DeleteAsync();
        Assert.Equal(BodyCommitOutcome.Incomplete, await store.CommitContentAsync(address, owner, "file", reference, default));
        Assert.False(await Blob(address, reference, "payload").ExistsAsync());
        await OverwriteAsync(address, reference, "receipts/000000", Encoding.ASCII.GetBytes(new string('a', 64)));
        Assert.Equal(BodyCommitOutcome.Incomplete, await store.CommitContentAsync(address, owner, "file", reference, default));
        await Blob(address, reference, "receipts/000000").DeleteAsync();
        await store.StageContentAsync(address, reference, 0, ReadOnlyMemory<byte>.Empty, default);
        Assert.Equal(BodyCommitOutcome.Committed, await store.CommitContentAsync(address, owner, "file", reference, default));
        Assert.Empty(await store.ReadContentAsync(address, reference, default));
        await Blob(address, reference, "payload").DeleteAsync();
        await Assert.ThrowsAsync<ConversationBodyUnavailableException>(() => store.ReadContentAsync(address, reference, default));
    }

    [Fact]
    public async Task TenantAndConversation_IsolateTheSameContentId()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(17);
        var reference = Reference(owner, bytes);
        var store = fixture.BodyStore();
        await StageAllAsync(store, address, reference, bytes);
        await store.CommitContentAsync(address, owner, "file", reference, default);
        ConversationAddress[] others = [new("another/tenant", address.ConversationId), new(address.TenantId, Guid.NewGuid())];
        foreach (var other in others)
        {
            Assert.Equal(BodyCommitOutcome.Incomplete, await store.CommitContentAsync(other, owner, "file", reference, default));
            await Assert.ThrowsAsync<ConversationBodyUnavailableException>(() => store.ReadContentAsync(other, reference, default));
        }
        Assert.Equal(bytes, await store.ReadContentAsync(address, reference, default));
    }

    [Fact]
    public async Task ConflictingDescriptorOrChunk_CannotReplaceTheFirstBytes()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(25);
        var reference = Reference(owner, bytes);
        var store = fixture.BodyStore();
        await StageAllAsync(store, address, reference, bytes);
        Assert.Equal(BodyCommitOutcome.Conflict, await store.StageContentAsync(address, reference with { ContentType = "image/png" }, 0, bytes, default));
        Assert.Equal(BodyCommitOutcome.Conflict, await store.StageContentAsync(address, reference, 0, new byte[bytes.Length], default));
        Assert.Equal(BodyCommitOutcome.Conflict, await store.CommitContentAsync(address, owner, "file", reference with { Kind = MissionContentKind.Output }, default));
        Assert.Equal(BodyCommitOutcome.Committed, await store.CommitContentAsync(address, owner, "file", reference, default));
        Assert.Equal(bytes, await store.ReadContentAsync(address, reference, default));
        Assert.Equal(BodyCommitOutcome.Conflict, await fixture.BodyStore().StageContentAsync(address, reference, 0, new byte[bytes.Length], default));
    }

    [Fact]
    public async Task ConcurrentDifferentDescriptors_OnlyTheWinningPayloadCanCommit()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        byte[][] payloads = [Bytes(31), new byte[31]];
        var references = payloads.Select(bytes => Reference(owner, bytes)).ToArray();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(i =>
            fixture.BodyStore().StageContentAsync(address, references[i], 0, payloads[i], default)));
        Assert.Single(outcomes, result => result == BodyCommitOutcome.Committed);
        Assert.Single(outcomes, result => result == BodyCommitOutcome.Conflict);
        var winner = Array.IndexOf(outcomes, BodyCommitOutcome.Committed);
        Assert.Equal(BodyCommitOutcome.Committed, await fixture.BodyStore().CommitContentAsync(address, owner, "file", references[winner], default));
        Assert.Equal(payloads[winner], await fixture.BodyStore().ReadContentAsync(address, references[winner], default));
    }

    [Fact]
    public async Task ConcurrentDifferentChunkBytes_ReceiptPreventsBlockReplacement()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        byte[][] payloads = [Bytes(31), new byte[31]];
        var reference = Reference(owner, payloads[0]);
        var outcomes = await Task.WhenAll(payloads.Select(bytes => fixture.BodyStore().StageContentAsync(address, reference, 0, bytes, default)));
        Assert.Single(outcomes, result => result == BodyCommitOutcome.Committed);
        Assert.Single(outcomes, result => result == BodyCommitOutcome.Conflict);
        var winner = Array.IndexOf(outcomes, BodyCommitOutcome.Committed);
        var receipt = (await Blob(address, reference, "receipts/000000").DownloadContentAsync()).Value.Content.ToString();
        Assert.Equal(ConversationBodies.Sha256Hex(payloads[winner]), receipt);
        var outcome = await fixture.BodyStore().CommitContentAsync(address, owner, "file", reference, default);
        Assert.Equal(winner == 0 ? BodyCommitOutcome.Committed : BodyCommitOutcome.Incomplete, outcome);
        if (winner == 0)
            Assert.Equal(payloads[0], await fixture.BodyStore().ReadContentAsync(address, reference, default));
        else
            Assert.False(await Blob(address, reference, "payload").ExistsAsync());
    }

    [Fact]
    public async Task FailedBlockWrite_LeavesDurableReceiptForAnExactRetry()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(29);
        var reference = Reference(owner, bytes);
        var failing = Store(new RequestPolicy(message =>
        {
            if (IsBlockPut(message))
                throw new IOException("Controlled block upload failure.");
            return ValueTask.CompletedTask;
        }));
        await Assert.ThrowsAsync<IOException>(() => failing.StageContentAsync(address, reference, 0, bytes, default));
        var fresh = fixture.BodyStore();
        Assert.Equal(BodyCommitOutcome.Incomplete, await fresh.CommitContentAsync(address, owner, "file", reference, default));
        Assert.Equal(BodyCommitOutcome.Conflict, await fresh.StageContentAsync(address, reference, 0, new byte[bytes.Length], default));
        Assert.Equal(BodyCommitOutcome.Committed, await fresh.StageContentAsync(address, reference, 0, bytes, default));
        Assert.Equal(BodyCommitOutcome.Committed, await fresh.CommitContentAsync(address, owner, "file", reference, default));
        Assert.Equal(bytes, await fresh.ReadContentAsync(address, reference, default));
    }

    [Fact]
    public async Task MissingOrWrongSizeBlock_IsIncomplete()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(ConversationBodyLimits.ChunkBytes + 1);
        var reference = Reference(owner, bytes);
        var store = fixture.BodyStore();
        await store.StageContentAsync(address, reference, 0, bytes.AsMemory(0, ConversationBodyLimits.ChunkBytes), default);
        Assert.Equal(BodyCommitOutcome.Incomplete, await store.CommitContentAsync(address, owner, "file", reference, default));
        await store.StageContentAsync(address, reference, 1, bytes.AsMemory(ConversationBodyLimits.ChunkBytes), default);
        using var wrongBlock = new MemoryStream(new byte[2]);
        await Blob(address, reference, "payload").StageBlockAsync(BlockId(1), wrongBlock);
        Assert.Equal(BodyCommitOutcome.Incomplete, await store.CommitContentAsync(address, owner, "file", reference, default));
        Assert.False(await Blob(address, reference, "payload").ExistsAsync());
    }

    [Fact]
    public async Task IdenticalCommitWinsDuringBlockLookup_RechecksTheCommittedPayload()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(13);
        var reference = Reference(owner, bytes);
        var raced = false;
        var store = Store(new RequestPolicy(async message =>
        {
            if (message.Request.Method != RequestMethod.Get || !message.Request.Uri.ToUri().Query.Contains("comp=blocklist", StringComparison.Ordinal))
                return;
            Assert.False(raced);
            raced = true;
            Assert.Equal(BodyCommitOutcome.Committed, await fixture.BodyStore().CommitContentAsync(address, owner, "file", reference, default));
        }));
        await StageAllAsync(store, address, reference, bytes);
        Assert.Equal(BodyCommitOutcome.Committed, await store.CommitContentAsync(address, owner, "file", reference, default));
        Assert.True(raced);
        Assert.Equal(bytes, await store.ReadContentAsync(address, reference, default));
    }

    [Fact]
    public async Task WrongWholeHash_RemovesOnlyTheCandidateAndKeepsReceipts()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(19);
        var reference = Reference(owner, bytes) with { Sha256 = new string('0', 64) };
        var store = fixture.BodyStore();
        await StageAllAsync(store, address, reference, bytes);
        Assert.Equal(BodyCommitOutcome.Incomplete, await store.CommitContentAsync(address, owner, "file", reference, default));
        Assert.False(await Blob(address, reference, "payload").ExistsAsync());
        Assert.True(await Blob(address, reference, "descriptor").ExistsAsync());
        Assert.True(await Blob(address, reference, "receipts/000000").ExistsAsync());
        Assert.Equal(BodyCommitOutcome.Conflict, await fixture.BodyStore().StageContentAsync(address, reference, 0, new byte[bytes.Length], default));
    }

    [Fact]
    public async Task CandidateReplacement_ConditionalCleanupFailsWithoutDeletingReplacement()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(19);
        var reference = Reference(owner, bytes) with { Sha256 = new string('0', 64) };
        var replaced = false;
        var store = Store(new RequestPolicy(async message =>
        {
            if (message.Request.Method != RequestMethod.Delete || !message.Request.Uri.ToUri().AbsolutePath.EndsWith("/payload", StringComparison.Ordinal))
                return;
            Assert.True(message.Request.Headers.TryGetValue("If-Match", out _));
            await OverwriteAsync(address, reference, "payload", new byte[] { 91, 92 });
            replaced = true;
        }));
        await StageAllAsync(store, address, reference, bytes);
        var failure = await Assert.ThrowsAsync<RequestFailedException>(() => store.CommitContentAsync(address, owner, "file", reference, default));
        Assert.Equal(412, failure.Status);
        Assert.True(replaced);
        Assert.Equal(new byte[] { 91, 92 }, (await Blob(address, reference, "payload").DownloadContentAsync()).Value.Content.ToArray());
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(65, false)]
    [InlineData(64, true)]
    public async Task MissingOrMalformedReceipt_IsIncomplete(int length, bool nonHex)
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(11);
        var reference = Reference(owner, bytes);
        var store = fixture.BodyStore();
        await StageAllAsync(store, address, reference, bytes);
        if (length == -1)
            await Blob(address, reference, "receipts/000000").DeleteAsync();
        else
            await OverwriteAsync(address, reference, "receipts/000000", Encoding.ASCII.GetBytes(new string(nonHex ? 'Z' : 'a', length)));
        Assert.Equal(BodyCommitOutcome.Incomplete, await store.CommitContentAsync(address, owner, "file", reference, default));
        Assert.False(await Blob(address, reference, "payload").ExistsAsync());
    }

    [Theory]
    [InlineData("descriptor", 0)]
    [InlineData("descriptor", MissionContentLimits.MaxDescriptorBytes + 1)]
    [InlineData("payload", 0)]
    [InlineData("payload", 1)]
    [InlineData("payload", 12)]
    [InlineData("payload", 13)]
    public async Task MissingOrCorruptStoredContent_IsUnavailableAndNeverOverwritten(string suffix, int corruptLength)
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(12);
        var reference = Reference(owner, bytes);
        var store = fixture.BodyStore();
        await StageAllAsync(store, address, reference, bytes);
        await store.CommitContentAsync(address, owner, "file", reference, default);
        if (corruptLength == 0)
            await Blob(address, reference, suffix).DeleteAsync();
        else
            await OverwriteAsync(address, reference, suffix, new byte[corruptLength]);
        await Assert.ThrowsAsync<ConversationBodyUnavailableException>(() => store.ReadContentAsync(address, reference, default));
        if (corruptLength != 0)
        {
            Assert.Equal(BodyCommitOutcome.Conflict, await store.CommitContentAsync(address, owner, "file", reference, default));
            Assert.Equal(corruptLength, (await Blob(address, reference, suffix).GetPropertiesAsync()).Value.ContentLength);
        }
    }

    [Fact]
    public async Task InvalidReferencesAndChunkBounds_RejectBeforeAnyBlobMutation()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(3);
        var reference = Reference(owner, bytes);
        MissionContentReference[] invalid = [
            reference with { ContentId = Guid.Empty }, reference with { Kind = (MissionContentKind)99 },
            reference with { ByteLength = -1 }, reference with { ByteLength = MissionContentLimits.MaxContentBytes + 1L },
            reference with { ByteLength = long.MaxValue }, reference with { Sha256 = "bad" },
            reference with { Sha256 = new string('A', 64) }, reference with { ContentType = "" },
            reference with { ContentType = "not a media type" }, reference with { ContentType = "text/plain\r\nx: y" },
            reference with { ContentType = "application/octet-stream; x=\"" + new string('a', 32_700) + "\"" },
        ];
        var store = fixture.BodyStore();
        foreach (var candidate in invalid)
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.StageContentAsync(address, candidate, 0, bytes, default));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.CommitContentAsync(address, owner, "file", candidate, default));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.ReadContentAsync(address, candidate, default));
        }
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.StageContentAsync(address, reference, -1, bytes, default));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.StageContentAsync(address, reference, 1, bytes, default));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.StageContentAsync(address, reference, 0, new byte[2], default));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.CommitContentAsync(address, Guid.Empty, "file", reference, default));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.CommitContentAsync(address, owner, "", reference, default));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.CommitContentAsync(address, owner, "other", reference, default));
        await foreach (var blob in Container().GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix: $"{Uri.EscapeDataString(address.TenantId)}/{address.ConversationId:N}/", cancellationToken: default))
            Assert.Fail($"Invalid input mutated {blob.Name}.");
    }

    [Fact]
    public async Task Cancellation_PropagatesAndDurableReceiptRemainsRetryable()
    {
        var address = NewAddress();
        var owner = Guid.NewGuid();
        var bytes = Bytes(7);
        var reference = Reference(owner, bytes);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var fresh = fixture.BodyStore();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fresh.StageContentAsync(address, reference, 0, bytes, cancelled.Token));
        Assert.False(await Blob(address, reference, "descriptor").ExistsAsync());
        using var duringBlock = new CancellationTokenSource();
        var store = Store(new RequestPolicy(message =>
        {
            if (IsBlockPut(message))
            {
                duringBlock.Cancel();
                duringBlock.Token.ThrowIfCancellationRequested();
            }
            return ValueTask.CompletedTask;
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.StageContentAsync(address, reference, 0, bytes, duringBlock.Token));
        Assert.True(await Blob(address, reference, "receipts/000000").ExistsAsync());
        Assert.Equal(BodyCommitOutcome.Incomplete, await fresh.CommitContentAsync(address, owner, "file", reference, default));
        await StageAllAsync(fresh, address, reference, bytes);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fresh.CommitContentAsync(address, owner, "file", reference, cancelled.Token));
        Assert.Equal(BodyCommitOutcome.Committed, await fresh.CommitContentAsync(address, owner, "file", reference, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fresh.ReadContentAsync(address, reference, cancelled.Token));
        Assert.Equal(bytes, await fresh.ReadContentAsync(address, reference, default));
    }

    private static ConversationAddress NewAddress() => new("content/" + Guid.NewGuid().ToString("N"), Guid.NewGuid());

    private static byte[] Bytes(int length) => Enumerable.Range(0, length).Select(i => (byte)(i % 256)).ToArray();

    private static MissionContentReference Reference(Guid owner, byte[] bytes) => new(
        ConversationDeterministicIds.Body(owner, "mission-content/file"), bytes.LongLength,
        ConversationBodies.Sha256Hex(bytes), "application/octet-stream", MissionContentKind.Input);

    private static async Task StageAllAsync(IConversationBodyStore store, ConversationAddress address,
        MissionContentReference reference, byte[] bytes, bool reverse = false)
    {
        var indexes = Enumerable.Range(0, ConversationBodyLimits.ChunkCount(bytes.Length));
        if (reverse)
            indexes = indexes.Reverse();
        foreach (var index in indexes)
        {
            var chunk = bytes.AsMemory(index * ConversationBodyLimits.ChunkBytes, ConversationBodyLimits.ChunkLength(bytes.Length, index));
            Assert.Equal(BodyCommitOutcome.Committed, await store.StageContentAsync(address, reference, index, chunk, default));
        }
    }

    private BlobContainerClient Container() => new BlobServiceClient(fixture.ConnectionString).GetBlobContainerClient("forgeconversationartifacts");

    private BlockBlobClient Blob(ConversationAddress address, MissionContentReference reference, string suffix) =>
        Container().GetBlockBlobClient($"{Uri.EscapeDataString(address.TenantId)}/{address.ConversationId:N}/contents/{reference.ContentId:N}/{suffix}");

    private async Task OverwriteAsync(ConversationAddress address, MissionContentReference reference, string suffix, byte[] bytes)
    {
        using var content = new MemoryStream(bytes, writable: false);
        await Blob(address, reference, suffix).UploadAsync(content, new BlobUploadOptions());
    }

    private IConversationBodyStore Store(HttpPipelinePolicy policy)
    {
        var options = new BlobClientOptions();
        options.AddPolicy(policy, HttpPipelinePosition.PerCall);
        return new AzureBlobConversationBodyStore(new BlobServiceClient(fixture.ConnectionString, options), new ConversationStorageOptions());
    }

    private static bool IsBlockPut(HttpMessage message) => message.Request.Method == RequestMethod.Put &&
        message.Request.Uri.ToUri().Query.Contains("comp=block", StringComparison.Ordinal) &&
        !message.Request.Uri.ToUri().Query.Contains("comp=blocklist", StringComparison.Ordinal);

    private static string BlockId(int index) => Convert.ToBase64String(Encoding.ASCII.GetBytes($"{index:D6}"));

    /// <summary>Controls one Azure request boundary; every other operation reaches real Azurite.</summary>
    private sealed class RequestPolicy(Func<HttpMessage, ValueTask> before) : HttpPipelinePolicy
    {
        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            before(message).GetAwaiter().GetResult();
            ProcessNext(message, pipeline);
        }

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            await before(message);
            await ProcessNextAsync(message, pipeline);
        }
    }
}
