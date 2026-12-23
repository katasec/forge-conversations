using System.Text.Json;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>
/// <c>ConversationGrain</c>'s journaled state (Phase 54) — a compact operational view, not history.
/// It is stored as the <c>s-state</c> row in the conversation's own event partition and committed in
/// the same entity-group transaction as the events it folds, so the two can never disagree.
/// <see cref="Apply"/> is the only mutation: a deterministic fold of one
/// <see cref="ConversationTransition"/>, run both by Orleans on the confirmed view and by the storage
/// adapter on the state it writes. Contracts values appear only as source-generated JSON text.
/// </summary>
[GenerateSerializer]
public sealed class ConversationState
{
    [Id(0)] public string TenantId { get; set; } = "";
    [Id(1)] public Guid ConversationId { get; set; }
    [Id(3)] public Guid? ActiveRunId { get; set; }
    [Id(4)] public long LastSequence { get; set; }
    [Id(5)] public ConversationRunStatus Status { get; set; }
    [Id(7)] public DateTimeOffset UpdatedAtUtc { get; set; }

    /// <summary>The active run's full accepted start command, retained until the run is terminal so a
    /// Hands result can derive its continuation without querying another store.</summary>
    [Id(8)] public string? ActiveStartCommandJson { get; set; }

    /// <summary>Saved as a number: see <see cref="ConversationPurpose"/>.</summary>
    [Id(10)] public ConversationPurpose Purpose { get; set; }
    [Id(11)] public Guid? ProjectId { get; set; }

    // Generic mission hands. Only a Host-dispatched generic command may originate a hands pause.
    [Id(13)] public string? MissionHandsLaunchJson { get; set; }
    [Id(14)] public string? MissionHandsAttachmentJson { get; set; }
    /// <summary>The outstanding request as <see cref="MissionToolRequestWire"/> JSON: its arguments are a body.</summary>
    [Id(15)] public string? MissionHandsRequestJson { get; set; }
    [Id(16)] public Guid? MissionHandsCompletedToolRequestId { get; set; }
    [Id(17)] public Guid? MissionHandsCompletedCommandId { get; set; }
    [Id(18)] public long? MissionHandsResultSequence { get; set; }
    [Id(19)] public string? MissionHandsCompletedResultJson { get; set; }
    [Id(21)] public bool MissionHandsCancelled { get; set; }
    [Id(22)] public bool MissionHandsInFlight { get; set; }
    [Id(23)] public string? MissionHandsPendingAttachmentJson { get; set; }
    [Id(24)] public bool MissionHandsInterrupted { get; set; }
    [Id(25)] public string? MissionHandsTerminalReason { get; set; }
    [Id(26)] public Guid? MissionHandsExpectedCommandId { get; set; }

    /// <summary>The runner's saved continuation for the outstanding hands request. Host-only: never in
    /// an event, a snapshot, or a work item. Set and cleared with <see cref="MissionHandsRequestJson"/>.</summary>
    [Id(27)] public string? MissionHandsContinuationBodyJson { get; set; }

    /// <summary>The immutable launch the Mission Conversation was created with.</summary>
    [Id(28)] public string? MissionConversationLaunchJson { get; set; }

    /// <summary>Mission commands committed as owed but not yet accepted by Service Bus (D10).</summary>
    [Id(36)] public List<OwedDispatch> OwedDispatches { get; set; } = [];

    /// <summary>Server-only produced-file manifest, retained with the outstanding continuation.</summary>
    [Id(38)] public string? MissionHandsProducedFilesBodyJson { get; set; }

    /// <summary>The accepted local run and its latest lease, retained for start receipt replay after termination.</summary>
    [Id(39)] public LocalRunCheckpoint? LocalRun { get; set; }

    /// <summary>Folds one transition: its events in order, then its facts.</summary>
    public void Apply(ConversationTransition transition)
    {
        foreach (var item in transition.Events)
            ApplyEvent(DeserializeEvent(item.EventJson), ConversationBodyJson.DeserializeEvent(item.BodiesJson));
        foreach (var fact in transition.Facts)
            ApplyFact(fact);
        if (transition.UpdatedAtUtc is { } updatedAt)
            UpdatedAtUtc = updatedAt;
    }

