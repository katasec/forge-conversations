using System.Text.Json.Serialization;

namespace ForgeMission.Conversations.Contracts;

public sealed record StartLocalMissionTurnResponse(Guid ConversationId, Guid TurnId, Guid TurnAttemptId,
    long AcceptedSequence, ConversationRunStatus Status, DateTimeOffset ExpiresAtUtc);

public sealed record AppendLocalRunFactRequest(
    [property: JsonRequired] Guid ConversationId,
    [property: JsonRequired] Guid RunId,
    [property: JsonRequired] int Ordinal,
    [property: JsonRequired] LocalRunFact Fact);

public sealed record LocalRunFactReceipt(Guid RunId, int Ordinal, long AcceptedSequence, ConversationRunStatus Status);

public sealed record RenewLocalRunRequest(
    [property: JsonRequired] Guid ConversationId,
    [property: JsonRequired] Guid RunId,
    [property: JsonRequired] int RenewalNumber);

public sealed record LocalRunLease(Guid RunId, int RenewalNumber, DateTimeOffset ExpiresAtUtc);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(LocalRunStepStarted), "stepStarted")]
[JsonDerivedType(typeof(LocalRunModelRequested), "modelRequested")]
[JsonDerivedType(typeof(LocalRunModelSucceeded), "modelSucceeded")]
[JsonDerivedType(typeof(LocalRunModelFailed), "modelFailed")]
[JsonDerivedType(typeof(LocalRunStepSucceeded), "stepSucceeded")]
[JsonDerivedType(typeof(LocalRunStepFailed), "stepFailed")]
[JsonDerivedType(typeof(LocalRunSucceeded), "runSucceeded")]
[JsonDerivedType(typeof(LocalRunFailed), "runFailed")]
public abstract record LocalRunFact;

public sealed record LocalRunStepStarted(
    [property: JsonRequired] string[] MissionPath,
    [property: JsonRequired] string ExpertName,
    [property: JsonRequired] string StepKey,
    [property: JsonRequired] int Attempt) : LocalRunFact;

public sealed record LocalRunModelRequested([property: JsonRequired] int StepOrdinal,
    [property: JsonRequired] LocalRunModelMessage[] Messages) : LocalRunFact;

public sealed record LocalRunModelSucceeded([property: JsonRequired] int StepOrdinal,
    [property: JsonRequired] string Text) : LocalRunFact;

public sealed record LocalRunModelFailed([property: JsonRequired] int StepOrdinal,
    [property: JsonRequired] string Text) : LocalRunFact;

public sealed record LocalRunStepSucceeded([property: JsonRequired] int StepOrdinal,
    [property: JsonRequired] string Text) : LocalRunFact;

public sealed record LocalRunStepFailed([property: JsonRequired] int StepOrdinal,
    [property: JsonRequired] string Text) : LocalRunFact;

public sealed record LocalRunSucceeded([property: JsonRequired] string Text) : LocalRunFact;

public sealed record LocalRunFailed([property: JsonRequired] string Text) : LocalRunFact;

public sealed record LocalRunModelMessage([property: JsonRequired] LocalRunModelRole Role,
    [property: JsonRequired] string Text);

public enum LocalRunModelRole
{
    [JsonStringEnumMemberName("user")] User,
    [JsonStringEnumMemberName("assistant")] Assistant,
    [JsonStringEnumMemberName("system")] System,
}

public sealed record StepLocation(string[] MissionPath, string ExpertName, string StepKey);

public sealed record AppendLocalRunFactIngress(
    [property: JsonRequired] Guid ConversationId,
    [property: JsonRequired] Guid RunId,
    [property: JsonRequired] int Ordinal,
    [property: JsonRequired] LocalRunFactHeader FactHeader);

/// <summary>Metadata bound to a local fact before the Host accepts any of its chunks.</summary>
public sealed record LocalRunFactHeader(
    [property: JsonRequired] LocalRunFactKind Kind,
    int? StepOrdinal = null,
    StepLocation? StepLocation = null,
    int? Attempt = null,
    string? RelativePath = null,
    LocalRunFactBodyDescriptor? BodyDescriptor = null);

public enum LocalRunFactKind
{
    [JsonStringEnumMemberName("stepStarted")] StepStarted,
    [JsonStringEnumMemberName("modelRequested")] ModelRequested,
    [JsonStringEnumMemberName("modelSucceeded")] ModelSucceeded,
    [JsonStringEnumMemberName("modelFailed")] ModelFailed,
    [JsonStringEnumMemberName("stepSucceeded")] StepSucceeded,
    [JsonStringEnumMemberName("stepFailed")] StepFailed,
    [JsonStringEnumMemberName("runSucceeded")] RunSucceeded,
    [JsonStringEnumMemberName("runFailed")] RunFailed,
    [JsonStringEnumMemberName("output")] Output,
}

/// <summary>The single text or binary body referenced by a body-bearing local fact.</summary>
public sealed record LocalRunFactBodyDescriptor(ConversationBodyReference? Text = null,
    MissionContentReference? Output = null);

/// <summary>The transport adapter carries the bytes as the raw message body.</summary>
public sealed record StageLocalRunFactChunk(Guid ConversationId, Guid RunId, int Ordinal,
    LocalRunFactHeader FactHeader, int Index, int Count, ReadOnlyMemory<byte> Bytes);
