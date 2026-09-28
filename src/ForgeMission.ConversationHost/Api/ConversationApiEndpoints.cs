using System.Text.Json;
using System.Text;
using Azure;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans;

namespace ForgeMission.ConversationHost.Api;

/// <summary>
/// The Task 6 additive Forge-native Conversation message contract and its first (HTTP/SSE)
/// projection. The <c>Handle*Async</c> methods below are the transport-neutral message handlers: each
/// takes the platform member it runs as, a Contracts request message, and <see cref="IGrainFactory"/>,
/// contains no HTTP type,
/// and is directly callable by any adapter (including tests, with no HTTP meaning at all) or a
/// future gRPC/broker/in-process caller. The route delegates registered in
/// <see cref="MapConversationApi"/> are the thin HTTP projection: they bind route/query values into
/// the matching message, reject an HTTP-shape-only problem (malformed route GUID, non-numeric
/// <c>after</c>, a route/body <c>ConversationId</c> disagreement) before ever calling a handler, and
/// map the handler's typed outcome to an HTTP status/header. Neither layer passes
/// <c>HttpContext</c>/<c>IResult</c> into a grain, and no Contracts type, grain method, or
/// persistence interface exposes an HTTP type.
/// </summary>
/// <summary>Distinguishes a successful query from an expected non-exceptional outcome. Shared by
/// both query message handlers below — mirrors <c>ConversationCommandOutcome</c>'s shape for
/// mutations, but queries have no <c>Conflict</c> case.</summary>
public enum ConversationQueryOutcome
{
    Found,
    NotFound,
    Invalid,
}

/// <summary>Result of <see cref="ConversationApiEndpoints.HandleGetConversationAsync"/>.
/// <see cref="Response"/> is non-null only when <see cref="Outcome"/> is
/// <see cref="ConversationQueryOutcome.Found"/>; <see cref="Reason"/> is non-null otherwise.</summary>
public sealed record GetConversationOutcomeResult(
    ConversationQueryOutcome Outcome, GetConversationResponse? Response, string? Reason);

/// <summary>Result of <see cref="ConversationApiEndpoints.HandleReadConversationEventsAsync"/>.
/// <see cref="Events"/> is non-null only when <see cref="Outcome"/> is
/// <see cref="ConversationQueryOutcome.Found"/>; <see cref="Reason"/> is non-null otherwise.</summary>
public sealed record ReadConversationEventsOutcomeResult(
    ConversationQueryOutcome Outcome, ConversationEvent[]? Events, string? Reason);

public static class ConversationApiEndpoints
{
    private const string SupportedMissionRef = "Janus";

    /// <summary>Maps every Desktop-facing route. Each one requires the platform-resolved member in
    /// <see cref="ConversationMemberHeader.Name"/> (Phase 52.1): the Host has internal ingress only,
    /// and the trusted edge is the only caller that sets it. A missing or malformed member is
    /// rejected before any grain call. Commands render the same <see cref="ConversationCommandMessages"/>
    /// reply the <c>conversation-ingress</c> consumer sends; queries stay direct HTTP reads.</summary>
    public static void MapConversationApi(this WebApplication app)
    {
        var api = app.MapGroup("").AddEndpointFilter(RequireMemberAsync);
        MapCommandRoutes(api);
        MapQueryRoutes(api);
    }

    /// <summary>The 17 command routes. They stay until the edge sends every command over
    /// <c>conversation-ingress</c> (Phase 52.1 Task 7 deletes them).</summary>
    private static void MapCommandRoutes(RouteGroupBuilder api)
    {
        api.MapPost("/conversations", (StartConversationRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.StartConversationAsync(MemberOf(http), request)));
        api.MapPost("/conversations/{conversationId}/commands", (string conversationId, SubmitConversationCommandRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.SubmitConversationCommandAsync(MemberOf(http), request), LegacyRouteError(conversationId, request.ConversationId)));
        api.MapPost("/conversations/{conversationId}/tool-results", (string conversationId, SubmitToolResultRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.SubmitToolResultAsync(MemberOf(http), request), LegacyRouteError(conversationId, request.ConversationId)));
        api.MapPost("/conversations/project-mission", (CreateProjectMissionContainerRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.CreateProjectMissionContainerAsync(MemberOf(http), request)));
        api.MapPost("/conversations/{containerId}/mission-runs", (string containerId, StartProjectMissionRunRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.StartProjectMissionRunAsync(MemberOf(http), request), ProjectRouteError(containerId, request.ContainerId, "containerId")));
        api.MapPost("/mission-conversations", (CreateMissionConversationRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.CreateMissionConversationAsync(MemberOf(http), request)));
        api.MapPost("/mission-conversations/{conversationId}/turns", (string conversationId, SubmitMissionTurnRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.SubmitMissionTurnAsync(MemberOf(http), request), TurnRouteError(conversationId, request.ConversationId)));
        api.MapPost("/mission-conversations/{conversationId}/turns/retry", (string conversationId, RetryMissionTurnRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.RetryMissionTurnAsync(MemberOf(http), request), TurnRouteError(conversationId, request.ConversationId)));
        api.MapPost("/mission-conversations/{conversationId}/turns/cancel", (string conversationId, CancelMissionTurnRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.CancelMissionTurnAsync(MemberOf(http), request), TurnRouteError(conversationId, request.ConversationId)));
        api.MapPost("/evaluations", (StartEvaluationRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.StartEvaluationAsync(MemberOf(http), request)));
        api.MapPost("/mission-hands/attach", (AttachMissionHandsRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.AttachMissionHandsAsync(MemberOf(http), request)));
        api.MapPost("/mission-hands/detach", (DetachMissionHandsRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.DetachMissionHandsAsync(MemberOf(http), request)));
        api.MapPost("/mission-hands/result", (SubmitMissionToolResultRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.SubmitMissionHandsResultAsync(MemberOf(http), request)));
        api.MapPost("/mission-hands/claim", (ClaimMissionHandsWorkRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.ClaimMissionHandsWorkAsync(MemberOf(http), request)));
        api.MapPost("/mission-hands/confirmation", (BeginMissionHandsConfirmationRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.BeginMissionHandsConfirmationAsync(MemberOf(http), request)));
        api.MapPost("/mission-hands/cancel", (CancelMissionHandsAttemptRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.CancelMissionHandsAttemptAsync(MemberOf(http), request)));
        api.MapPost("/mission-hands/recover", (RecoverMissionHandsInFlightRequest request, HttpContext http, ConversationCommandMessages commands) =>
            RenderAsync(() => commands.RecoverMissionHandsInFlightAsync(MemberOf(http), request)));
    }

