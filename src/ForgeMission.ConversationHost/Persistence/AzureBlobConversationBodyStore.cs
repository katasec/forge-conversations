using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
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
/// text mismatch deletes the blob. Binary content first persists immutable descriptor/chunk-hash
/// receipts, uses bounded verified reads, and deletes a bad new candidate only by its own ETag.
/// These storage operations never adopt content into conversation state.
/// </summary>
public sealed class AzureBlobConversationBodyStore(BlobServiceClient blobs, ConversationStorageOptions options) : IConversationBodyStore
{
    private readonly BlobContainerClient _container = blobs.GetBlobContainerClient(options.ArtifactContainerName);

    public Task StageAsync(ConversationAddress address, Guid bodyId, int index, ReadOnlyMemory<byte> bytes, CancellationToken ct) =>
        StageBlockAsync(Blob(address, bodyId), index, bytes, ct);

    public async Task<BodyCommitResult> CommitAsync(ConversationAddress address, ConversationBodyReference body, CancellationToken ct)
    {
        var blob = Blob(address, body.BodyId);
        if (await TryDownloadAsync(blob, ct) is { } existing)
            return VerifyExisting(existing, body);

        var blockIds = ExpectedBlockIds(body.Utf8Bytes);
        if (!await AllBlocksStagedAsync(blob, body.Utf8Bytes, blockIds, ct))
            return new BodyCommitResult(BodyCommitOutcome.Incomplete, null);

        if (await TryCommitCreateOnlyAsync(blob, blockIds, ct) is null)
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

    public async Task DiscardLocalBodyAsync(ConversationAddress address, Guid bodyId, CancellationToken ct) =>
        await Blob(address, bodyId).DeleteIfExistsAsync(cancellationToken: ct);

    public async Task DiscardLocalOutputAsync(ConversationAddress address, MissionContentReference reference, CancellationToken ct)
    {
        var expected = ValidateContentReference(reference);
        var descriptor = ContentBlob(address, reference.ContentId, "descriptor");
        var stored = await DownloadBoundedAsync(descriptor, expected.Length, ct);
        if (stored.Bytes is null || !stored.Bytes.AsSpan().SequenceEqual(expected))
            return;
        await ContentBlob(address, reference.ContentId, "payload").DeleteIfExistsAsync(cancellationToken: ct);
        await DeleteLocalOutputReceiptsAsync(address, reference, ct);
        await descriptor.DeleteIfExistsAsync(cancellationToken: ct);
    }

    private async Task DeleteLocalOutputReceiptsAsync(ConversationAddress address, MissionContentReference reference, CancellationToken ct)
    {
        var prefix = ContentPath(address, reference.ContentId) + "receipts/";
        var count = ConversationBodyLimits.ChunkCount((int)reference.ByteLength);
        await foreach (var receipt in _container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, ct))
        {
            var suffix = receipt.Name.AsSpan(prefix.Length);
            if (suffix.Length == 6 && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                index < count)
                await ContentBlob(address, reference.ContentId, $"receipts/{index:D6}").DeleteIfExistsAsync(cancellationToken: ct);
        }
    }

    public async Task<BodyCommitOutcome> StageContentAsync(ConversationAddress address, MissionContentReference reference,
        int index, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        var descriptor = ValidateContentReference(reference);
        var length = (int)reference.ByteLength;
        if (index < 0 || index >= ConversationBodyLimits.ChunkCount(length))
            throw new ArgumentOutOfRangeException(nameof(index));
        if (bytes.Length != ConversationBodyLimits.ChunkLength(length, index))
            throw new ArgumentException("Chunk length does not match its reference.", nameof(bytes));
        ct.ThrowIfCancellationRequested();
        var chunk = bytes.ToArray();
        if (!await EnsureImmutableAsync(ContentBlob(address, reference.ContentId, "descriptor"), descriptor, ct))
            return BodyCommitOutcome.Conflict;
        var receipt = Encoding.ASCII.GetBytes(ConversationBodies.Sha256Hex(chunk));
        if (!await EnsureImmutableAsync(ContentBlob(address, reference.ContentId, $"receipts/{index:D6}"), receipt, ct))
            return BodyCommitOutcome.Conflict;
        await StageBlockAsync(ContentBlob(address, reference.ContentId, "payload"), index, chunk, ct);
        return BodyCommitOutcome.Committed;
    }

