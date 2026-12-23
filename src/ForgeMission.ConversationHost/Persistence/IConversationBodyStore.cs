using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>The result of staging binary content or committing a body/content payload.</summary>
public enum BodyCommitOutcome
{
    /// <summary>Stage: the chunk is durably staged. Commit: the complete payload is stored and
    /// verified (now or already). Neither operation adopts content into conversation state.</summary>
    Committed,

    /// <summary>Required staging metadata/chunks are missing or unusable, or newly assembled bytes
    /// do not match the reference.</summary>
    Incomplete,

    /// <summary>Different descriptor, chunk bytes or stored payload under a reused identity.</summary>
    Conflict,
}

/// <summary><paramref name="Text"/> is the verified body when <see cref="BodyCommitOutcome.Committed"/>.</summary>
public sealed record BodyCommitResult(BodyCommitOutcome Outcome, string? Text);

/// <summary>A stored body that should exist is missing or does not match its reference.</summary>
public sealed class ConversationBodyUnavailableException(string message) : Exception(message);

/// <summary>
/// The Host's one Blob seam (Phase 54 Task 8, B7): the only reader and writer of conversation
/// bodies and binary content in <c>forgeconversationartifacts</c>, under
/// <c>{escaped-tenant}/{conversationId:N}/bodies/{bodyId:N}</c> or <c>contents/{contentId:N}/</c>.
/// Derives every path from the address and id; never accepts a path from a message.
/// </summary>
public interface IConversationBodyStore
{
    /// <summary>Stages one chunk as an uncommitted block (block id = index). Idempotent and
    /// order-free; an empty chunk stages nothing.</summary>
    Task StageAsync(ConversationAddress address, Guid bodyId, int index, ReadOnlyMemory<byte> bytes, CancellationToken ct);

    /// <summary>Commits the staged chunks of <paramref name="body"/> create-only and verifies size
    /// and SHA-256 by reading it back. A body that is already stored is verified the same way.</summary>
    Task<BodyCommitResult> CommitAsync(ConversationAddress address, ConversationBodyReference body, CancellationToken ct);

    /// <summary>Stores a body the Host composed itself. Rewriting identical content is a no-op;
    /// anything else throws.</summary>
    Task WriteAsync(ConversationAddress address, ConversationBodyReference body, string text, CancellationToken ct);

    /// <summary>Reads a committed body and verifies it; throws <see cref="ConversationBodyUnavailableException"/>
    /// when it is missing or does not match.</summary>
    Task<string> ReadAsync(ConversationAddress address, ConversationBodyReference body, CancellationToken ct);

    /// <summary>The committed bytes of <paramref name="bodyId"/>, or null when there is none.</summary>
    Task<byte[]?> ReadRawAsync(ConversationAddress address, Guid bodyId, CancellationToken ct);

    /// <summary>Stages exact binary bytes after create-only descriptor and chunk-hash receipts.
    /// Different metadata/bytes under the same identity conflict before block mutation.</summary>
    Task<BodyCommitOutcome> StageContentAsync(ConversationAddress address, MissionContentReference reference,
        int index, ReadOnlyMemory<byte> bytes, CancellationToken ct);

    /// <summary>Verifies ownership identity and commits the exact binary payload create-only.
    /// Missing staging is incomplete; different stored content conflicts.</summary>
    Task<BodyCommitOutcome> CommitContentAsync(ConversationAddress address, Guid expectedOwnerId,
        string slot, MissionContentReference reference, CancellationToken ct);

    /// <summary>Reads exact verified binary bytes, or throws <see cref="ConversationBodyUnavailableException"/>.
    /// Caller authority and canonical adoption belong to the conversation owner.</summary>
    Task<byte[]> ReadContentAsync(ConversationAddress address, MissionContentReference reference, CancellationToken ct);

    /// <summary>Removes a local fact's body once the grain confirms it was not adopted.</summary>
    Task DiscardLocalBodyAsync(ConversationAddress address, Guid bodyId, CancellationToken ct);

    /// <summary>Removes an unadopted local output and its bounded chunk receipts.</summary>
    Task DiscardLocalOutputAsync(ConversationAddress address, MissionContentReference reference, CancellationToken ct);
}