    /// <summary>The 8 query routes plus the event stream: direct reads, every one scoped to the
    /// calling member, so another member's id reads as not found.</summary>
    private static void MapQueryRoutes(RouteGroupBuilder api)
    {
        api.MapGet("/conversations/{conversationId}", (string conversationId, HttpContext http, IGrainFactory grains) =>
            GetConversationAsync(MemberOf(http), conversationId, grains));
        api.MapGet("/conversations/{conversationId}/events", (string conversationId, string? after, HttpContext http, IGrainFactory grains, ConversationSseWriter sseWriter, CancellationToken ct) =>
            StreamEventsAsync(MemberOf(http), conversationId, after, grains, sseWriter, http.Response, ct));
        api.MapGet("/mission-conversations/{projectId}", (string projectId, HttpContext http, IGrainFactory grains, IProjectMissionConversationDirectoryStore directory) =>
            ProjectRouteAsync(() => ListMissionConversationsAsync(MemberOf(http), projectId, grains, directory)));
        api.MapGet("/evaluations/{evaluationResultId}", (string evaluationResultId, HttpContext http, IGrainFactory grains) =>
            ProjectRouteAsync(() => GetEvaluationAsync(MemberOf(http), evaluationResultId, grains)));
        api.MapGet("/conversations/{containerId}/runs", (string containerId, string? anchor, string? before, HttpContext http, IGrainFactory grains) =>
            ProjectRouteAsync(() => ReadProjectRunsAsync(MemberOf(http), containerId, anchor, before, grains)));
        api.MapGet("/conversations/{containerId}/runs/{runId}", (string containerId, string runId, HttpContext http, IGrainFactory grains) =>
            ProjectRouteAsync(() => ReadProjectRunAsync(MemberOf(http), containerId, runId, grains)));
        api.MapGet("/conversations/{containerId}/runs/{runId}/events", (string containerId, string runId, string? after, string? through, HttpContext http, IGrainFactory grains) =>
            ProjectRouteAsync(() => ReadProjectRunEventsAsync(MemberOf(http), containerId, runId, after, through, grains)));
        api.MapGet("/conversations/{containerId}/project-commands/{commandId}", (string containerId, string commandId, HttpContext http, IGrainFactory grains) =>
            ProjectRouteAsync(() => ReadProjectCommandAsync(MemberOf(http), containerId, commandId, grains)));
        // A POST because its request carries the attachment lease, but it only reads (it may
        // repair a pending transition, as every grain activation does).
        api.MapPost("/mission-hands/work", (GetMissionHandsWorkRequest request, HttpContext http, IGrainFactory grains) =>
            ProjectRouteAsync(() => GetMissionHandsWorkAsync(MemberOf(http), request, grains)));
    }

    // ═══════════════════════════ Transport-neutral message handlers ═══════════════════════════
    // No HTTP type appears in this section. Each handler validates its own message's fields (a
    // message-level concern, not an HTTP one) and returns a typed outcome the caller — HTTP today,
    // potentially something else later — maps to its own transport's status/error shape.

    public static async Task<ConversationCommandOutcomeResult> HandleStartConversationAsync(
        Guid memberId, StartConversationRequest request, IGrainFactory grainFactory)
    {
        if (request.CommandId == Guid.Empty || string.IsNullOrEmpty(request.MissionRef) ||
            string.IsNullOrEmpty(request.Goal) || request.Capabilities is null)
            return Invalid("commandId, missionRef, and goal are required, and capabilities must be a non-null array.");

        if (request.MissionRef != SupportedMissionRef)
            return Invalid($"Unsupported missionRef '{request.MissionRef}'; only '{SupportedMissionRef}' is accepted.");

        // Deterministic, not random: an exact retry of this same CommandId lands on the same
        // conversation/run and reaches AcceptCommandAsync's own duplicate-acceptance path.
        var conversationId = ConversationDeterministicIds.Conversation(request.CommandId);
        var runId = ConversationDeterministicIds.InitialRun(request.CommandId);
        var address = ConversationAddress.ForMember(memberId, conversationId);

        var command = new ConversationCommand(
            request.CommandId, conversationId, runId, ConversationCommandKind.StartMission,
            request.MissionRef, request.Goal, request.Capabilities, null);
        var commandJson = JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand);

