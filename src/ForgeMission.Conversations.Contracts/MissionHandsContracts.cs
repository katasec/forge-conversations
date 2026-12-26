using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeMission.Conversations.Contracts;

/// <summary>Closed durable profile vocabulary.  A caller can acknowledge but cannot select it.</summary>
public enum MissionHandsProfile
{
    [JsonStringEnumMemberName("noHands")] NoHands,
    [JsonStringEnumMemberName("projectWorkspace")] ProjectWorkspace,
    [JsonStringEnumMemberName("projectWorkspaceAndTerminal")] ProjectWorkspaceAndTerminal,
}

/// <summary>Opaque, profile-pinned mission provenance retained by the Conversation owner.</summary>
public sealed record DurableMissionLaunch(
    Guid MissionVersionId,
    int VersionNumber,
    string DefinitionHash,
    string Definition,
    MissionHandsProfile Profile,
    DurableMissionPackage? Package = null);

/// <summary>
/// Immutable value package supplied with a generic durable launch. It carries the executable
/// declaration, resolved content and the pinned provider/model selections.
/// </summary>
[method: JsonConstructor]
public sealed record DurableMissionPackage(
    int FormatVersion,
    string PackageHash,
    string MissionSource,
    string RootMissionName,
    string RootInputName,
    DurableResolvedExpert[] ResolvedExperts,
    DurableMissionAsset[]? Assets = null)
{
    public MissionModelSelection? Selection { get; init; }
    public MissionProviderSelection[]? ProviderSelections { get; init; }

    public DurableMissionPackage(int FormatVersion, string PackageHash, string MissionSource,
        string RootMissionName, string RootInputName, DurableResolvedExpert[] ResolvedExperts)
        : this(FormatVersion, PackageHash, MissionSource, RootMissionName, RootInputName, ResolvedExperts, null) { }

    public void Deconstruct(out int formatVersion, out string packageHash, out string missionSource,
        out string rootMissionName, out string rootInputName, out DurableResolvedExpert[] resolvedExperts)
        => (formatVersion, packageHash, missionSource, rootMissionName, rootInputName, resolvedExperts) =
            (FormatVersion, PackageHash, MissionSource, RootMissionName, RootInputName, ResolvedExperts);
}

/// <summary>One named subscription profile in a format 2 package.</summary>
public sealed record MissionProviderSelection(string ProfileName, MissionModelSelection Selection);

/// <summary>The provider and model pinned for execution.</summary>
public sealed record MissionModelSelection(string Provider, string Model)
{
    public bool IsSupported() => this is
        { Provider: "openai", Model: "gpt-4o" or "gpt-4o-mini" or "gpt-6-luna" } or
        { Provider: "anthropic", Model: "claude-haiku-4-5-20251001" or "claude-opus-5-5" };
}

/// <summary>One declared package file; its path, bytes and hash are validated by Core.</summary>
public sealed record DurableMissionAsset(string Path, string ContentType, byte[] Bytes, string Sha256);

/// <summary>One already-resolved expert, retained as bounded immutable content rather than a
/// Worker image path or a registry reference.</summary>
public sealed record DurableResolvedExpert(
    string Name,
    string LockSource,
    string LockPath,
    string LockHash,
    string ExpertMarkdown);

/// <summary>
/// The single owner of "are these the same pinned launch?" — a security-relevant durable rule
/// (create idempotency, attachment-vs-pinned refusal, hands-request correlation), so it has one
/// implementation rather than one per caller.
/// <para>
/// It exists because <see cref="DurableMissionPackage.ResolvedExperts"/> is an array, which the
/// generated record comparer compares by reference: two launches that crossed JSON are never
/// <c>==</c>, even when every value matches. Every pinned launch is stored serialized, so a
/// re-registration always compares a fresh instance against a deserialized one.
/// </para>
/// Comparison is ordinal throughout: these are hashes, identifiers, and exact content, never
/// display text.
/// </summary>
public static class DurableMissionLaunchComparison
{
    /// <summary>Structural equality over every immutable launch field, including definition
    /// content and the whole resolved package. Two nulls are the same launch; one null is not.</summary>
    public static bool SameLaunch(DurableMissionLaunch? left, DurableMissionLaunch? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return left.MissionVersionId == right.MissionVersionId &&
            left.VersionNumber == right.VersionNumber &&
            string.Equals(left.DefinitionHash, right.DefinitionHash, StringComparison.Ordinal) &&
            string.Equals(left.Definition, right.Definition, StringComparison.Ordinal) &&
            left.Profile == right.Profile &&
            SamePackage(left.Package, right.Package);
    }

