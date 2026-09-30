using System.Net;
using System.Text;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>
/// Block-blob assembly of claim-check bodies (B7). Each chunk is a Put Block (block id = index, so
/// a redelivery or an out-of-order chunk is harmless); the owning fact's handler commits the block
/// list create-only and reads the blob back to verify size and SHA-256 before any grain call. A
/// mismatch deletes the blob so nothing wrong stays at the deterministic path. Uncommitted blocks
/// expire on their own (B4).
/// </summary>
public sealed class AzureBlobConversationBodyStore(BlobServiceClient blobs, ConversationStorageOptions options) : IConversationBodyStore
{
    private readonly BlobContainerClient _container = blobs.GetBlobContainerClient(options.ArtifactContainerName);

    public async Task StageAsync(ConversationAddress address, Guid bodyId, int index, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (bytes.IsEmpty)
            return;
        using var content = new MemoryStream(bytes.ToArray(), writable: false);
        await Blob(address, bodyId).StageBlockAsync(BlockId(index), content, cancellationToken: ct);
    }

    public async Task<BodyCommitResult> CommitAsync(ConversationAddress address, ConversationBodyReference body, CancellationToken ct)
    {
        var blob = Blob(address, body.BodyId);
        if (await TryDownloadAsync(blob, ct) is { } existing)
            return VerifyExisting(existing, body);

        var blockIds = ExpectedBlockIds(body);
        if (!await AllBlocksStagedAsync(blob, body, blockIds, ct))
            return new BodyCommitResult(BodyCommitOutcome.Incomplete, null);

        if (!await TryCommitCreateOnlyAsync(blob, blockIds, ct))
            return await TryDownloadAsync(blob, ct) is { } raced
                ? VerifyExisting(raced, body)
                : new BodyCommitResult(BodyCommitOutcome.Incomplete, null);

        var committed = await TryDownloadAsync(blob, ct);
        if (committed is not null && Matches(committed, body))
            return new BodyCommitResult(BodyCommitOutcome.Committed, Decode(committed));

        await blob.DeleteIfExistsAsync(cancellationToken: ct);
        return new BodyCommitResult(BodyCommitOutcome.Incomplete, null);
    }

    public async Task WriteAsync(ConversationAddress address, ConversationBodyReference body, string text, CancellationToken ct)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        if (!Matches(utf8, body))
            throw new InvalidOperationException($"Body {body.BodyId} does not match its own reference.");
        for (var index = 0; index < ConversationBodyLimits.ChunkCount(utf8.Length); index++)
        {
            var offset = index * ConversationBodyLimits.ChunkBytes;
            await StageAsync(address, body.BodyId, index,
                utf8.AsMemory(offset, ConversationBodyLimits.ChunkLength(utf8.Length, index)), ct);
        }

        var result = await CommitAsync(address, body, ct);
        if (result.Outcome != BodyCommitOutcome.Committed)
            throw new InvalidOperationException($"Body {body.BodyId} could not be stored: {result.Outcome}.");
    }

    public async Task<string> ReadAsync(ConversationAddress address, ConversationBodyReference body, CancellationToken ct)
    {
        var bytes = await TryDownloadAsync(Blob(address, body.BodyId), ct)
            ?? throw new ConversationBodyUnavailableException($"Body {body.BodyId} is missing.");
        return Matches(bytes, body)
            ? Decode(bytes)
            : throw new ConversationBodyUnavailableException($"Body {body.BodyId} does not match its reference.");
    }

    public Task<byte[]?> ReadRawAsync(ConversationAddress address, Guid bodyId, CancellationToken ct) =>
        TryDownloadAsync(Blob(address, bodyId), ct);

    // -- Blob operations --

    private BlockBlobClient Blob(ConversationAddress address, Guid bodyId) =>
        _container.GetBlockBlobClient($"{Uri.EscapeDataString(address.TenantId)}/{address.ConversationId:N}/bodies/{bodyId:N}");

    private static async Task<byte[]?> TryDownloadAsync(BlockBlobClient blob, CancellationToken ct)
    {
        try
        {
            var response = await blob.DownloadContentAsync(ct);
            return response.Value.Content.ToArray();
        }
        catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static async Task<bool> AllBlocksStagedAsync(
        BlockBlobClient blob, ConversationBodyReference body, IReadOnlyList<string> blockIds, CancellationToken ct)
    {
        if (blockIds.Count == 0)
            return true;
        BlockList list;
        try
        {
            list = (await blob.GetBlockListAsync(BlockListTypes.Uncommitted, cancellationToken: ct)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.NotFound)
        {
            return false;
        }

        var staged = list.UncommittedBlocks.ToDictionary(block => block.Name, block => block.SizeLong);
        for (var index = 0; index < blockIds.Count; index++)
        {
            if (!staged.TryGetValue(blockIds[index], out var size) ||
                size != ConversationBodyLimits.ChunkLength(body.Utf8Bytes, index))
                return false;
        }
        return true;
    }

    /// <summary>False when another writer committed first (409/412).</summary>
    private static async Task<bool> TryCommitCreateOnlyAsync(BlockBlobClient blob, IReadOnlyList<string> blockIds, CancellationToken ct)
    {
        try
        {
            await blob.CommitBlockListAsync(blockIds, new CommitBlockListOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            }, ct);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is (int)HttpStatusCode.Conflict or (int)HttpStatusCode.PreconditionFailed)
        {
            return false;
        }
    }

    // -- Pure helpers --

    private static BodyCommitResult VerifyExisting(byte[] existing, ConversationBodyReference body) =>
        Matches(existing, body)
            ? new BodyCommitResult(BodyCommitOutcome.Committed, Decode(existing))
            : new BodyCommitResult(BodyCommitOutcome.Conflict, null);

    private static bool Matches(byte[] bytes, ConversationBodyReference body) =>
        bytes.Length == body.Utf8Bytes && string.Equals(ConversationBodies.Sha256Hex(bytes), body.Sha256, StringComparison.Ordinal);

    private static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static string[] ExpectedBlockIds(ConversationBodyReference body) =>
        body.Utf8Bytes == 0
            ? []
            : [.. Enumerable.Range(0, ConversationBodyLimits.ChunkCount(body.Utf8Bytes)).Select(BlockId)];

    private static string BlockId(int index) => Convert.ToBase64String(Encoding.ASCII.GetBytes($"{index:D6}"));
}
