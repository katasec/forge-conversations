using ForgeMission.Conversations.Contracts;
using Orleans;
using Orleans.Runtime;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>
/// The run state mirror for one run, keyed <c>{TenantId}|{RunId:N}</c>. It only applies facts
/// <see cref="ConversationGrain"/> has already durably recorded, and makes no grain calls of its own:
/// the runner owns the run outcome (Incident 2026-09-30). A Host restart does not interrupt a
/// provider call — that call runs in the runner, whose redelivery recovery or dead-letter handler
/// reports Interrupted/Failed as ordinary progress — so reactivation needs no repair here. Calling
/// back into <see cref="ConversationGrain"/> from an activation that grain started deadlocked both.
/// </summary>
public sealed class MissionRunGrain(
    [PersistentState("mission-run-checkpoint", "mission-run-checkpoint")] IPersistentState<MissionRunCheckpoint> checkpoint)
    : Grain, IMissionRunGrain
{
    // Derived from the grain's own key ({TenantId}|{RunId:N}) — never read back from checkpoint
    // state, so it is always available even on a MissionRunGrain's very first call, before any
    // WriteStateAsync has ever run.
    private string TenantId => this.GetPrimaryKeyString().Split('|', 2)[0];

    public async Task ApplyDurableEventAsync(MissionRunEventInput @event)
    {
        if (@event.Kind == ConversationEventKind.UserMessage)
            return; // No run-state change — AcceptCommandAsync already initialized the run.

        checkpoint.State.TenantId = TenantId;
        checkpoint.State.RunId = @event.RunId;
        checkpoint.State.ConversationId = @event.ConversationId;

        switch (@event.Kind)
        {
            case ConversationEventKind.RunStatus:
                ApplyRunStatus(@event.RunStatus!.Value);
                break;

            case ConversationEventKind.ParticipantStarted:
                checkpoint.State.Status = ConversationRunStatus.Running;
                checkpoint.State.ExecutionBoundary = MissionRunExecutionBoundary.ExecutingProvider;
                break;

            case ConversationEventKind.ParticipantMessage:
            case ConversationEventKind.Approval:
            case ConversationEventKind.Artifact:
            case ConversationEventKind.ToolResult:
            case ConversationEventKind.Error:
                // Preserve the existing non-terminal Status — each of these is itself a durable
                // safe boundary before any later provider call may begin.
                checkpoint.State.ExecutionBoundary = MissionRunExecutionBoundary.NotStarted;
                break;

            case ConversationEventKind.ToolRequested:
                checkpoint.State.Status = ConversationRunStatus.WaitingForTool;
                checkpoint.State.ExecutionBoundary = MissionRunExecutionBoundary.WaitingForTool;
                break;
        }

        checkpoint.State.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await checkpoint.WriteStateAsync();
    }

    public Task<ConversationRunStatus> GetStatusAsync() => Task.FromResult(checkpoint.State.Status);

    private void ApplyRunStatus(ConversationRunStatus status)
    {
        checkpoint.State.Status = status;
        checkpoint.State.ExecutionBoundary = status switch
        {
            ConversationRunStatus.Queued or ConversationRunStatus.Running => MissionRunExecutionBoundary.NotStarted,
            ConversationRunStatus.WaitingForTool => MissionRunExecutionBoundary.WaitingForTool,
            _ when IsTerminal(status) => MissionRunExecutionBoundary.Terminal,
            _ => checkpoint.State.ExecutionBoundary,
        };
    }

    private static bool IsTerminal(ConversationRunStatus status) => status is
        ConversationRunStatus.Completed or ConversationRunStatus.Rejected or
        ConversationRunStatus.Interrupted or ConversationRunStatus.Failed;
}
