using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>Where a run's execution stands relative to a completed safe boundary, as mirrored from
/// recorded facts. Informational only: <c>ExecutingProvider</c> survives a Host restart unchanged,
/// because the provider call runs in the runner, which owns the run outcome.</summary>
public enum MissionRunExecutionBoundary
{
    NotStarted,
    ExecutingProvider,
    WaitingForTool,
    Terminal,
}

/// <summary>
/// <c>MissionRunGrain</c>'s Orleans persistent state. <see cref="InterruptionEventId"/>/
/// <see cref="InterruptionOccurredAtUtc"/> are legacy: written by Host 0.4.0 and earlier when a
/// reactivation declared an interruption, never read now, and kept only so stored rows keep their
/// shape and these serializer IDs are never reused. A mutable class — imperatively updated in
/// place, never compared by value.
/// </summary>
[GenerateSerializer]
public sealed class MissionRunCheckpoint
{
    [Id(0)] public string TenantId { get; set; } = "";
    [Id(1)] public Guid RunId { get; set; }
    [Id(2)] public Guid ConversationId { get; set; }
    [Id(3)] public ConversationRunStatus Status { get; set; }
    [Id(4)] public MissionRunExecutionBoundary ExecutionBoundary { get; set; }
    [Id(5)] public Guid? InterruptionEventId { get; set; }
    [Id(6)] public DateTimeOffset? InterruptionOccurredAtUtc { get; set; }
    [Id(7)] public DateTimeOffset UpdatedAtUtc { get; set; }
}
