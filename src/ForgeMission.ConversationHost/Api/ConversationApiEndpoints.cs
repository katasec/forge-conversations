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
    /// <summary>Maps internal read routes. The route policy authorizes the calling service before
    /// the member filter reads its platform-resolved <see cref="ConversationMemberHeader.Name"/>.
    /// Only queries use HTTP. Commands arrive on <c>conversation-ingress</c>.</summary>
    public static void MapConversationApi(this WebApplication app)
    {
        var api = app.MapGroup("").AddEndpointFilter(RequireMemberAsync);
        MapQueryRoutes(api);
    }

    /// <summary>The read routes and the event stream: direct reads, every one scoped to the calling
    /// member, so another member's id reads as not found.</summary>
    private static void MapQueryRoutes(RouteGroupBuilder api)
    {
        var viewer = api.MapGroup("").RequireAuthorization(ConversationReadAuth.Viewer);
        viewer.MapGet("/mission-projects", (HttpContext http, IProjectMissionConversationDirectoryStore directory, CancellationToken ct) =>
            ProjectRouteAsync(async () => TypedResults.Json(await directory.ReadProjectIdsAsync(MemberOf(http), ct),
                ConversationContractsJsonContext.Default.GuidArray)));
        viewer.MapGet("/mission-project-summaries", (HttpContext http, IProjectMissionConversationDirectoryStore directory, CancellationToken ct) =>
            ProjectRouteAsync(async () => TypedResults.Json(await directory.ReadProjectSummariesAsync(MemberOf(http), ct),
                ConversationContractsJsonContext.Default.MissionProjectSummaryArray)));
        viewer.MapGet("/mission-projects/{projectId}/name", (string projectId, HttpContext http, IProjectMissionConversationDirectoryStore directory, CancellationToken ct) =>
            ProjectRouteAsync(() => GetMissionProjectNameAsync(MemberOf(http), projectId, directory, ct)));

        var viewerOrApi = api.MapGroup("").RequireAuthorization(ConversationReadAuth.ViewerOrApi);
        viewerOrApi.MapGet("/conversations/{conversationId}", (string conversationId, HttpContext http, IGrainFactory grains) =>
            ProjectRouteAsync(() => GetConversationAsync(MemberOf(http), conversationId, grains)));
        viewerOrApi.MapGet("/conversations/{conversationId}/events", (string conversationId, string? after, bool? deltas, HttpContext http, IGrainFactory grains, ConversationSseWriter sseWriter, CancellationToken ct) =>
            StreamEventsAsync(MemberOf(http), conversationId, after, deltas == true, grains, sseWriter, http.Response, ct));
        viewerOrApi.MapGet("/mission-conversations/{projectId}", (string projectId, HttpContext http, IGrainFactory grains, IProjectMissionConversationDirectoryStore directory) =>
            ProjectRouteAsync(() => ListMissionConversationsAsync(MemberOf(http), projectId, grains, directory)));

    }

    // ═══════════════════════════ Transport-neutral message handlers ═══════════════════════════
    // No HTTP type appears in this section. Each handler validates its own message's fields (a
    // message-level concern, not an HTTP one) and returns a typed outcome the caller — HTTP today,
    // potentially something else later — maps to its own transport's status/error shape.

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
        Guid memberId, ReadConversationEventsRequest request, IGrainFactory grainFactory, ConversationBodyHydrator hydrator)
    {
        if (request.ConversationId == Guid.Empty || request.After < 0)
            return new ReadConversationEventsOutcomeResult(
                ConversationQueryOutcome.Invalid, null, "conversationId is required and after must be non-negative.");

        var address = ConversationAddress.ForMember(memberId, request.ConversationId);
        var grain = grainFactory.GetGrain<IConversationGrain>(address.PartitionKey);

        if (await TryGetExistingSnapshotAsync(grain) is null)
            return new ReadConversationEventsOutcomeResult(ConversationQueryOutcome.NotFound, null, "Conversation not found.");

        var batch = await grain.ReadAfterAsync(request.After);
        var events = new ConversationEvent[batch.EventJson.Length];
        for (var i = 0; i < events.Length; i++)
            events[i] = await hydrator.HydrateAsync(address,
                JsonSerializer.Deserialize(batch.EventJson[i], ConversationContractsJsonContext.Default.ConversationEvent)!,
                ConversationBodyJson.DeserializeEvent(batch.BodiesJson[i]), CancellationToken.None);
        return new ReadConversationEventsOutcomeResult(ConversationQueryOutcome.Found, events, null);
    }

    private static async Task<IResult> GetMissionProjectNameAsync(Guid memberId, string projectId,
        IProjectMissionConversationDirectoryStore directory, CancellationToken ct)
    {
        if (!TryParseRouteId(projectId, out var id)) return ProjectError("invalidRequest", "projectId is required.", 400);
        return TypedResults.Json(await directory.ReadProjectNameAsync(memberId, id, ct), ConversationContractsJsonContext.Default.MissionProjectSummary);
    }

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
        Guid memberId, string conversationId, string? after, bool includeDeltas, IGrainFactory grainFactory, ConversationSseWriter sseWriter,
        HttpResponse response, CancellationToken ct)
    {
        if (!TryParseRouteId(conversationId, out var id))
            return BadRequest("conversationId must be a valid, non-empty GUID.");

        long afterSequence = 0;
        if (!string.IsNullOrEmpty(after) && (!long.TryParse(after, out afterSequence) || afterSequence < 0))
            return BadRequest("after must be a non-negative integer.");

        // Existence is proved by the snapshot (Phase 54 B11), not a full event read: the SSE
        // writer then replays, subscribes, and hydrates on its own.
        if (await TryGetExistingSnapshotAsync(MemberGrain(memberId, id, grainFactory)) is null)
            return Results.NotFound();

        await sseWriter.WriteAsync(response, ConversationAddress.ForMember(memberId, id), afterSequence, includeDeltas, ct);
        return Results.Empty;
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
            return ProjectError("serviceUnavailable", "Conversation storage is temporarily unavailable.", StatusCodes.Status503ServiceUnavailable);
        }
        catch (TimeoutException)
        {
            return ProjectError("serviceUnavailable", "The Conversation Host is temporarily unavailable.", StatusCodes.Status503ServiceUnavailable);
        }
        catch (HttpRequestException)
        {
            return ProjectError("serviceUnavailable", "The Conversation Host is temporarily unavailable.", StatusCodes.Status503ServiceUnavailable);
        }
        catch (ConversationBodyUnavailableException)
        {
            return ProjectError("serviceUnavailable", "A stored body could not be read.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>Null for an uninitialized grain: a snapshot alone cannot tell that from an empty
    /// checkpoint, so callers must never serve it as <c>200</c>. A Mission Conversation exists once
    /// its purpose and Project id are set.</summary>
    internal static async Task<ConversationSnapshot?> TryGetExistingSnapshotAsync(IConversationGrain grain)
    {
        var result = await grain.GetSnapshotAsync();
        var snapshot = JsonSerializer.Deserialize(result.SnapshotJson, ConversationContractsJsonContext.Default.ConversationSnapshot)!;
        return snapshot.Purpose == ConversationPurpose.MissionConversation && snapshot.ProjectId is not null ? snapshot : null;
    }

    private static ConversationCommandOutcomeResult Invalid(string reason)
        => new(ConversationCommandOutcome.Invalid, null, reason);

    private static IResult BadRequest(string? reason)
        => Results.Text(reason ?? "Bad request.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
}
