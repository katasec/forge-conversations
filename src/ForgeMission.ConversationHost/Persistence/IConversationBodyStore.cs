using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>What committing a staged body produced.</summary>
public enum BodyCommitOutcome
{
    /// <summary>The body is stored and matches its reference (now or already).</summary>
    Committed,

    /// <summary>Chunks are missing, or the assembled bytes do not match the reference.</summary>
    Incomplete,

    /// <summary>A different body is already stored under this id: the owning id was reused with
    /// different content.</summary>
    Conflict,
}

/// <summary><paramref name="Text"/> is the verified body when <see cref="BodyCommitOutcome.Committed"/>.</summary>
public sealed record BodyCommitResult(BodyCommitOutcome Outcome, string? Text);

/// <summary>A stored body that should exist is missing or does not match its reference.</summary>
public sealed class ConversationBodyUnavailableException(string message) : Exception(message);

/// <summary>
/// The Host's one Blob seam (Phase 54 Task 8, B7): the only reader and writer of conversation
/// bodies in <c>forgeconversationartifacts</c>, at <c>{escaped-tenant}/{conversationId:N}/bodies/{bodyId:N}</c>.
/// Derives every path from the address and body id; never accepts a path from a message.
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
}