    /// <summary>Structural equality over the frozen package and every resolved expert. A missing
    /// package matches only another missing package — a schema-4 launch is never the same value
    /// as a package-bearing one.</summary>
    public static bool SamePackage(DurableMissionPackage? left, DurableMissionPackage? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return left.FormatVersion == right.FormatVersion &&
            string.Equals(left.PackageHash, right.PackageHash, StringComparison.Ordinal) &&
            string.Equals(left.MissionSource, right.MissionSource, StringComparison.Ordinal) &&
            string.Equals(left.RootMissionName, right.RootMissionName, StringComparison.Ordinal) &&
            string.Equals(left.RootInputName, right.RootInputName, StringComparison.Ordinal) &&
            left.Selection == right.Selection &&
            SameProviderSelections(left.ProviderSelections, right.ProviderSelections) &&
            left.ResolvedExperts.Length == right.ResolvedExperts.Length &&
            left.ResolvedExperts.Zip(right.ResolvedExperts).All(pair =>
                string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal) &&
                string.Equals(pair.First.LockSource, pair.Second.LockSource, StringComparison.Ordinal) &&
                string.Equals(pair.First.LockPath, pair.Second.LockPath, StringComparison.Ordinal) &&
                string.Equals(pair.First.LockHash, pair.Second.LockHash, StringComparison.Ordinal) &&
                string.Equals(pair.First.ExpertMarkdown, pair.Second.ExpertMarkdown, StringComparison.Ordinal)) &&
            SameAssets(left.Assets ?? [], right.Assets ?? []);
    }

    private static bool SameProviderSelections(MissionProviderSelection[]? left, MissionProviderSelection[]? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return left.OrderBy(entry => entry?.ProfileName, StringComparer.Ordinal)
            .SequenceEqual(right.OrderBy(entry => entry?.ProfileName, StringComparer.Ordinal));
    }

    private static bool SameAssets(DurableMissionAsset[] left, DurableMissionAsset[] right)
        => left.Length == right.Length && left.OrderBy(asset => asset.Path, StringComparer.Ordinal)
                .Zip(right.OrderBy(asset => asset.Path, StringComparer.Ordinal)).All(pair =>
                    string.Equals(pair.First.Path, pair.Second.Path, StringComparison.Ordinal) &&
                    string.Equals(pair.First.ContentType, pair.Second.ContentType, StringComparison.Ordinal) &&
                    string.Equals(pair.First.Sha256, pair.Second.Sha256, StringComparison.Ordinal) &&
                    pair.First.Bytes.AsSpan().SequenceEqual(pair.Second.Bytes));
}

/// <summary>Where one Hands request stands. Each member keeps the number it had before 0.15.0,
/// because code compiled against an older Contracts has those numbers built in; the deleted
/// number 2 (awaiting tool confirmation) is never reused.</summary>
public enum MissionHandsStatus
{
    /// <summary>A client is attached and the request, if any, is ready for it; reported by the
    /// Host from <c>AttachMissionHands</c>, <c>DetachMissionHands</c> (promoting a pending
    /// attachment), forge-runner's Hands request when a client is attached, and the Hands work
    /// reads.</summary>
    [JsonStringEnumMemberName("attached")] Attached = 0,
    /// <summary>A request is waiting because no client is attached, or the Host refused the
    /// Hands command with a reason; reported by the Host.</summary>
    [JsonStringEnumMemberName("awaitingHands")] AwaitingHands = 1,
    /// <summary>A client claimed the request and is running it; reported by the Host from
    /// <c>ClaimMissionHandsWork</c>, <c>AttachMissionHands</c> while the work is in flight, and the
    /// Hands work reads.</summary>
    [JsonStringEnumMemberName("inFlight")] InFlight = 3,
    /// <summary>The client's result is recorded, or no request is outstanding; reported by the
    /// Host from <c>SubmitMissionHandsResult</c>, <c>DetachMissionHands</c> when nothing is
    /// outstanding, and the Hands work reads.</summary>
    [JsonStringEnumMemberName("completed")] Completed = 4,
    /// <summary>The client cancelled the request; reported by the Host from
    /// <c>CancelMissionHandsAttempt</c> and the Hands work reads.</summary>
    [JsonStringEnumMemberName("cancelled")] Cancelled = 5,
    /// <summary>A reconnected client could not prove the earlier work stopped; reported by the
    /// Host from <c>RecoverMissionHandsInFlight</c> and the Hands work reads.</summary>
    [JsonStringEnumMemberName("interrupted")] Interrupted = 6,
}