    public static bool IsTerminal(ConversationRunStatus status) => status is
        ConversationRunStatus.Completed or ConversationRunStatus.Rejected or
        ConversationRunStatus.Interrupted or ConversationRunStatus.Failed;

    private void ApplyEvent(ConversationEvent stored, ConversationEventBodies? bodies)
    {
        LastSequence = Math.Max(LastSequence, stored.Sequence);
        switch (stored.Kind)
        {
            case ConversationEventKind.RunStatus:
                Status = stored.RunStatus!.Value;
                var terminal = IsTerminal(stored.RunStatus.Value);
                ActiveRunId = terminal ? null : stored.RunId;
                if (terminal)
                {
                    ActiveStartCommandJson = null;
                    if (LocalRun is { } local)
                        LocalRun = local with { OpenSteps = [] };
                }
                break;
        }
    }

    private void ApplyFact(ConversationFact fact)
    {
        switch (fact)
        {
            case MissionConversationCreated created:
                SetIdentity(created.TenantId, created.ConversationId);
                Purpose = ConversationPurpose.MissionConversation;
                ProjectId = created.ProjectId;
                MissionConversationLaunchJson = created.LaunchJson;
                break;
            case RunStarted started:
                ActiveStartCommandJson = started.StartCommandJson;
                MissionHandsExpectedCommandId = started.HandsExpectedCommandId;
                break;
            case LocalRunStarted local:
                LocalRun = new(local.StartCommandId, local.ExpiresAtUtc, local.ExpiresAtUtc, 0);
                break;
            case LocalRunRenewed renewal when LocalRun is { } local:
                LocalRun = local with { RenewalNumber = renewal.RenewalNumber, ExpiresAtUtc = renewal.ExpiresAtUtc };
                break;
            case LocalRunFactStaged staged when LocalRun is { } local:
                LocalRun = local with { Pending = staged.Pending };
                break;
            case LocalRunFactAppended appended when LocalRun is { } local:
                ApplyLocalRunFact(local, appended);
                break;
            case LocalRunPendingCleared when LocalRun is { } local:
                LocalRun = local with { Pending = null };
                break;
            case DispatchOwed owed:
                if (!OwedDispatches.Exists(x => x.CommandId == owed.CommandId))
                    OwedDispatches.Add(new OwedDispatch(owed.CommandId, owed.CommandJson, owed.MissionInputText));
                break;
            case DispatchSent sent:
                OwedDispatches.RemoveAll(x => x.CommandId == sent.CommandId);
                break;
            default:
                ApplyHandsFact(fact);
                break;
        }
    }

    private void ApplyLocalRunFact(LocalRunCheckpoint local, LocalRunFactAppended appended)
    {
        if (appended.StepOrdinal is { } stepOrdinal)
        {
            if (appended.Step is { } step)
                local.OpenSteps[stepOrdinal] = step;
            else
                local.OpenSteps.Remove(stepOrdinal);
        }
        LocalRun = local with { LastOrdinal = appended.Ordinal, Pending = null };
    }