    public async Task<BodyCommitOutcome> CommitContentAsync(ConversationAddress address, Guid expectedOwnerId,
        string slot, MissionContentReference reference, CancellationToken ct)
    {
        var descriptor = ValidateContentReference(reference);
        ValidateContentOwner(expectedOwnerId, slot, reference.ContentId);
        var storedDescriptor = await DownloadBoundedAsync(ContentBlob(address, reference.ContentId, "descriptor"), descriptor.Length, ct);
        if (!storedDescriptor.Exists)
            return BodyCommitOutcome.Incomplete;
        if (storedDescriptor.Bytes is null || !storedDescriptor.Bytes.AsSpan().SequenceEqual(descriptor))
            return BodyCommitOutcome.Conflict;
        var length = (int)reference.ByteLength;
        if (!await HasContentReceiptsAsync(address, reference.ContentId, length, ct))
            return BodyCommitOutcome.Incomplete;
        var blob = ContentBlob(address, reference.ContentId, "payload");
        var existing = await DownloadBoundedAsync(blob, length, ct);
        if (existing.Exists)
            return MatchesContent(existing.Bytes, reference) ? BodyCommitOutcome.Committed : BodyCommitOutcome.Conflict;
        var blockIds = ExpectedBlockIds(length);
        if (!await AllBlocksStagedAsync(blob, length, blockIds, ct))
            return await VerifyContentCommitAsync(blob, reference, null, ct);
        var candidate = await TryCommitCreateOnlyAsync(blob, blockIds, ct);
        return await VerifyContentCommitAsync(blob, reference, candidate, ct);
    }

    public async Task<byte[]> ReadContentAsync(ConversationAddress address, MissionContentReference reference, CancellationToken ct)
    {
        var descriptor = ValidateContentReference(reference);
        var stored = await DownloadBoundedAsync(ContentBlob(address, reference.ContentId, "descriptor"), descriptor.Length, ct);
        if (stored.Bytes is null || !stored.Bytes.AsSpan().SequenceEqual(descriptor))
            throw new ConversationBodyUnavailableException($"Content {reference.ContentId} has a missing or corrupt descriptor.");
        var payload = await DownloadBoundedAsync(ContentBlob(address, reference.ContentId, "payload"), (int)reference.ByteLength, ct);
        return MatchesContent(payload.Bytes, reference)
            ? payload.Bytes!
            : throw new ConversationBodyUnavailableException($"Content {reference.ContentId} is missing or corrupt.");
    }

    // -- Blob operations --

    private BlockBlobClient Blob(ConversationAddress address, Guid bodyId) =>
        _container.GetBlockBlobClient($"{Uri.EscapeDataString(address.TenantId)}/{address.ConversationId:N}/bodies/{bodyId:N}");

    private BlockBlobClient ContentBlob(ConversationAddress address, Guid contentId, string suffix) =>
        _container.GetBlockBlobClient(ContentPath(address, contentId) + suffix);

    private static string ContentPath(ConversationAddress address, Guid contentId) =>
        $"{Uri.EscapeDataString(address.TenantId)}/{address.ConversationId:N}/contents/{contentId:N}/";

    private static async Task StageBlockAsync(BlockBlobClient blob, int index, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (bytes.IsEmpty)
            return;
        using var content = new MemoryStream(bytes.ToArray(), writable: false);
        await blob.StageBlockAsync(BlockId(index), content, cancellationToken: ct);
    }

