using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Api;

/// <summary>What intake decided about a message's bodies.</summary>
public enum BodyIntakeOutcome
{
    Accepted,

    /// <summary>A reference is missing, malformed, over 4 MiB, not owned by this message, or an
    /// arguments body is not JSON.</summary>
    Invalid,

    /// <summary>A body's chunks are missing or do not assemble to its reference.</summary>
    Incomplete,

    /// <summary>A different body is already stored under a reference's id: the owning id was
    /// reused with different content.</summary>
    Conflict,
}

/// <summary><see cref="Texts"/> holds each committed body's text by body id when <see cref="BodyIntakeOutcome.Accepted"/>.</summary>
public sealed record BodyIntakeResult(BodyIntakeOutcome Outcome, string? Reason, IReadOnlyDictionary<Guid, string> Texts)
{
    public string Text(ConversationBodyReference reference) => Texts[reference.BodyId];
}

/// <summary>One body field a message may carry: its reference, the id that owns it, and its field
/// name, from which the reference's id must derive (B6).</summary>
public sealed record ExpectedBody(ConversationBodyReference? Reference, Guid OwnerId, string Field, bool Required = true, bool IsJson = false);

/// <summary>
/// The one intake rule for bodies (Phase 54 Task 8, B7), shared by the ingress and progress
/// consumers: every reference is checked first (owner id, 4 MiB), then each body is committed and
/// verified before any grain call. The grain only ever sees references to verified, stored bodies.
/// </summary>
public sealed class ConversationBodyIntake(IConversationBodyStore bodies)
{
    public async Task<BodyIntakeResult> CommitAsync(ConversationAddress address, IReadOnlyList<ExpectedBody> expected, CancellationToken ct)
    {
        if (Validate(expected) is { } invalid)
            return Rejected(BodyIntakeOutcome.Invalid, invalid);

        var texts = new Dictionary<Guid, string>();
        foreach (var body in expected)
        {
            if (body.Reference is not { } reference)
                continue;
            var result = await bodies.CommitAsync(address, reference, ct);
            if (result.Outcome == BodyCommitOutcome.Incomplete)
                return Rejected(BodyIntakeOutcome.Incomplete, $"The {body.Field} body is incomplete.");
            if (result.Outcome == BodyCommitOutcome.Conflict)
                return Rejected(BodyIntakeOutcome.Conflict, $"A different {body.Field} body was already recorded for this id.");
            if (body.IsJson && !IsJson(result.Text!))
                return Rejected(BodyIntakeOutcome.Invalid, $"The {body.Field} body is not JSON.");
            texts[reference.BodyId] = result.Text!;
        }

        return new BodyIntakeResult(BodyIntakeOutcome.Accepted, null, texts);
    }

    private static string? Validate(IReadOnlyList<ExpectedBody> expected)
    {
        foreach (var body in expected)
        {
            if (body.Reference is null)
            {
                if (body.Required)
                    return $"The {body.Field} body is required.";
                continue;
            }
            if (!ConversationBodies.IsValid(body.Reference))
                return $"The {body.Field} body reference is invalid or larger than {ConversationBodyLimits.MaxBodyBytes} bytes.";
            if (body.Reference.BodyId != ConversationDeterministicIds.Body(body.OwnerId, body.Field))
                return $"The {body.Field} body does not belong to this message.";
        }
        return null;
    }

    private static bool IsJson(string text)
    {
        try
        {
            JsonSerializer.Deserialize(text, ConversationContractsJsonContext.Default.JsonElement);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static BodyIntakeResult Rejected(BodyIntakeOutcome outcome, string reason) =>
        new(outcome, reason, new Dictionary<Guid, string>());
}