    private void ApplyHandsFact(ConversationFact fact)
    {
        switch (fact)
        {
            case HandsAttached attached:
                MissionHandsLaunchJson ??= attached.PinLaunchJson;
                if (attached.AsPending)
                    MissionHandsPendingAttachmentJson = attached.AttachmentJson;
                else
                    MissionHandsAttachmentJson = attached.AttachmentJson;
                break;
            case HandsDetached detached:
                MissionHandsAttachmentJson = detached.PromotedAttachmentJson;
                MissionHandsPendingAttachmentJson = null;
                MissionHandsInFlight = false;
                break;
            case HandsRequested requested:
                MissionHandsRequestJson = requested.RequestWireJson;
                MissionHandsContinuationBodyJson = requested.ContinuationBodyJson;
                MissionHandsProducedFilesBodyJson = requested.ProducedFilesBodyJson;
                MissionHandsCancelled = false;
                MissionHandsInterrupted = false;
                MissionHandsTerminalReason = null;
                MissionHandsInFlight = false;
                break;
            case HandsClaimed:
                MissionHandsInFlight = true;
                break;
            case HandsResultAccepted accepted:
                ClearOutstandingHandsRequest();
                MissionHandsExpectedCommandId = accepted.ExpectedContinuationCommandId;
                CompleteHandsRequest(accepted.ToolRequestId, accepted.CommandId, accepted.ResultJson, accepted.ResultSequence);
                break;
            case HandsCancelled cancelled:
                ClearOutstandingHandsRequest();
                MissionHandsCancelled = true;
                CompleteHandsRequest(cancelled.ToolRequestId, cancelled.CommandId, cancelled.ResultJson, cancelled.ResultSequence);
                break;
            case HandsInterrupted interrupted:
                ClearOutstandingHandsRequest();
                MissionHandsAttachmentJson = interrupted.PromotedAttachmentJson;
                MissionHandsPendingAttachmentJson = null;
                MissionHandsCancelled = false;
                MissionHandsInterrupted = true;
                MissionHandsTerminalReason = interrupted.Reason;
                CompleteHandsRequest(interrupted.ToolRequestId, interrupted.CommandId, interrupted.ResultJson, interrupted.ResultSequence);
                break;
            default:
                throw new InvalidOperationException($"Unhandled conversation fact '{fact.GetType().Name}'.");
        }
    }

    private void SetIdentity(string tenantId, Guid conversationId)
    {
        TenantId = tenantId;
        ConversationId = conversationId;
    }

    private void ClearOutstandingHandsRequest()
    {
        MissionHandsRequestJson = null;
        MissionHandsContinuationBodyJson = null;
        MissionHandsProducedFilesBodyJson = null;
        MissionHandsInFlight = false;
    }

    private void CompleteHandsRequest(Guid toolRequestId, Guid commandId, string resultJson, long resultSequence)
    {
        MissionHandsCompletedToolRequestId = toolRequestId;
        MissionHandsCompletedCommandId = commandId;
        MissionHandsCompletedResultJson = resultJson;
        MissionHandsResultSequence = resultSequence;
    }

    private static ConversationEvent DeserializeEvent(string json) =>
        JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)
        ?? throw new InvalidOperationException("Transition EventJson deserialized to null.");
}

/// <summary>One mission command committed as owed, keyed by its stable command id.</summary>
[GenerateSerializer]
public sealed record OwedDispatch(
    [property: Id(0)] Guid CommandId,
    [property: Id(1)] string CommandJson,
    [property: Id(2)] string? MissionInputText = null);

[GenerateSerializer]
public sealed record LocalRunCheckpoint([property: Id(0)] Guid StartCommandId,
    [property: Id(1)] DateTimeOffset InitialExpiresAtUtc, [property: Id(2)] DateTimeOffset ExpiresAtUtc,
    [property: Id(3)] int RenewalNumber)
{
    [Id(4)] public int LastOrdinal { get; init; }
    [Id(5)] public PendingLocalRunFact? Pending { get; init; }
    [Id(6)] public Dictionary<int, LocalRunStep> OpenSteps { get; init; } = [];
}

[GenerateSerializer]
public sealed record PendingLocalRunFact([property: Id(0)] int Ordinal, [property: Id(1)] string HeaderJson);

public enum LocalRunModelProgress { None = 0, Requested = 1, Succeeded = 2, Failed = 3 }

[GenerateSerializer]
public sealed record LocalRunStep([property: Id(0)] string ExpertName, [property: Id(1)] string StepKey,
    [property: Id(2)] int Attempt, [property: Id(3)] string ExpertKind,
    [property: Id(4)] LocalRunModelProgress ModelProgress = LocalRunModelProgress.None);