    private static async Task<bool> EnsureImmutableAsync(BlockBlobClient blob, byte[] bytes, CancellationToken ct)
    {
        try
        {
            using var content = new MemoryStream(bytes, writable: false);
            await blob.UploadAsync(content, new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            }, ct);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is (int)HttpStatusCode.Conflict or (int)HttpStatusCode.PreconditionFailed)
        {
            var existing = await DownloadBoundedAsync(blob, bytes.Length, ct);
            return existing.Bytes is not null && existing.Bytes.AsSpan().SequenceEqual(bytes);
        }
    }

    private static async Task<(bool Exists, byte[]? Bytes)> DownloadBoundedAsync(BlockBlobClient blob, int expectedLength, CancellationToken ct)
    {
        try
        {
            var response = await blob.DownloadStreamingAsync(cancellationToken: ct);
            await using var stream = response.Value.Content;
            if (response.Value.Details.ContentLength != expectedLength)
                return (true, null);
            var bytes = new byte[expectedLength];
            try
            {
                await stream.ReadExactlyAsync(bytes, ct);
            }
            catch (EndOfStreamException)
            {
                return (true, null);
            }
            var extra = new byte[1];
            return await stream.ReadAsync(extra, ct) == 0 ? (true, bytes) : (true, null);
        }
        catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.NotFound)
        {
            return (false, null);
        }
    }

    private async Task<bool> HasContentReceiptsAsync(ConversationAddress address, Guid contentId, int length, CancellationToken ct)
    {
        for (var index = 0; index < ConversationBodyLimits.ChunkCount(length); index++)
        {
            var receipt = await DownloadBoundedAsync(ContentBlob(address, contentId, $"receipts/{index:D6}"), 64, ct);
            if (receipt.Bytes is null)
                return false;
            var hash = Encoding.ASCII.GetString(receipt.Bytes);
            if (!IsSha256(hash) || (length == 0 && hash != ConversationBodies.Sha256Hex(ReadOnlySpan<byte>.Empty)))
                return false;
        }
        return true;
    }

    private static async Task<BodyCommitOutcome> VerifyContentCommitAsync(BlockBlobClient blob,
        MissionContentReference reference, ETag? candidate, CancellationToken ct)
    {
        var stored = await DownloadBoundedAsync(blob, (int)reference.ByteLength, ct);
        if (MatchesContent(stored.Bytes, reference))
            return BodyCommitOutcome.Committed;
        if (candidate is null)
            return stored.Exists ? BodyCommitOutcome.Conflict : BodyCommitOutcome.Incomplete;
        await blob.DeleteIfExistsAsync(conditions: new BlobRequestConditions { IfMatch = candidate.Value }, cancellationToken: ct);
        return BodyCommitOutcome.Incomplete;
    }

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
        BlockBlobClient blob, int byteLength, IReadOnlyList<string> blockIds, CancellationToken ct)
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
                size != ConversationBodyLimits.ChunkLength(byteLength, index))
                return false;
        }
        return true;
    }

    /// <summary>The new candidate ETag, or null when another writer committed first (409/412).</summary>
    private static async Task<ETag?> TryCommitCreateOnlyAsync(BlockBlobClient blob, IReadOnlyList<string> blockIds, CancellationToken ct)
    {
        try
        {
            var committed = await blob.CommitBlockListAsync(blockIds, new CommitBlockListOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            }, ct);
            return committed.Value.ETag;
        }
        catch (RequestFailedException ex) when (ex.Status is (int)HttpStatusCode.Conflict or (int)HttpStatusCode.PreconditionFailed)
        {
            return null;
        }
    }

    // -- Pure helpers --

    private static byte[] ValidateContentReference(MissionContentReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.ContentId == Guid.Empty || reference.Kind is not (MissionContentKind.Input or MissionContentKind.Output))
            throw new ArgumentException("Content identity or kind is invalid.", nameof(reference));
        if (reference.ByteLength < 0 || reference.ByteLength > MissionContentLimits.MaxContentBytes)
            throw new ArgumentOutOfRangeException(nameof(reference), "Content length is outside its fixed bound.");
        if (!IsSha256(reference.Sha256))
            throw new ArgumentException("Content SHA-256 must be 64 lowercase hexadecimal characters.", nameof(reference));
        var mediaType = reference.ContentType;
        if (string.IsNullOrWhiteSpace(mediaType) || mediaType.Length > MissionContentLimits.MaxDescriptorBytes ||
            mediaType.Contains('\r') || mediaType.Contains('\n') || !MediaTypeHeaderValue.TryParse(mediaType, out _))
            throw new ArgumentException("Content media type is invalid.", nameof(reference));
        var descriptor = JsonSerializer.SerializeToUtf8Bytes(reference, ConversationContractsJsonContext.Default.MissionContentReference);
        if (descriptor.Length > MissionContentLimits.MaxDescriptorBytes)
            throw new ArgumentException("Content descriptor exceeds its fixed bound.", nameof(reference));
        return descriptor;
    }

    private static void ValidateContentOwner(Guid ownerId, string slot, Guid contentId)
    {
        if (ownerId == Guid.Empty || string.IsNullOrWhiteSpace(slot))
            throw new ArgumentException("Content owner and slot are required.");
        if (contentId != ConversationDeterministicIds.Body(ownerId, "mission-content/" + slot))
            throw new ArgumentException("Content identity does not match its owner and slot.", nameof(contentId));
    }

    private static bool IsSha256(string? hash) =>
        hash is { Length: 64 } && hash.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool MatchesContent(byte[]? bytes, MissionContentReference reference) =>
        bytes is not null && bytes.Length == reference.ByteLength &&
        string.Equals(ConversationBodies.Sha256Hex(bytes), reference.Sha256, StringComparison.Ordinal);

    private static BodyCommitResult VerifyExisting(byte[] existing, ConversationBodyReference body) =>
        Matches(existing, body)
            ? new BodyCommitResult(BodyCommitOutcome.Committed, Decode(existing))
            : new BodyCommitResult(BodyCommitOutcome.Conflict, null);

    private static bool Matches(byte[] bytes, ConversationBodyReference body) =>
        bytes.Length == body.Utf8Bytes && string.Equals(ConversationBodies.Sha256Hex(bytes), body.Sha256, StringComparison.Ordinal);

    private static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static string[] ExpectedBlockIds(int byteLength) =>
        byteLength == 0
            ? []
            : [.. Enumerable.Range(0, ConversationBodyLimits.ChunkCount(byteLength)).Select(BlockId)];

    private static string BlockId(int index) => Convert.ToBase64String(Encoding.ASCII.GetBytes($"{index:D6}"));
}
