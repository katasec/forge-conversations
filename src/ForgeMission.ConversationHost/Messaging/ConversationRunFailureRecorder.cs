using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Messaging;

/// <summary>The two grain acceptances of one recorded run failure.</summary>
public sealed record RunFailureAcceptance(ConversationProgressAcceptance Error, ConversationProgressAcceptance Failed);

/// <summary>
/// Records that a runner fact could never be applied: a UUID-v5-derived <c>Error</c> carrying a
/// Forge-authored reason, then <c>RunStatus: Failed</c>, so the run ends in the conversation's own
/// log rather than hanging. Shared by the dead-letter handler and progress body intake (Phase 54
/// Task 8). The reason is fixed Forge text, not a body: it travels as the Host-only
/// <see cref="ConversationProgressInput.ForgeReason"/>.
/// </summary>
public static class ConversationRunFailureRecorder
{
    public static async Task<RunFailureAcceptance> RecordAsync(IConversationGrain grain, ConversationProgress source, string kind, string reason)
    {
        var error = new ConversationProgress(
            ConversationDeterministicIds.DeadLetter(source.EventId, $"{kind}-error"),
            source.ConversationId, source.RunId, ConversationEventKind.Error, ConversationParticipant.Forge,
            null, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
        var errorAcceptance = await grain.RecordProgressAsync(new ConversationProgressInput(Serialize(error), reason));

        var failed = new ConversationProgress(
            ConversationDeterministicIds.DeadLetter(source.EventId, $"{kind}-failed"),
            source.ConversationId, source.RunId, ConversationEventKind.RunStatus, ConversationParticipant.Forge,
            null, null, null, null, null, null, null, ConversationRunStatus.Failed, DateTimeOffset.UtcNow);
        var failedAcceptance = await grain.RecordProgressAsync(new ConversationProgressInput(Serialize(failed)));

        return new RunFailureAcceptance(errorAcceptance, failedAcceptance);
    }

    private static string Serialize(ConversationProgress progress) =>
        JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);
}