public enum MissionToolOutcome
{
    [JsonStringEnumMemberName("succeeded")] Succeeded,
    [JsonStringEnumMemberName("deniedOutOfProfile")] DeniedOutOfProfile,
    [JsonStringEnumMemberName("deniedByPolicy")] DeniedByPolicy,
    [JsonStringEnumMemberName("deniedByOperator")] DeniedByOperator,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("interrupted")] Interrupted,
}

/// <summary>Contains no local root, credential, Bob handle, or Worker transcript.</summary>
public sealed record MissionToolRequest(
    Guid ToolRequestId,
    Guid ConversationId,
    Guid TurnAttemptId,
    string MissionLocation,
    string AgentLocation,
    string ProviderToolCallId,
    string ToolName,
    JsonElement Arguments);

/// <summary>The wire form of a <see cref="MissionToolRequest"/> between services (Phase 54 Task 8):
/// its arguments are a body.</summary>
public sealed record MissionToolRequestWire(
    Guid ToolRequestId,
    Guid ConversationId,
    Guid TurnAttemptId,
    string MissionLocation,
    string AgentLocation,
    string ProviderToolCallId,
    string ToolName,
    ConversationBodyReference Arguments);

public sealed record MissionHandsAttachment(
    Guid ConversationId,
    Guid AttachmentId,
    Guid ApplicationSessionId,
    DurableMissionLaunch Launch,
    DateTimeOffset AttachedAtUtc);

public sealed record AttachMissionHandsRequest(
    Guid ConversationId, Guid AttachmentId, Guid ApplicationSessionId, DurableMissionLaunch Launch);
public sealed record DetachMissionHandsRequest(Guid ConversationId, Guid AttachmentId);
public sealed record SubmitMissionToolResultRequest(
    Guid ConversationId, Guid AttachmentId, Guid TurnAttemptId, Guid CommandId, Guid ToolRequestId,
    MissionToolOutcome Outcome, string? Content, string? Reason);
/// <summary>forge-client's Hands service reads work only while this exact fresh
/// attachment/session pair is live. Hands work never travels through
/// <c>Katasec.Forge.Client.Contracts</c>.</summary>
public sealed record GetMissionHandsWorkRequest(
    Guid ConversationId, Guid AttachmentId, Guid ApplicationSessionId);
public sealed record ClaimMissionHandsWorkRequest(
    Guid ConversationId, Guid AttachmentId, Guid ApplicationSessionId);
/// <summary>The ClaimMissionHandsWork reply (B13): status only, never the request payload. Bob
/// reads the claimed work item, with its arguments, through GetMissionHandsWork.</summary>
public sealed record ClaimMissionHandsWorkResponse(
    MissionHandsStatus Status, string? Reason, Guid? ToolRequestId);
public sealed record MissionHandsWorkItem(
    MissionHandsStatus Status, MissionHandsAttachment? Attachment, MissionToolRequest? Request,
    long? Sequence, string? Reason = null);
public sealed record CancelMissionHandsAttemptRequest(
    Guid ConversationId, Guid AttachmentId, Guid TurnAttemptId, Guid ToolRequestId, string Reason);
/// <summary>A fresh pending attachment terminalizes an unknown old in-flight operation. Host
/// derives the old request and fixed reason; callers cannot select a result or continuation.</summary>
public sealed record RecoverMissionHandsInFlightRequest(
    Guid ConversationId, Guid AttachmentId, Guid ApplicationSessionId);
public sealed record MissionHandsResult(
    MissionHandsStatus Status, long? AcceptedSequence, string? Reason = null);
