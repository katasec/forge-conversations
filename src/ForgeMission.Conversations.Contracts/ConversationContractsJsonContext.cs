using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeMission.Conversations.Contracts;

/// <summary>Source-generated, AOT-safe JSON metadata for every durable conversation contract type.
/// Shared verbatim by ConversationHost and, from Task 7, ClientRuntime — this is the one wire
/// format both sides serialize/deserialize against.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ConversationParticipant))]
[JsonSerializable(typeof(ConversationPurpose))]
[JsonSerializable(typeof(ConversationEventKind))]
[JsonSerializable(typeof(ConversationRunStatus))]
[JsonSerializable(typeof(ConversationApprovalOutcome))]
[JsonSerializable(typeof(ConversationCommandKind))]
[JsonSerializable(typeof(ConversationApproval))]
[JsonSerializable(typeof(ConversationArtifactReference))]
[JsonSerializable(typeof(ConversationCapabilityDeclaration))]
[JsonSerializable(typeof(ConversationCapabilityDeclaration[]))]
[JsonSerializable(typeof(ConversationEvent))]
[JsonSerializable(typeof(ConversationSnapshot))]
[JsonSerializable(typeof(ConversationCommand))]
[JsonSerializable(typeof(ConversationProgress))]
[JsonSerializable(typeof(GetConversationRequest))]
[JsonSerializable(typeof(GetConversationResponse))]
[JsonSerializable(typeof(ReadConversationEventsRequest))]
[JsonSerializable(typeof(ConversationApiError))]
[JsonSerializable(typeof(MissionHandsProfile))]
[JsonSerializable(typeof(DurableMissionLaunch))]
[JsonSerializable(typeof(DurableMissionPackage))]
[JsonSerializable(typeof(DurableResolvedExpert))]
[JsonSerializable(typeof(DurableResolvedExpert[]))]
[JsonSerializable(typeof(MissionHandsStatus))]
[JsonSerializable(typeof(MissionToolOutcome))]
[JsonSerializable(typeof(MissionToolRequest))]
[JsonSerializable(typeof(MissionHandsAttachment))]
[JsonSerializable(typeof(AttachMissionHandsRequest))]
[JsonSerializable(typeof(DetachMissionHandsRequest))]
[JsonSerializable(typeof(SubmitMissionToolResultRequest))]
[JsonSerializable(typeof(GetMissionHandsWorkRequest))]
[JsonSerializable(typeof(ClaimMissionHandsWorkRequest))]
[JsonSerializable(typeof(MissionHandsWorkItem))]
[JsonSerializable(typeof(CancelMissionHandsAttemptRequest))]
[JsonSerializable(typeof(RecoverMissionHandsInFlightRequest))]
[JsonSerializable(typeof(MissionHandsResult))]
[JsonSerializable(typeof(CreateMissionConversationRequest))]
[JsonSerializable(typeof(CreateMissionConversationResponse))]
[JsonSerializable(typeof(RenameMissionProjectRequest))]
[JsonSerializable(typeof(MissionProjectSummary))]
[JsonSerializable(typeof(MissionProjectSummary[]))]
[JsonSerializable(typeof(Guid[]))]
[JsonSerializable(typeof(MissionConversationSummary))]
[JsonSerializable(typeof(MissionConversationSummary[]))]
[JsonSerializable(typeof(ListMissionConversationsRequest))]
[JsonSerializable(typeof(ListMissionConversationsResponse))]
[JsonSerializable(typeof(SubmitMissionTurnRequest))]
[JsonSerializable(typeof(SubmitMissionTurnResponse))]
[JsonSerializable(typeof(StartLocalMissionTurnResponse))]
[JsonSerializable(typeof(AppendLocalRunFactRequest))]
[JsonSerializable(typeof(AppendLocalRunFactIngress))]
[JsonSerializable(typeof(LocalRunFactHeader))]
[JsonSerializable(typeof(LocalRunFactBodyDescriptor))]
[JsonSerializable(typeof(LocalRunModelMessage[]))]
[JsonSerializable(typeof(LocalRunFactReceipt))]
[JsonSerializable(typeof(RenewLocalRunRequest))]
[JsonSerializable(typeof(LocalRunLease))]
[JsonSerializable(typeof(CancelMissionTurnRequest))]
[JsonSerializable(typeof(CancelMissionTurnResponse))]
[JsonSerializable(typeof(ConversationReply))]
[JsonSerializable(typeof(ConversationBodyReference))]
[JsonSerializable(typeof(ConversationToolRequestWire))]
[JsonSerializable(typeof(ConversationToolResultWire))]
[JsonSerializable(typeof(MissionToolRequestWire))]
[JsonSerializable(typeof(ClaimMissionHandsWorkResponse))]
[JsonSerializable(typeof(SubmitMissionTurnIngress))]
[JsonSerializable(typeof(SubmitMissionToolResultIngress))]
[JsonSerializable(typeof(CancelMissionHandsAttemptIngress))]
// Phase 58: the MissionInput body format (Contracts 0.8.0).
[JsonSerializable(typeof(MissionHistory))]
[JsonSerializable(typeof(MissionHistoryMessage))]
[JsonSerializable(typeof(MissionHistoryRole))]
[JsonSerializable(typeof(MissionContentKind))]
[JsonSerializable(typeof(MissionContentReference))]
[JsonSerializable(typeof(MissionProducedFile))]
[JsonSerializable(typeof(MissionProducedFile[]))]
[JsonSerializable(typeof(MissionNamedInputs))]
[JsonSerializable(typeof(MissionWorkspaceDescription))]
[JsonSerializable(typeof(StageMissionContentChunkRequest))]
[JsonSerializable(typeof(GetMissionContentRequest))]
[JsonSerializable(typeof(JsonElement))]
public partial class ConversationContractsJsonContext : JsonSerializerContext
{
    /// <summary>Named-input admission rejects duplicate properties before a map can discard them.
    /// Existing conversation DTO paths continue to use <see cref="Default"/>.</summary>
    public static ConversationContractsJsonContext StrictMissionInputs => StrictInputs.Value;

    /// <summary>Use for local run requests and their ingress metadata, including the reused start request.</summary>
    public static ConversationContractsJsonContext StrictLocalRun => StrictLocalRunInputs.Value;

    private static readonly Lazy<ConversationContractsJsonContext> StrictInputs = new(CreateStrictInputs);
    private static readonly Lazy<ConversationContractsJsonContext> StrictLocalRunInputs = new(CreateStrictLocalRunInputs);

    private static ConversationContractsJsonContext CreateStrictInputs() => new(
        new JsonSerializerOptions(Default.Options) { AllowDuplicateProperties = false });

    private static ConversationContractsJsonContext CreateStrictLocalRunInputs() => new(
        new JsonSerializerOptions(Default.Options)
        {
            AllowDuplicateProperties = false,
            AllowOutOfOrderMetadataProperties = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            Converters =
            {
                new JsonStringEnumConverter<LocalRunModelRole>(allowIntegerValues: false),
                new JsonStringEnumConverter<LocalRunFactKind>(allowIntegerValues: false),
            },
        });
}