        var grain = grainFactory.GetGrain<IConversationGrain>(address.PartitionKey);
        return await grain.AcceptCommandAsync(new ConversationCommandInput(commandJson));
    }

    public static async Task<ConversationCommandOutcomeResult> HandleSubmitCommandAsync(
        Guid memberId, SubmitConversationCommandRequest request, IGrainFactory grainFactory)
    {
        if (request.ConversationId == Guid.Empty || request.CommandId == Guid.Empty || string.IsNullOrEmpty(request.Text))
            return Invalid("conversationId, commandId, and text are required.");

        var address = ConversationAddress.ForMember(memberId, request.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.PartitionKey);

        if (await TryGetExistingSnapshotAsync(grain) is null)
            return new ConversationCommandOutcomeResult(ConversationCommandOutcome.NotFound, null, "Conversation not found.");

        return await grain.AcceptFollowupCommandAsync(new ConversationFollowupCommandInput(request.CommandId, request.Text));
    }

    public static async Task<ConversationCommandOutcomeResult> HandleSubmitToolResultAsync(
        Guid memberId, SubmitToolResultRequest request, IGrainFactory grainFactory)
    {
        if (request.ConversationId == Guid.Empty || request.CommandId == Guid.Empty ||
            request.ToolRequestId == Guid.Empty || request.Content is null)
            return Invalid("conversationId, commandId, toolRequestId, and non-null content are required.");

        var address = ConversationAddress.ForMember(memberId, request.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.PartitionKey);

        if (await TryGetExistingSnapshotAsync(grain) is null)
            return new ConversationCommandOutcomeResult(ConversationCommandOutcome.NotFound, null, "Conversation not found.");

        return await grain.AcceptToolResultAsync(
            new ConversationToolResultInput(request.CommandId, request.ToolRequestId, request.Content, request.IsError));
    }

    /// <summary>Creates a Project's Mission container idempotently. The container and its required
    /// create command are both derived from the stable Project ID, so every retry reaches the same
    /// grain and another caller cannot mint a second container for that Project.</summary>
    public static async Task<ConversationCommandOutcomeResult> HandleCreateProjectMissionContainerAsync(
        Guid memberId, CreateProjectMissionContainerRequest request, IGrainFactory grainFactory)
    {
        if (request.ProjectId == Guid.Empty || request.CommandId == Guid.Empty || string.IsNullOrWhiteSpace(request.ProjectGoal))
            return Invalid("projectId, commandId, and a non-empty projectGoal are required.");

        var createCommandId = ConversationDeterministicIds.ProjectMissionContainerCreate(request.ProjectId);
        if (request.CommandId != createCommandId)
            return Invalid("commandId must be the deterministic Project Mission container command for projectId.");

        var containerId = ConversationDeterministicIds.Conversation(createCommandId);
        var address = ConversationAddress.ForMember(memberId, containerId);

        var grain = grainFactory.GetGrain<IConversationGrain>(address.PartitionKey);
        return await grain.AcceptProjectMissionContainerCreateAsync(
            new ConversationProjectMissionCreateInput(request.CommandId, request.ProjectId, request.ProjectGoal));
    }

    /// <summary>Starts one child Mission Run (43.21 task 1). The mission is allow-listed HERE as
    /// well as in Client Runtime and again by the Worker's closed catalog — the Host is a public
    /// entry point, so it does not rely on a caller having validated anything. A container that
    /// exists but is a run or control conversation is a conflict, not a not-found: it is
    /// addressable, it is simply not a Project Mission container.
    ///
    /// This route grants no local tool authority. That is enforced by absence rather than by a
    /// check: the request carries no capability field, so a direct Host caller — the one this
    /// method exists to distrust — has nothing to put a tool declaration in.</summary>
    public static async Task<ConversationCommandOutcomeResult> HandleStartProjectMissionRunAsync(
        Guid memberId, StartProjectMissionRunRequest request, IGrainFactory grainFactory)
    {
        if (request.ContainerId == Guid.Empty || request.CommandId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Mission) || string.IsNullOrWhiteSpace(request.Input))
            return Invalid("containerId, commandId, mission, and non-blank input are required.");

        string? packageReason = null;
        if (request.Launch is null)
        {
            if (!ProjectMissionNames.IsKnown(request.Mission))
                return Invalid($"Unsupported mission '{request.Mission}'; only {string.Join(" and ", ProjectMissionNames.All)} are accepted.");
        }
        else if (!string.Equals(request.Mission, "Durable", StringComparison.Ordinal) ||
                 !DurableMissionPackageAdmission.TryValidate(request.Launch, out packageReason))
            return Invalid(packageReason ?? "Generic durable runs use the fixed Durable mission reference.");

        if (request.Input.Length > 32_000 || Encoding.UTF8.GetByteCount(request.Input) > (request.Launch is null ? 16_384 : 4_096))
            return Invalid("Project Mission input exceeds its supported size.");

        var address = ConversationAddress.ForMember(memberId, request.ContainerId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.PartitionKey);

        if (await TryGetExistingSnapshotAsync(grain) is not { } snapshot)
            return new ConversationCommandOutcomeResult(ConversationCommandOutcome.NotFound, null, "Container not found.");

        if (snapshot.Purpose != ConversationPurpose.ProjectMission)
            return new ConversationCommandOutcomeResult(
                ConversationCommandOutcome.Conflict, null, "This conversation is not a Project Mission container.");

        // No capabilities are read, because the request has none to read and the grain declares
        // zero for every run on this route.
        return await grain.AcceptProjectMissionRunAsync(
            new ConversationProjectMissionRunInput(request.CommandId, request.Mission, request.Input,
                request.Launch is null ? null : JsonSerializer.Serialize(request.Launch, ConversationContractsJsonContext.Default.DurableMissionLaunch)));
    }

    public static async Task<ConversationCommandOutcomeResult> HandleCreateMissionConversationAsync(
        Guid memberId, CreateMissionConversationRequest request, IGrainFactory grains)
    {
        string? reason = null;
        if (request.ProjectId == Guid.Empty || request.CommandId == Guid.Empty || !DurableMissionPackageAdmission.TryValidate(request.Launch, out reason))
            return Invalid(reason ?? "A Mission Conversation requires Project id, command id, and immutable launch.");
        var id = ConversationDeterministicIds.MissionConversation(request.CommandId);
        return await grains.GetGrain<IConversationGrain>(ConversationAddress.ForMember(memberId, id).PartitionKey)
            .AcceptMissionConversationCreateAsync(new MissionConversationCreateInput(request.CommandId, request.ProjectId,
                JsonSerializer.Serialize(request.Launch, ConversationContractsJsonContext.Default.DurableMissionLaunch)));
    }

    public static async Task<ConversationCommandOutcomeResult> HandleStartEvaluationAsync(Guid memberId, StartEvaluationRequest request, IGrainFactory grains)
    {
        string? reason = null;
        if (request.EvaluationResultId == Guid.Empty || !DurableMissionPackageAdmission.TryValidate(request.Launch, out reason))
            return Invalid(reason ?? "The evaluation request is invalid.");
        var id = ConversationDeterministicIds.EvaluationConversation(request.EvaluationResultId);
        return await grains.GetGrain<IConversationGrain>(ConversationAddress.ForMember(memberId, id).PartitionKey)
            .AcceptEvaluationCreateAsync(new EvaluationCreateInput(JsonSerializer.Serialize(request, ConversationContractsJsonContext.Default.StartEvaluationRequest)));
    }

    public static async Task<GetConversationOutcomeResult> HandleGetConversationAsync(
        Guid memberId, GetConversationRequest request, IGrainFactory grainFactory)
    {
        if (request.ConversationId == Guid.Empty)
            return new GetConversationOutcomeResult(ConversationQueryOutcome.Invalid, null, "conversationId is required.");

        var address = ConversationAddress.ForMember(memberId, request.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.PartitionKey);

        var snapshot = await TryGetExistingSnapshotAsync(grain);
        return snapshot is null
            ? new GetConversationOutcomeResult(ConversationQueryOutcome.NotFound, null, "Conversation not found.")
            : new GetConversationOutcomeResult(ConversationQueryOutcome.Found, new GetConversationResponse(snapshot), null);
    }

    /// <summary>Validates the message and yields its real, ordered, currently-durable
    /// <see cref="ConversationEvent"/> sequence (via the grain's own <c>ReadAfterAsync</c> — never
    /// <c>IConversationEventStore</c> directly) — not a boolean existence flag. This is the durable
    /// "what is available now" query; the SSE route separately layers live/reconnect framing on
    /// top of it via <see cref="ConversationSseWriter"/>, which is the one adapter-owned exception
    /// allowed to also read the store directly (for its own subscribe-ordered replay).</summary>
    public static async Task<ReadConversationEventsOutcomeResult> HandleReadConversationEventsAsync(
        Guid memberId, ReadConversationEventsRequest request, IGrainFactory grainFactory)
    {
        if (request.ConversationId == Guid.Empty || request.After < 0)
            return new ReadConversationEventsOutcomeResult(
                ConversationQueryOutcome.Invalid, null, "conversationId is required and after must be non-negative.");

        var address = ConversationAddress.ForMember(memberId, request.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.PartitionKey);

        if (await TryGetExistingSnapshotAsync(grain) is null)
            return new ReadConversationEventsOutcomeResult(ConversationQueryOutcome.NotFound, null, "Conversation not found.");

        var batch = await grain.ReadAfterAsync(request.After);
        var events = batch.EventJson
            .Select(json => JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)!)
            .ToArray();
        return new ReadConversationEventsOutcomeResult(ConversationQueryOutcome.Found, events, null);
    }

    public static Task<MissionHandsResult> HandleAttachMissionHandsAsync(Guid memberId, AttachMissionHandsRequest request, IGrainFactory grains) =>
        HandleMissionHandsAsync(memberId, request.ConversationId, request, ConversationContractsJsonContext.Default.AttachMissionHandsRequest,
            static (grain, input) => grain.AttachMissionHandsAsync(input), grains);

    public static Task<MissionHandsResult> HandleDetachMissionHandsAsync(Guid memberId, DetachMissionHandsRequest request, IGrainFactory grains) =>
        HandleMissionHandsAsync(memberId, request.ConversationId, request, ConversationContractsJsonContext.Default.DetachMissionHandsRequest,
            static (grain, input) => grain.DetachMissionHandsAsync(input), grains);

    public static Task<MissionHandsResult> HandleSubmitMissionHandsResultAsync(Guid memberId, SubmitMissionToolResultRequest request, IGrainFactory grains) =>
        HandleMissionHandsAsync(memberId, request.ConversationId, request, ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest,
            static (grain, input) => grain.AcceptMissionHandsResultAsync(input), grains);

    public static async Task<MissionHandsWorkItem> HandleGetMissionHandsWorkAsync(Guid memberId, GetMissionHandsWorkRequest request, IGrainFactory grains)
    {
        if (request.ConversationId == Guid.Empty)
            return new MissionHandsWorkItem(MissionHandsStatus.AwaitingHands, null, null, null, "conversationId is required.");
        var grain = grains.GetGrain<IConversationGrain>(ConversationAddress.ForMember(memberId, request.ConversationId).PartitionKey);
        var result = await grain.GetMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            request, ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest)));
        return JsonSerializer.Deserialize(result.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)
            ?? throw new InvalidOperationException("Mission hands grain returned an invalid work item.");
    }

    public static async Task<MissionHandsWorkItem> HandleClaimMissionHandsWorkAsync(Guid memberId, ClaimMissionHandsWorkRequest request, IGrainFactory grains)
    {
        if (request.ConversationId == Guid.Empty)
            return new MissionHandsWorkItem(MissionHandsStatus.AwaitingHands, null, null, null, "conversationId is required.");
        var grain = grains.GetGrain<IConversationGrain>(ConversationAddress.ForMember(memberId, request.ConversationId).PartitionKey);
        var result = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            request, ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        return JsonSerializer.Deserialize(result.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)
            ?? throw new InvalidOperationException("Mission hands grain returned an invalid work item.");
    }

    public static Task<MissionHandsResult> HandleBeginMissionHandsConfirmationAsync(Guid memberId, BeginMissionHandsConfirmationRequest request, IGrainFactory grains) =>
        HandleMissionHandsAsync(memberId, request.ConversationId, request, ConversationContractsJsonContext.Default.BeginMissionHandsConfirmationRequest,
            static (grain, input) => grain.BeginMissionHandsConfirmationAsync(input), grains);

    public static Task<MissionHandsResult> HandleCancelMissionHandsAttemptAsync(Guid memberId, CancelMissionHandsAttemptRequest request, IGrainFactory grains) =>
        HandleMissionHandsAsync(memberId, request.ConversationId, request, ConversationContractsJsonContext.Default.CancelMissionHandsAttemptRequest,
            static (grain, input) => grain.CancelMissionHandsAttemptAsync(input), grains);

    public static Task<MissionHandsResult> HandleRecoverMissionHandsInFlightAsync(Guid memberId, RecoverMissionHandsInFlightRequest request, IGrainFactory grains) =>
        HandleMissionHandsAsync(memberId, request.ConversationId, request, ConversationContractsJsonContext.Default.RecoverMissionHandsInFlightRequest,
            static (grain, input) => grain.RecoverMissionHandsInFlightAsync(input), grains);

    private static async Task<MissionHandsResult> HandleMissionHandsAsync<T>(Guid memberId, Guid conversationId, T request,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        Func<IConversationGrain, MissionHandsJsonInput, Task<MissionHandsGrainResult>> operation, IGrainFactory grains)
    {
        if (conversationId == Guid.Empty)
            return new MissionHandsResult(MissionHandsStatus.AwaitingHands, null, "conversationId is required.");
        var grain = grains.GetGrain<IConversationGrain>(ConversationAddress.ForMember(memberId, conversationId).PartitionKey);
        var result = await operation(grain, new MissionHandsJsonInput(JsonSerializer.Serialize(request, type)));
        return JsonSerializer.Deserialize(result.ResultJson, ConversationContractsJsonContext.Default.MissionHandsResult)
            ?? throw new InvalidOperationException("Mission hands grain returned an invalid result.");
    }

    // ═══════════════════════════════════ HTTP query delegates ═══════════════════════════════════

    private static async Task<IResult> ListMissionConversationsAsync(Guid memberId, string projectId, IGrainFactory grains,
        IProjectMissionConversationDirectoryStore directory)
    {
        if (!TryParseRouteId(projectId, out var id)) return ProjectError("invalidRequest", "projectId is required.", 400);
        var tenant = ConversationAddress.MemberTenant(memberId);
        var stored = await directory.ReadAsync(tenant, id, CancellationToken.None);
        var valid = new List<MissionConversationSummary>();
        foreach (var item in stored)
        {
            var snapshot = await TryGetExistingSnapshotAsync(grains.GetGrain<IConversationGrain>(ConversationAddress.ForMember(memberId, item.ConversationId).PartitionKey));
            if (snapshot?.Purpose != ConversationPurpose.MissionConversation || snapshot.ProjectId != id || snapshot.PinnedLaunch is null)
            {
                await directory.RemoveAsync(tenant, id, item.ConversationId, CancellationToken.None);
                continue;
            }
            valid.Add(new MissionConversationSummary(snapshot.ConversationId, id, snapshot.PinnedLaunch, snapshot.Status, snapshot.LastSequence, snapshot.UpdatedAtUtc));
        }
        return Results.Ok(new ListMissionConversationsResponse([.. valid]));
    }

    private static async Task<IResult> GetEvaluationAsync(Guid memberId, string evaluationResultId, IGrainFactory grains)
    {
        if (!TryParseRouteId(evaluationResultId, out var id)) return ProjectError("invalidRequest", "evaluationResultId is required.", 400);
        var projection = await EvaluationProjectionAsync(memberId, id, grains);
        return projection.ConversationId == Guid.Empty ? ProjectError("notFound", "Evaluation not found.", 404) : Results.Ok(new GetEvaluationResponse(projection));
    }

    internal static async Task<EvaluationProjection> EvaluationProjectionAsync(Guid memberId, Guid resultId, IGrainFactory grains)
    {
        var conversationId = ConversationDeterministicIds.EvaluationConversation(resultId);
        var snapshot = await TryGetExistingSnapshotAsync(grains.GetGrain<IConversationGrain>(ConversationAddress.ForMember(memberId, conversationId).PartitionKey));
        if (snapshot?.Purpose != ConversationPurpose.Evaluation || snapshot.EvaluationResultId != resultId || snapshot.EvaluationTurnId is not { } turn || snapshot.EvaluationTurnAttemptId is not { } attempt)
            return new EvaluationProjection(resultId, Guid.Empty, Guid.Empty, Guid.Empty, false, null, null, null, null);
        var terminal = snapshot.Status is ConversationRunStatus.Completed or ConversationRunStatus.Failed or ConversationRunStatus.Interrupted or ConversationRunStatus.Rejected;
        EvaluationOutcomeWire? outcome = !terminal ? null : snapshot.Status == ConversationRunStatus.Completed ? EvaluationOutcomeWire.Succeeded : EvaluationOutcomeWire.Failed;
        var trace = terminal ? new EvaluationTraceOriginWire(conversationId, turn, attempt) : null;
        var reason = snapshot.EvaluationReason ?? (terminal && outcome == EvaluationOutcomeWire.Failed
            ? $"Evaluation ended with {snapshot.Status}." : null);
        var summary = snapshot.EvaluationSummary ?? reason ?? (terminal ? "Evaluation completed." : null);
        return new EvaluationProjection(resultId, conversationId, turn, attempt, terminal, outcome,
            summary, trace, reason);
    }

    private static async Task<IResult> ReadProjectRunsAsync(Guid memberId, string containerId, string? anchor, string? before, IGrainFactory grainFactory)
    {
        if (!TryParseRouteId(containerId, out var id) || !TryParseCursor(anchor, before, out var parsedAnchor, out var parsedBefore))
            return ProjectError("invalidRequest", "The runs cursor is invalid.", StatusCodes.Status400BadRequest);
        var grain = MemberGrain(memberId, id, grainFactory);
        if (await ProjectContainerErrorAsync(grain) is { } error) return error;
        var result = await grain.ReadProjectRunsAsync(parsedAnchor, parsedBefore);
        return ProjectReadResult(result, ConversationContractsJsonContext.Default.ProjectRunPage);
    }

    private static async Task<IResult> ReadProjectRunAsync(Guid memberId, string containerId, string runId, IGrainFactory grainFactory)
    {
        if (!TryParseRouteId(containerId, out var container) || !TryParseRouteId(runId, out var run))
            return ProjectError("invalidRequest", "Container and run ids are required.", StatusCodes.Status400BadRequest);
        var grain = MemberGrain(memberId, container, grainFactory);
        if (await ProjectContainerErrorAsync(grain) is { } error) return error;
        var result = await grain.ReadProjectRunAsync(run);
        return ProjectReadResult(result, ConversationContractsJsonContext.Default.ProjectRunDetail);
    }

    private static async Task<IResult> ReadProjectRunEventsAsync(Guid memberId, string containerId, string runId, string? after, string? through, IGrainFactory grainFactory)
    {
        if (!TryParseRouteId(containerId, out var container) || !TryParseRouteId(runId, out var run) ||
            !TryParseRange(after, through, out var parsedAfter, out var parsedThrough))
            return ProjectError("invalidRequest", "The trace range is invalid.", StatusCodes.Status400BadRequest);
        var grain = MemberGrain(memberId, container, grainFactory);
        if (await ProjectContainerErrorAsync(grain) is { } error) return error;
        var result = await grain.ReadProjectRunEventsAsync(run, parsedAfter, parsedThrough);
        return ProjectReadResult(result, ConversationContractsJsonContext.Default.ProjectRunEventPage);
    }

    private static async Task<IResult> ReadProjectCommandAsync(Guid memberId, string containerId, string commandId, IGrainFactory grainFactory)
    {
        if (!TryParseRouteId(containerId, out var container) || !TryParseRouteId(commandId, out var command))
            return ProjectError("invalidRequest", "Container and command ids are required.", StatusCodes.Status400BadRequest);
        var grain = MemberGrain(memberId, container, grainFactory);
        if (await ProjectContainerErrorAsync(grain) is { } error) return error;
        var result = await grain.ReadProjectCommandAsync(command);
        return ProjectReadResult(result, ConversationContractsJsonContext.Default.ProjectCommandReceipt);
    }

    /// <summary>A lease poll. Another member's conversation reads as not found; a stale or missing
    /// lease on the member's own conversation stays an ordinary typed poll result.</summary>
    private static async Task<IResult> GetMissionHandsWorkAsync(Guid memberId, GetMissionHandsWorkRequest request, IGrainFactory grains)
    {
        if (request.ConversationId != Guid.Empty &&
            await TryGetExistingSnapshotAsync(MemberGrain(memberId, request.ConversationId, grains)) is null)
            return ProjectError("notFound", "Conversation not found.", StatusCodes.Status404NotFound);
        return Results.Ok(await HandleGetMissionHandsWorkAsync(memberId, request, grains));
    }

    private static async Task<IResult> GetConversationAsync(Guid memberId, string conversationId, IGrainFactory grainFactory)
    {
        if (!TryParseRouteId(conversationId, out var id))
            return BadRequest("conversationId must be a valid, non-empty GUID.");

        var result = await HandleGetConversationAsync(memberId, new GetConversationRequest(id), grainFactory);
        return result.Outcome switch
        {
            ConversationQueryOutcome.Found => Results.Ok(result.Response),
            ConversationQueryOutcome.NotFound => Results.NotFound(),
            ConversationQueryOutcome.Invalid => BadRequest(result.Reason),
            _ => throw new InvalidOperationException($"Unhandled {nameof(ConversationQueryOutcome)} '{result.Outcome}' for get."),
        };
    }

    private static async Task<IResult> StreamEventsAsync(
        Guid memberId, string conversationId, string? after, IGrainFactory grainFactory, ConversationSseWriter sseWriter,
        HttpResponse response, CancellationToken ct)
    {
        if (!TryParseRouteId(conversationId, out var id))
            return BadRequest("conversationId must be a valid, non-empty GUID.");

        long afterSequence = 0;
        if (!string.IsNullOrEmpty(after) && (!long.TryParse(after, out afterSequence) || afterSequence < 0))
            return BadRequest("after must be a non-negative integer.");

        // Validates the message and proves the conversation exists via the SAME real query a
        // non-HTTP caller would use. ConversationSseWriter then independently replays/subscribes —
        // it alone also needs the append-race-closing SECOND durable read and the live tail, which
        // this bounded, one-shot query does not attempt to provide.
        var queryResult = await HandleReadConversationEventsAsync(memberId, new ReadConversationEventsRequest(id, afterSequence), grainFactory);
        var earlyResult = queryResult.Outcome switch
        {
            ConversationQueryOutcome.Found => (IResult?)null,
            ConversationQueryOutcome.NotFound => Results.NotFound(),
            ConversationQueryOutcome.Invalid => BadRequest(queryResult.Reason),
            _ => throw new InvalidOperationException($"Unhandled {nameof(ConversationQueryOutcome)} '{queryResult.Outcome}' for events."),
        };
        if (earlyResult is not null)
            return earlyResult;

        await sseWriter.WriteAsync(response, ConversationAddress.ForMember(memberId, id), afterSequence, ct);
        return Results.Empty;
    }

    // ══════════════════════════════════ HTTP command rendering ══════════════════════════════════

    /// <summary>Renders a command's transport-neutral reply as HTTP: the unchanged response DTO
    /// with its status (plus <c>Location</c>/<c>Retry-After</c> where the route documents them), or
    /// the error in the route's established shape. A route-shape error (malformed route id, route/body
    /// disagreement) is returned before the command runs. Storage/Orleans unavailability is 503.</summary>
    private static async Task<IResult> RenderAsync(Func<Task<ConversationCommandReply>> command, IResult? routeError = null)
    {
        if (routeError is not null)
            return routeError;
        try
        {
            return ToHttp(await command());
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            return ProjectError("serviceUnavailable", "The Conversation service is temporarily unavailable.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult ToHttp(ConversationCommandReply command)
    {
        var reply = command.Reply;
        if (reply.BodyJson is { } body)
            return new JsonBodyResult(reply.Status, body, command.Location, command.RetryAfter);

        var error = reply.Error ?? new ConversationApiError("serviceUnavailable", "The command produced no reply.");
        if (!command.PlainTextErrors)
            return ProjectError(error.Code, error.Message, reply.Status);
        return reply.Status == StatusCodes.Status404NotFound
            ? Results.NotFound()
            : Results.Text(error.Message, "text/plain", statusCode: reply.Status);
    }

    /// <summary>True for the transient failures a caller may retry: storage, Orleans timeout, or an
    /// outbound HTTP failure. The ingress consumer abandons on the same set.</summary>
    internal static bool IsUnavailable(Exception ex) => ex is RequestFailedException or TimeoutException or HttpRequestException;

    private static IResult? LegacyRouteError(string raw, Guid bodyId)
    {
        if (!TryParseRouteId(raw, out var routeId))
            return BadRequest("conversationId must be a valid, non-empty GUID.");
        return bodyId == routeId ? null : BadRequest("Route conversationId and request body ConversationId must agree.");
    }

    private static IResult? ProjectRouteError(string raw, Guid bodyId, string name)
    {
        if (!TryParseRouteId(raw, out var routeId))
            return ProjectError("invalidRequest", $"{name} must be a valid, non-empty GUID.", StatusCodes.Status400BadRequest);
        return bodyId == routeId ? null
            : ProjectError("invalidRequest", "Route containerId and request body ContainerId must agree.", StatusCodes.Status400BadRequest);
    }

    private static IResult? TurnRouteError(string raw, Guid bodyId) =>
        TryParseRouteId(raw, out var id) && bodyId == id ? null : ProjectError("invalidRequest", "conversationId is invalid.", 400);

    private sealed class JsonBodyResult(int status, string json, string? location, bool retryAfter) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = status;
            if (location is not null)
                httpContext.Response.Headers["Location"] = location;
            if (retryAfter)
                httpContext.Response.Headers["Retry-After"] = "1";
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            return httpContext.Response.WriteAsync(json, httpContext.RequestAborted);
        }
    }

    // ═══════════════════════════════════════ Member identity ═══════════════════════════════════════

    private const string MemberItemKey = "forge.member";

    /// <summary>Rejects a request with no valid member before any route runs.</summary>
    private static async ValueTask<object?> RequireMemberAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!Guid.TryParse(http.Request.Headers[ConversationMemberHeader.Name].ToString(), out var member) || member == Guid.Empty)
            return ProjectError("memberRequired", $"{ConversationMemberHeader.Name} must carry the platform member id.", StatusCodes.Status400BadRequest);
        http.Items[MemberItemKey] = member;
        return await next(context);
    }

    private static Guid MemberOf(HttpContext http) => (Guid)http.Items[MemberItemKey]!;


    // ══════════════════════════════════════ Shared helpers ═════════════════════════════════════

    private static bool TryParseRouteId(string raw, out Guid id) => Guid.TryParse(raw, out id) && id != Guid.Empty;

    internal static IConversationGrain MemberGrain(Guid memberId, Guid id, IGrainFactory factory) =>
        factory.GetGrain<IConversationGrain>(ConversationAddress.ForMember(memberId, id).PartitionKey);

    private static async Task<IResult?> ProjectContainerErrorAsync(IConversationGrain grain)
    {
        var snapshot = await TryGetExistingSnapshotAsync(grain);
        if (snapshot is null) return ProjectError("notFound", "The Project Mission container was not found.", StatusCodes.Status404NotFound);
        return snapshot.Purpose == ConversationPurpose.ProjectMission
            ? null
            : ProjectError("wrongPurpose", "This conversation is not a Project Mission container.", StatusCodes.Status409Conflict);
    }

    private static bool TryParseCursor(string? anchor, string? before, out long? parsedAnchor, out long? parsedBefore)
    {
        parsedAnchor = null; parsedBefore = null;
        if (string.IsNullOrEmpty(anchor) && string.IsNullOrEmpty(before)) return true;
        if (string.IsNullOrEmpty(anchor) || string.IsNullOrEmpty(before) ||
            !long.TryParse(anchor, out var a) || !long.TryParse(before, out var b) || a <= 0 || b <= 0)
            return false;
        parsedAnchor = a; parsedBefore = b; return true;
    }

    private static bool TryParseRange(string? after, string? through, out long parsedAfter, out long? parsedThrough)
    {
        parsedAfter = 0; parsedThrough = null;
        if (!string.IsNullOrEmpty(after) && (!long.TryParse(after, out parsedAfter) || parsedAfter < 0)) return false;
        if (!string.IsNullOrEmpty(through) && (!long.TryParse(through, out var t) || t < 0)) return false;
        if (!string.IsNullOrEmpty(through)) parsedThrough = long.Parse(through!);
        return true;
    }

    private static IResult ProjectReadResult<T>(ConversationProjectReadResult result, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        result.ErrorCode is { } code ? ProjectError(code, result.ErrorMessage ?? "Project history request failed.", ProjectErrorStatus(code)) :
        JsonSerializer.Deserialize(result.PayloadJson ?? "", type) is { } payload ? Results.Ok(payload) :
        ProjectError("serviceUnavailable", "Project history response was invalid.", StatusCodes.Status503ServiceUnavailable);

    private static IResult ProjectError(string code, string message, int status) =>
        Results.Json(new ConversationApiError(code, message), ConversationContractsJsonContext.Default.ConversationApiError, statusCode: status);

    private static async Task<IResult> ProjectRouteAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (RequestFailedException)
        {
            return ProjectError("serviceUnavailable", "Project Mission storage is temporarily unavailable.", StatusCodes.Status503ServiceUnavailable);
        }
        catch (TimeoutException)
        {
            return ProjectError("serviceUnavailable", "Project Mission service is temporarily unavailable.", StatusCodes.Status503ServiceUnavailable);
        }
        catch (HttpRequestException)
        {
            return ProjectError("serviceUnavailable", "Project Mission service is temporarily unavailable.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static int ProjectErrorStatus(string code) => code switch
    {
        "invalidRequest" or "unknownMission" => StatusCodes.Status400BadRequest,
        "notFound" => StatusCodes.Status404NotFound,
        "legacyReadOnly" => StatusCodes.Status410Gone,
        "serviceUnavailable" => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status409Conflict,
    };

    /// <summary>Null for an uninitialized grain — a snapshot alone can never distinguish that from
    /// a genuinely empty checkpoint, so callers must never leak it as <c>200</c>.
    ///
    /// A pinned mission is what proves a run or control conversation exists. A Project Mission
    /// container pins none by design (43.21 task 1), so its existence invariant is instead its
    /// purpose paired with a non-null Project ID — checking only the mission would report every
    /// created container as missing.</summary>
    internal static async Task<ConversationSnapshot?> TryGetExistingSnapshotAsync(IConversationGrain grain)
    {
        var result = await grain.GetSnapshotAsync();
        var snapshot = JsonSerializer.Deserialize(result.SnapshotJson, ConversationContractsJsonContext.Default.ConversationSnapshot)!;

        var exists = !string.IsNullOrEmpty(snapshot.MissionRef) ||
            (snapshot.Purpose is ConversationPurpose.ProjectMission or ConversationPurpose.MissionConversation or ConversationPurpose.Evaluation && snapshot.ProjectId is not null);

        return exists ? snapshot : null;
    }

    private static ConversationCommandOutcomeResult Invalid(string reason)
        => new(ConversationCommandOutcome.Invalid, null, reason);

    private static IResult BadRequest(string? reason)
        => Results.Text(reason ?? "Bad request.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
}
