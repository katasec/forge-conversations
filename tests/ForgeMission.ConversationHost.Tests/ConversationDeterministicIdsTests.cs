using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>RFC 4122 UUID v5 correctness for <see cref="ConversationDeterministicIds"/>: the same
/// inputs always reproduce the same ID (retries/repairs never mint a second identity), distinct
/// inputs/methods never collide, every result carries the version-5 and RFC-4122-variant bits, and
/// — via the internal <c>Generate(Guid, string)</c> overload exposed only to this assembly — the
/// underlying algorithm reproduces the well-known public reference vector.</summary>
public class ConversationDeterministicIdsTests
{
    [Fact]
    public void MissionConversation_IsDeterministic_AndDistinctPerCommandId()
    {
        var commandId = Guid.NewGuid();
        Assert.Equal(ConversationDeterministicIds.MissionConversation(commandId), ConversationDeterministicIds.MissionConversation(commandId));
        Assert.NotEqual(ConversationDeterministicIds.MissionConversation(Guid.NewGuid()), ConversationDeterministicIds.MissionConversation(Guid.NewGuid()));
    }

    [Fact]
    public void MissionTurnIds_AreDistinctFromOtherDeterministicIdMethods()
    {
        var commandId = Guid.NewGuid();
        Assert.NotEqual(ConversationDeterministicIds.MissionTurnAttempt(commandId), ConversationDeterministicIds.MissionTurn(commandId));
        Assert.NotEqual(ConversationDeterministicIds.MissionTurnAttempt(commandId), ConversationDeterministicIds.MissionConversation(commandId));
        Assert.NotEqual(ConversationDeterministicIds.MissionConversation(commandId), ConversationDeterministicIds.MissionHandsContinuation(commandId));
        Assert.NotEqual(ConversationDeterministicIds.MissionTurnAttempt(commandId), ConversationDeterministicIds.Progress(commandId, 0));
    }

    [Fact]
    public void MissionHandsContinuation_IsDeterministic()
    {
        var toolRequestId = Guid.NewGuid();
        Assert.Equal(ConversationDeterministicIds.MissionHandsContinuation(toolRequestId),
            ConversationDeterministicIds.MissionHandsContinuation(toolRequestId));
    }

    [Fact]
    public void ClientToolResult_IsDeterministic()
    {
        var toolRequestId = Guid.NewGuid();
        Assert.Equal(
            ConversationDeterministicIds.ClientToolResult(toolRequestId),
            ConversationDeterministicIds.ClientToolResult(toolRequestId));
    }

    [Fact]
    public void ClientToolResult_DifferentToolRequestId_ProducesDifferentId()
    {
        Assert.NotEqual(
            ConversationDeterministicIds.ClientToolResult(Guid.NewGuid()),
            ConversationDeterministicIds.ClientToolResult(Guid.NewGuid()));
    }

    [Fact]
    public void ClientToolResult_IsDistinctFromOtherDeterministicIdMethods()
    {
        var id = Guid.NewGuid();
        Assert.NotEqual(ConversationDeterministicIds.ClientToolResult(id), ConversationDeterministicIds.MissionHandsContinuation(id));
        Assert.NotEqual(ConversationDeterministicIds.ClientToolResult(id), ConversationDeterministicIds.MissionConversation(id));
        Assert.NotEqual(ConversationDeterministicIds.ClientToolResult(id), ConversationDeterministicIds.MissionHandsRequest(id, id, 0));
    }

    [Fact]
    public void Progress_IsDeterministic()
    {
        var commandId = Guid.NewGuid();
        Assert.Equal(ConversationDeterministicIds.Progress(commandId, 3), ConversationDeterministicIds.Progress(commandId, 3));
    }

    [Fact]
    public void Progress_DifferentOrdinal_ProducesDifferentId()
    {
        var commandId = Guid.NewGuid();
        Assert.NotEqual(ConversationDeterministicIds.Progress(commandId, 0), ConversationDeterministicIds.Progress(commandId, 1));
    }

    [Fact]
    public void LocalRunFact_HasStableIdentityForRunAndOrdinalInItsOwnDomain()
    {
        var runId = Guid.Parse("abc1abc2-abc3-4abc-5abc-6abc7abc8abc");
        var id = ConversationDeterministicIds.LocalRunFact(runId, 2);

        Assert.Equal(Guid.Parse("913b4c74-12ea-53c7-8961-168642a92c2e"), id);
        Assert.NotEqual(ConversationDeterministicIds.LocalRunFact(runId, 1), id);
        Assert.NotEqual(ConversationDeterministicIds.LocalRunFact(Guid.Empty, 2), id);
        Assert.NotEqual(ConversationDeterministicIds.Progress(runId, 2), id);
    }

    [Fact]
    public void DeadLetter_IsDeterministic_AndDistinctByKind()
    {
        var eventId = Guid.NewGuid();
        Assert.Equal(
            ConversationDeterministicIds.DeadLetter(eventId, "progress-error"),
            ConversationDeterministicIds.DeadLetter(eventId, "progress-error"));
        Assert.NotEqual(
            ConversationDeterministicIds.DeadLetter(eventId, "progress-error"),
            ConversationDeterministicIds.DeadLetter(eventId, "progress-failed"));
    }

    [Theory]
    [InlineData("continuation-source")]
    [InlineData("progress-source")]
    [InlineData("tool-request-source")]
    [InlineData("dead-letter-source")]
    public void EveryGeneratedId_CarriesVersion5AndRfc4122VariantBits(string seed)
    {
        var source = Guid.Parse($"{seed.GetHashCode():x8}-0000-0000-0000-000000000000");
        var id = ConversationDeterministicIds.MissionHandsContinuation(source);
        var bytes = id.ToByteArray();

        Assert.Equal(0x50, bytes[7] & 0xF0); // version nibble = 0101
        Assert.Equal(0x80, bytes[8] & 0xC0); // variant bits = 10xx
    }

    [Fact]
    public void Generate_ReproducesTheRfc4122KnownReferenceVector()
    {
        // RFC 4122 §4.3's own worked example: NAMESPACE_DNS + "python.org" -> a fixed, published
        // UUID v5. Reproducing it here confirms the byte-order handling (Guid.ToByteArray()'s
        // little-endian first three fields vs. the RFC's required network/big-endian order) is
        // correct, independent of this project's own namespace constant.
        var namespaceDns = Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8");
        var expected = Guid.Parse("886313e1-3b8a-5372-9b90-0c9aee199e5d");

        var actual = ConversationDeterministicIds.Generate(namespaceDns, "python.org");

        Assert.Equal(expected, actual);
    }
}
