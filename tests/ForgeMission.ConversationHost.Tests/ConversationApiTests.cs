using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging.Ingress;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Integration tests against a live test Host: commands through the real
/// <c>conversation-ingress</c> handler (<see cref="CommandBus"/>, since the Host has no HTTP command
/// routes), queries and SSE through a real <see cref="HttpClient"/> against
/// <see cref="ConversationHostInstance.BaseAddress"/>.
/// </summary>
[Collection("Azurite")]
public class ConversationApiTests(AzuriteFixture fixture)
{
    private static HttpClient CreateClient(ConversationHostInstance host) => TestMembers.Client(host);

    // ── 1. Command routes ───────────────────────────────────────────────────────────

    [Fact]
    public async Task CommandsHaveNoHttpRoutes()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var id = Guid.NewGuid();
        string[] retired =
        [
            "/conversations", $"/conversations/{id}/commands", $"/conversations/{id}/tool-results",
            "/conversations/project-mission", $"/conversations/{id}/mission-runs", "/mission-conversations",
            $"/mission-conversations/{id}/turns", $"/mission-conversations/{id}/turns/retry",
            $"/mission-conversations/{id}/turns/cancel", "/evaluations", "/mission-hands/attach", "/mission-hands/detach",
            "/mission-hands/result", "/mission-hands/claim", "/mission-hands/confirmation", "/mission-hands/cancel",
            "/mission-hands/recover", "/conversations/project-control", $"/conversations/{id}/control-messages",
        ];

        foreach (var route in retired)
        {
            var response = await client.PostAsync(route, new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{route} → {response.StatusCode}");
        }
    }

    [Fact]
    public async Task Mission_conversation_using_an_unlisted_profile_is_rejected()
    {
        await using var host = await fixture.StartHostAsync();

        var created = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(Guid.NewGuid(), Guid.NewGuid(), ProfileLaunch("forbidden")), ConversationContractsJsonContext.Default.CreateMissionConversationRequest);

        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.Contains("provider profile", await created.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private static DurableMissionLaunch ProfileLaunch(string profile)
    {
        var source = $"mission Durable(task) = {{\n Researcher using {profile}\n}}\n";
        const string expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task",
            [new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved]);
        const string definition = "approved";
        return new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.NoHands, package);
    }

    [Fact]
    public async Task Mission_conversation_with_a_null_definition_is_a_bad_request()
    {
        await using var host = await fixture.StartHostAsync();
        const string source = "mission Durable(task) = {\n Researcher\n}\n";
        const string expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task", [new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved]);
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:x", null!, MissionHandsProfile.NoHands, package);
        var response = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(Guid.NewGuid(), Guid.NewGuid(), launch), ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Mission_turn_whose_start_command_is_over_the_checkpoint_budget_is_rejected()
    {
        await using var host = await fixture.StartHostAsync();
        var expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n" +
            new string('x', ConversationJsonLimits.MaxStartCommandJsonBytes);
        var launch = TestLaunches.LocalLaunch(expert);

        // Created through the grain handler: the Host directory row keeps the launch inline and
        // cannot hold one this large, so the over-budget check is reached at the turn.
        var create = new CreateMissionConversationRequest(Guid.NewGuid(), Guid.NewGuid(), launch);
        var created = await ConversationApiEndpoints.HandleCreateMissionConversationAsync(TestMembers.Owner, create, host.GrainFactory);
        Assert.Equal(ConversationCommandOutcome.Accepted, created.Outcome);
        var conversationId = created.Acceptance!.ConversationId;

        var response = await host.SendCommandAsync(ConversationMessageNames.StartLocalMissionTurn,
            new SubmitMissionTurnRequest(conversationId, Guid.NewGuid(), new string('i', 4_096)), ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("-byte limit", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissionConversation_CreateListTurnAndTerminalCancel_AreTypedAndIdempotent()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var project = Guid.NewGuid();
        var launch = TestLaunches.LocalLaunch();
        var create = new CreateMissionConversationRequest(project, Guid.NewGuid(), launch);
        var created = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, create, ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var value = (await created.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateMissionConversationResponse))!;
        Assert.Equal(0, value.AcceptedSequence);
        var list = await client.GetFromJsonAsync($"/mission-conversations/{project}", ConversationContractsJsonContext.Default.ListMissionConversationsResponse);
        Assert.Single(list!.Conversations);
        var other = await client.GetFromJsonAsync($"/mission-conversations/{Guid.NewGuid()}", ConversationContractsJsonContext.Default.ListMissionConversationsResponse);
        Assert.Empty(other!.Conversations);
        var turn = new SubmitMissionTurnRequest(value.ConversationId, Guid.NewGuid(), "hello");
        var submitted = await host.SendCommandAsync(ConversationMessageNames.StartLocalMissionTurn, turn, ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var accepted = (await submitted.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartLocalMissionTurnResponse))!;
        Assert.NotEqual(turn.CommandId, accepted.TurnId); // Host allocates durable turn identity.
        var duplicateSubmit = await host.SendCommandAsync(ConversationMessageNames.StartLocalMissionTurn, turn, ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);
        var duplicateAccepted = (await duplicateSubmit.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartLocalMissionTurnResponse))!;
        Assert.Equal(accepted, duplicateAccepted);
        var second = new SubmitMissionTurnRequest(value.ConversationId, Guid.NewGuid(), "again");
        var blocked = await host.SendCommandAsync(ConversationMessageNames.StartLocalMissionTurn, second, ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode); // one active turn at a time

        var grain = host.GetConversationGrain(TestMembers.Address(value.ConversationId));
        await host.AppendFactAsync(value.ConversationId, accepted.TurnAttemptId, 1, new LocalRunSucceeded(""));
        var beforeCancel = (await grain.ReadAfterAsync(0)).EventJson.Length;
        var cancel = new CancelMissionTurnRequest(value.ConversationId, accepted.TurnId, accepted.TurnAttemptId, Guid.NewGuid());
        var cancelled = await host.SendCommandAsync(ConversationMessageNames.CancelMissionTurn, cancel, ConversationContractsJsonContext.Default.CancelMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Accepted, cancelled.StatusCode);
        var cancelResult = (await cancelled.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CancelMissionTurnResponse))!;
        Assert.Equal(ConversationRunStatus.Completed, cancelResult.Status);
        Assert.Equal(beforeCancel, (await grain.ReadAfterAsync(0)).EventJson.Length); // Terminal completion wins.
    }

    [Fact]
    public async Task MissionConversation_LargeMessage_IsAcceptedAsABody_AndReplaysHydrated()
    {
        await using var host = await fixture.StartHostAsync();
        var conversationId = await host.CreateMissionConversationAsync();
        var goal = string.Concat(Enumerable.Repeat("0123456789abcdef", 25_000)) + "END"; // ~400 KB: three chunks

        await host.SubmitTurnAsync(conversationId, goal);

        var events = await ConversationApiEndpoints.HandleReadConversationEventsAsync(TestMembers.Owner,
            new ReadConversationEventsRequest(conversationId, 0), host.GrainFactory, host.Hydrator);
        Assert.Equal(goal, events.Events!.Single(e => e.Kind == ConversationEventKind.UserMessage).Text);
    }

    /// <summary>Stores a converted command's bodies (as its chunks would have) and returns the ingress command.</summary>
    private async Task<T> IngressAsync<T>(ConversationIngressExtraction<T> extraction)
    {
        foreach (var body in extraction.Bodies)
            await fixture.StoreAsync(TestMembers.Address(extraction.ConversationId), body);
        return extraction.Command;
    }

    [Fact]
    public async Task MissionConversation_ExactCreateRetryRepairsMissingHostDirectoryEntry()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var project = Guid.NewGuid();
        var request = NewMissionConversation(project, MissionHandsProfile.NoHands);
        var created = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, request, ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        var value = (await created.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateMissionConversationResponse))!;
        await host.MissionConversationDirectory.RemoveAsync(TestMembers.Tenant, project, value.ConversationId, CancellationToken.None);

        var missing = await client.GetFromJsonAsync($"/mission-conversations/{project}",
            ConversationContractsJsonContext.Default.ListMissionConversationsResponse);
        Assert.Empty(missing!.Conversations);

        var retried = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, request, ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        var repaired = await client.GetFromJsonAsync($"/mission-conversations/{project}",
            ConversationContractsJsonContext.Default.ListMissionConversationsResponse);
        Assert.Single(repaired!.Conversations);
    }

    [Fact]
    public async Task MissionConversation_SubstitutionUnderTheSameCommandIsRefused()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var request = NewMissionConversation(Guid.NewGuid(), MissionHandsProfile.NoHands);
        var first = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, request, ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var substituted = request with { Launch = request.Launch with { Profile = MissionHandsProfile.ProjectWorkspace } };
        var retry = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, substituted, ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
    }

    [Fact]
    public async Task MissionConversation_CreateReplaysReorderedNamedPinsButConflictsOnARehashedModelChange()
    {
        await using var host = await fixture.StartHostAsync();
        var launch = TestLaunches.MixedLaunch();
        var request = new CreateMissionConversationRequest(Guid.NewGuid(), Guid.NewGuid(), launch);
        var package = launch.Package!;
        var json = ConversationContractsJsonContext.Default;
        var created = await CreateAsync(package);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var original = await created.Content.ReadFromJsonAsync(json.CreateMissionConversationResponse);

        var replay = await CreateAsync(package with { ProviderSelections = [.. package.ProviderSelections!.Reverse()] });
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        var repeated = await replay.Content.ReadFromJsonAsync(json.CreateMissionConversationResponse);
        Assert.Equal(original!.ConversationId, repeated!.ConversationId);
        Assert.True(DurableMissionLaunchComparison.SameLaunch(launch, repeated.Launch));

        var changed = TestLaunches.MixedLaunch(new("claude-cli", "claude-sonnet-4-6")).Package!;
        Assert.NotEqual(package.PackageHash, changed.PackageHash);
        Assert.Equal(HttpStatusCode.Conflict, (await CreateAsync(changed)).StatusCode);

        Task<HttpResponseMessage> CreateAsync(DurableMissionPackage pin) =>
            host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation,
                request with { Launch = launch with { Package = pin } }, json.CreateMissionConversationRequest);
    }

    [Fact]
    public async Task MissionConversation_CreateIdempotencyComparesTheWholeImmutableLaunch()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var project = Guid.NewGuid();
        var request = NewMissionConversation(project, MissionHandsProfile.NoHands);
        var first = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, request, ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateMissionConversationResponse))!;

        // Rebuilt from scratch: same values, brand new object graph including a distinct
        // ResolvedExperts array. The pinned launch is compared after deserialization, so this
        // must still be the same conversation rather than a "pinned differently" conflict.
        var rebuilt = request with
        {
            Launch = NewMissionConversation(project, MissionHandsProfile.NoHands, request.Launch.MissionVersionId,
                "experts/Researcher/expert.md").Launch,
        };
        Assert.NotSame(request.Launch.Package!.ResolvedExperts, rebuilt.Launch.Package!.ResolvedExperts);
        var idempotent = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, rebuilt, ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Created, idempotent.StatusCode);
        var repeated = (await idempotent.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateMissionConversationResponse))!;
        Assert.Equal(created.ConversationId, repeated.ConversationId);

        // Same version identity, definition, hash and profile; only the frozen package differs.
        // A field-subset comparison would have accepted this as the same pinning.
        var repackaged = request with
        {
            Launch = NewMissionConversation(project, MissionHandsProfile.NoHands, request.Launch.MissionVersionId,
                "experts/Researcher/other.md").Launch,
        };
        Assert.Equal(request.Launch.MissionVersionId, repackaged.Launch.MissionVersionId);
        Assert.Equal(request.Launch.DefinitionHash, repackaged.Launch.DefinitionHash);
        Assert.Equal(request.Launch.Profile, repackaged.Launch.Profile);
        Assert.NotEqual(request.Launch.Package.PackageHash, repackaged.Launch.Package!.PackageHash);
        var conflict = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, repackaged, ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var listed = await client.GetFromJsonAsync($"/mission-conversations/{project}",
            ConversationContractsJsonContext.Default.ListMissionConversationsResponse);
        Assert.Single(listed!.Conversations);
    }

    private static CreateMissionConversationRequest NewMissionConversation(Guid projectId, MissionHandsProfile profile) =>
        NewMissionConversation(projectId, profile, Guid.NewGuid(), "experts/Researcher/expert.md");

    /// <summary>Version identity and package content are both caller-controlled so a test can
    /// build two admissible launches that differ ONLY deep inside the frozen package.
    /// <paramref name="lockPath"/> is validated for shape only but is hashed into the package.</summary>
    private static CreateMissionConversationRequest NewMissionConversation(
        Guid projectId, MissionHandsProfile profile, Guid missionVersionId, string lockPath, string definition = "approved")
    {
        const string source = "mission Durable(task) = {\n Researcher\n}\n";
        const string expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", lockPath, Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task", [new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved]);
        var launch = new DurableMissionLaunch(missionVersionId, 1, Hash(definition), definition, profile, package);
        return new CreateMissionConversationRequest(projectId, Guid.NewGuid(), launch);
    }

    private static string Hash(string content) => "sha256:" + Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    // ── 4. Malformed / unknown / active-run inputs ───────────────────────────────────

    [Fact]
    public async Task MalformedUnknownActiveRunInputs_MapToDocumentedStatusCodes()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);

        // 400: malformed JSON body — the edge gets a 400 reply and the message is dead-lettered.
        var (malformed, malformedReply) = await new InMemoryIngress(host).SendRawAsync(InMemoryIngress.Message(
            BinaryData.FromString("{not valid json"), ConversationMessageNames.StartLocalMissionTurn, TestMembers.Owner));
        Assert.Equal(ConversationIngressOutcome.DeadLettered, malformed.Outcome);
        Assert.Equal(400, malformedReply!.Status);

        // 400: empty required field.
        var emptyFieldResponse = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(Guid.NewGuid(), Guid.Empty, TestLaunches.Launch(MissionHandsProfile.NoHands)),
            ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.BadRequest, emptyFieldResponse.StatusCode);

        // 400: invalid route GUID.
        var badRouteResponse = await client.GetAsync("/conversations/not-a-guid");
        Assert.Equal(HttpStatusCode.BadRequest, badRouteResponse.StatusCode);

        var validStart = await host.StartRunAsync();

        // 400: negative / non-numeric `after`.
        var negativeAfterResponse = await client.GetAsync($"/conversations/{validStart.ConversationId}/events?after=-1");
        Assert.Equal(HttpStatusCode.BadRequest, negativeAfterResponse.StatusCode);
        var nonNumericAfterResponse = await client.GetAsync($"/conversations/{validStart.ConversationId}/events?after=abc");
        Assert.Equal(HttpStatusCode.BadRequest, nonNumericAfterResponse.StatusCode);

        // 404: unknown conversation, on every route that names one.
        var unknownId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/conversations/{unknownId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/conversations/{unknownId}/events")).StatusCode);
        var unknownTurnResponse = await host.SendCommandAsync(ConversationMessageNames.StartLocalMissionTurn,
            new SubmitMissionTurnRequest(unknownId, Guid.NewGuid(), "text"), ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);
        Assert.Equal(HttpStatusCode.NotFound, unknownTurnResponse.StatusCode);

        // 409: an active run already exists (a second turn while the first is still Running).
        var activeTurnResponse = await host.SendCommandAsync(ConversationMessageNames.StartLocalMissionTurn,
            new SubmitMissionTurnRequest(validStart.ConversationId, Guid.NewGuid(), "text"), ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Conflict, activeTurnResponse.StatusCode);

        // Bodies (Phase 54 Task 8): a goal past the old inline limit is a stored body, accepted.
        var largeGoal = new string('x', 40_000);
        var largeStart = await host.StartRunAsync(largeGoal);
        Assert.Equal(ConversationRunStatus.Running, largeStart.Status);
    }

    // ── 4b. Transport-neutral: the same Contracts message works without HTTP meaning ─

    [Fact]
    public async Task ContractsMessages_UsableDirectly_WithoutHttpMeaning()
    {
        await using var host = await fixture.StartHostAsync();
        var grainFactory = host.GrainFactory;

        var createRequest = new CreateMissionConversationRequest(Guid.NewGuid(), Guid.NewGuid(), TestLaunches.LocalLaunch());
        var createResult = await ConversationApiEndpoints.HandleCreateMissionConversationAsync(TestMembers.Owner, createRequest, grainFactory);
        Assert.Equal(ConversationCommandOutcome.Accepted, createResult.Outcome);
        var conversationId = createResult.Acceptance!.ConversationId;
        Assert.Equal(ConversationDeterministicIds.MissionConversation(createRequest.CommandId), conversationId);

        // Submit a turn purely through the transport-neutral reply builder — no HttpContext, no
        // route, no header anywhere in this call.
        var turnRequest = new SubmitMissionTurnRequest(conversationId, Guid.NewGuid(), "message-only turn");
        var turnReply = await host.Commands.StartLocalMissionTurnAsync(TestMembers.Owner,
            await IngressAsync(ConversationIngressBodies.SubmitMissionTurn(turnRequest)!));
        Assert.Equal(202, turnReply.Status);
        Assert.Equal(ConversationDeterministicIds.MissionTurnAttempt(turnRequest.CommandId),
            InMemoryIngress.Body(turnReply, ConversationContractsJsonContext.Default.StartLocalMissionTurnResponse).TurnAttemptId);

        // Not-found is expressed the same typed way for a message-level caller as for HTTP.
        var unknownReply = await host.Commands.StartLocalMissionTurnAsync(TestMembers.Owner, await IngressAsync(
            ConversationIngressBodies.SubmitMissionTurn(new SubmitMissionTurnRequest(Guid.NewGuid(), Guid.NewGuid(), "text"))!));
        Assert.Equal(404, unknownReply.Status);
    }

    [Fact]
    public async Task HandleGetConversationAsync_UsableDirectly_ReturnsRealGetConversationResponse()
    {
        await using var host = await fixture.StartHostAsync();
        var grainFactory = host.GrainFactory;

        var conversationId = (await host.StartRunAsync()).ConversationId;

        var found = await ConversationApiEndpoints.HandleGetConversationAsync(TestMembers.Owner, new GetConversationRequest(conversationId), grainFactory);
        Assert.Equal(ConversationQueryOutcome.Found, found.Outcome);
        Assert.NotNull(found.Response);
        Assert.Equal(ConversationPurpose.MissionConversation, found.Response!.Snapshot.Purpose);
        Assert.NotNull(found.Response.Snapshot.PinnedLaunch);
        Assert.Equal(2, found.Response.Snapshot.LastSequence);
        Assert.Equal(conversationId, found.Response.Snapshot.ConversationId);

        var notFound = await ConversationApiEndpoints.HandleGetConversationAsync(TestMembers.Owner, new GetConversationRequest(Guid.NewGuid()), grainFactory);
        Assert.Equal(ConversationQueryOutcome.NotFound, notFound.Outcome);
        Assert.Null(notFound.Response);
        Assert.NotNull(notFound.Reason);

        var invalid = await ConversationApiEndpoints.HandleGetConversationAsync(TestMembers.Owner, new GetConversationRequest(Guid.Empty), grainFactory);
        Assert.Equal(ConversationQueryOutcome.Invalid, invalid.Outcome);
        Assert.Null(invalid.Response);
    }

    [Fact]
    public async Task HandleReadConversationEventsAsync_UsableDirectly_YieldsRealOrderedEvents()
    {
        await using var host = await fixture.StartHostAsync();
        var grainFactory = host.GrainFactory;

        var conversationId = (await host.StartRunAsync()).ConversationId;

        var found = await ConversationApiEndpoints.HandleReadConversationEventsAsync(
            TestMembers.Owner, new ReadConversationEventsRequest(conversationId, 0), grainFactory, host.Hydrator);
        Assert.Equal(ConversationQueryOutcome.Found, found.Outcome);
        Assert.NotNull(found.Events);
        Assert.Equal([1L, 2L], found.Events!.Select(e => e.Sequence));
        Assert.Equal(ConversationEventKind.UserMessage, found.Events[0].Kind);
        Assert.Equal(ConversationEventKind.RunStatus, found.Events[1].Kind);

        // The `after` cursor is honored by the real query, not simulated.
        var afterFirst = await ConversationApiEndpoints.HandleReadConversationEventsAsync(
            TestMembers.Owner, new ReadConversationEventsRequest(conversationId, 1), grainFactory, host.Hydrator);
        Assert.Equal(ConversationQueryOutcome.Found, afterFirst.Outcome);
        Assert.Equal([2L], afterFirst.Events!.Select(e => e.Sequence));

        var notFound = await ConversationApiEndpoints.HandleReadConversationEventsAsync(
            TestMembers.Owner, new ReadConversationEventsRequest(Guid.NewGuid(), 0), grainFactory, host.Hydrator);
        Assert.Equal(ConversationQueryOutcome.NotFound, notFound.Outcome);
        Assert.Null(notFound.Events);

        var invalid = await ConversationApiEndpoints.HandleReadConversationEventsAsync(
            TestMembers.Owner, new ReadConversationEventsRequest(conversationId, -1), grainFactory, host.Hydrator);
        Assert.Equal(ConversationQueryOutcome.Invalid, invalid.Outcome);
        Assert.Null(invalid.Events);
    }

    // ── 5. SSE: disconnect/reconnect replay, subscribe/catch-up overlap ─────────────

    /// <summary>Phase 57 S1: a live stream on an idle conversation gets its headers at once, not
    /// with the first event — a client waiting for headers must never time out on a quiet one.</summary>
    [Fact]
    public async Task Sse_IdleConversation_SendsHeadersBeforeAnyEvent()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        client.Timeout = TimeSpan.FromSeconds(2);

        var startBody = await host.StartRunAsync();
        var address = TestMembers.Address(startBody.ConversationId);

        long last = 0;
        await foreach (var row in host.EventStore.ReadAfterAsync(address, 0, CancellationToken.None))
            last = row.Event.Sequence;

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/conversations/{startBody.ConversationId}/events?after={last}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Sse_DisconnectAndReconnect_ReplaysExactlyTheMissedEvents()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);

        var startBody = await host.StartRunAsync();
        var address = TestMembers.Address(startBody.ConversationId);

        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var firstRequest = new HttpRequestMessage(HttpMethod.Get, $"/conversations/{startBody.ConversationId}/events?after=0");
        using var firstResponse = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, cts1.Token);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        await using var firstStream = await firstResponse.Content.ReadAsStreamAsync(cts1.Token);
        using var firstReader = new StreamReader(firstStream);
        var initial = await ReadSseEventsAsync(firstReader, expectedCount: 2, cts1.Token);
        Assert.Equal([1L, 2L], initial.Select(e => e.Sequence));

        // Disconnect. A dropped SSE connection is a reconnect condition, never data loss.
        await cts1.CancelAsync();

        // Missed while disconnected.
        await AppendStepAsync(host, startBody.ConversationId, startBody.TurnAttemptId);

        // Reconnect from the last rendered sequence.
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var secondRequest = new HttpRequestMessage(HttpMethod.Get, $"/conversations/{startBody.ConversationId}/events?after=2");
        using var secondResponse = await client.SendAsync(secondRequest, HttpCompletionOption.ResponseHeadersRead, cts2.Token);
        await using var secondStream = await secondResponse.Content.ReadAsStreamAsync(cts2.Token);
        using var secondReader = new StreamReader(secondStream);

        var missed = await ReadSseEventsAsync(secondReader, expectedCount: 1, cts2.Token);
        var missedEvent = Assert.Single(missed);
        Assert.Equal(3, missedEvent.Sequence);
        Assert.Equal(ConversationEventKind.ParticipantStarted, missedEvent.Kind);
    }

    [Fact]
    public async Task Sse_SubscribeCatchUpOverlap_EventIsNeitherOmittedNorDuplicated()
    {
        ConversationHostInstance? capturedHost = null;
        ConversationAddress? capturedAddress = null;
        var runId = Guid.Empty;

        // Injects a concurrently accepted local fact (durable append + live publish,
        // through the actual grain) exactly during the writer's SECOND catch-up read — deterministic
        // reproduction of "an event landed between subscribe and the second read" without a timing
        // race. The route proves existence by the snapshot (Phase 54 B11), so call #1 is the
        // writer's first replay and #2 its second — injecting on call #2 lands exactly at that boundary.
        await using var host = await fixture.StartHostAsync(store => new InjectOnNthReadEventStore(store, injectOnCallNumber: 2, injectAsync: async () =>
        {
            await AppendStepAsync(capturedHost!, capturedAddress!.ConversationId, runId);
        }));
        capturedHost = host;

        using var client = CreateClient(host);

        var startBody = await host.StartRunAsync();
        capturedAddress = TestMembers.Address(startBody.ConversationId);
        runId = startBody.TurnAttemptId;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/conversations/{startBody.ConversationId}/events?after=0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var events = await ReadSseEventsAsync(reader, expectedCount: 3, cts.Token);
        Assert.Equal([1L, 2L, 3L], events.Select(e => e.Sequence)); // not omitted
        Assert.Equal(ConversationEventKind.ParticipantStarted, events[2].Kind);

        // Confirm no fourth (duplicate) frame follows within a short window.
        using var shortTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, shortTimeout.Token);
        var extra = await ReadSseEventsAsync(reader, expectedCount: 1, linked.Token);
        Assert.Empty(extra); // not duplicated
    }

    // ── 6. Live-only deltas (Phase 53.8) ────────────────────────────────────────────

    [Fact]
    public async Task Sse_WithDeltas_WritesADeltaAtTheCursorWithoutAnId_AndNeverMovesTheCursor()
    {
        await using var host = await fixture.StartHostAsync();
        var (conversationId, runId, reader, cts) = await OpenStreamAfterFirstStepAsync(host, "&deltas=true");
        using var _ = cts;
        var address = TestMembers.Address(conversationId);
        // A stale delta (behind the reader's cursor) is dropped; a delta at the cursor is written.
        host.EventHub.Publish(address, new ConversationEventRow(DeltaEvent(conversationId, runId, sequence: 2, "stale"), null));
        host.EventHub.Publish(address, new ConversationEventRow(DeltaEvent(conversationId, runId, sequence: 3, "Hel"), null));
        await host.AppendFactAsync(conversationId, runId, 2, new LocalRunStepSucceeded(1, "Hello"));

        var delta = await ReadFrameAsync(reader, cts.Token);
        Assert.DoesNotContain(delta, line => line.StartsWith("id:", StringComparison.Ordinal));
        var deltaEvent = FrameEvent(delta);
        Assert.Equal(ConversationEventKind.ParticipantDelta, deltaEvent.Kind);
        Assert.Equal("Hel", deltaEvent.Text);
        Assert.Equal(3, deltaEvent.Sequence);

        // The delta did not advance the cursor: the next durable event still follows, with its id.
        var message = await ReadFrameAsync(reader, cts.Token);
        Assert.Contains("id: 4", message);
        Assert.Equal(ConversationEventKind.ParticipantMessage, FrameEvent(message).Kind);
    }

    [Fact]
    public async Task Sse_WithoutDeltas_NeverWritesADelta()
    {
        await using var host = await fixture.StartHostAsync();
        var (conversationId, runId, reader, cts) = await OpenStreamAfterFirstStepAsync(host, "");
        using var _ = cts;
        var address = TestMembers.Address(conversationId);
        host.EventHub.Publish(address, new ConversationEventRow(DeltaEvent(conversationId, runId, sequence: 3, "Hel"), null));
        await host.AppendFactAsync(conversationId, runId, 2, new LocalRunStepSucceeded(1, "Hello"));

        var next = FrameEvent(await ReadFrameAsync(reader, cts.Token));
        Assert.Equal(ConversationEventKind.ParticipantMessage, next.Kind);
        Assert.Equal(4, next.Sequence);
    }

    /// <summary>Starts a Mission Conversation turn (events 1–2), opens its stream, appends a step start (event 3)
    /// and reads through it — after which the writer is certainly subscribed to live events.</summary>
    private async Task<(Guid ConversationId, Guid RunId, StreamReader Reader, CancellationTokenSource Cts)> OpenStreamAfterFirstStepAsync(
        ConversationHostInstance host, string query)
    {
        var client = CreateClient(host);
        var launch = TestLaunches.Launch(MissionHandsProfile.NoHands, expertMarkdown: """
            ---
            name: Researcher
            kind: rule
            check: word_count >= 1
            input: task
            output: answer
            ---
            Check the input.
            """);
        var start = await host.StartRunAsync(launch: launch);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/conversations/{start.ConversationId}/events?after=0{query}"),
            HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        Assert.Equal([1L, 2L], (await ReadSseEventsAsync(reader, expectedCount: 2, cts.Token)).Select(e => e.Sequence));

        await AppendStepAsync(host, start.ConversationId, start.TurnAttemptId);
        Assert.Equal(3, Assert.Single(await ReadSseEventsAsync(reader, expectedCount: 1, cts.Token)).Sequence);
        return (start.ConversationId, start.TurnAttemptId, reader, cts);
    }

    private static Task AppendStepAsync(ConversationHostInstance host, Guid conversationId, Guid runId) =>
        host.AppendFactAsync(conversationId, runId, 1, new LocalRunStepStarted(["Durable"], "Researcher", "step", 1));

    private static ConversationEvent DeltaEvent(Guid conversationId, Guid runId, long sequence, string text) => new(
        Guid.NewGuid(), 1, conversationId, runId, sequence, ConversationEventKind.ParticipantDelta, ConversationParticipant.Forge,
        1, text, null, null, null, DateTimeOffset.UtcNow);

    /// <summary>The raw lines of the next SSE frame, up to its blank line.</summary>
    private static async Task<List<string>> ReadFrameAsync(StreamReader reader, CancellationToken ct)
    {
        var lines = new List<string>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (lines.Count > 0) return lines;
                continue;
            }
            lines.Add(line);
        }
        throw new InvalidOperationException("The stream ended before a frame.");
    }

    private static ConversationEvent FrameEvent(List<string> frame) => JsonSerializer.Deserialize(
        frame.Single(line => line.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..],
        ConversationContractsJsonContext.Default.ConversationEvent)!;

    private static async Task<List<ConversationEvent>> ReadSseEventsAsync(StreamReader reader, int expectedCount, CancellationToken ct)
    {
        var events = new List<ConversationEvent>();
        string? dataLine = null;
        try
        {
            while (events.Count < expectedCount)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                    break;
                if (line.StartsWith("data: ", StringComparison.Ordinal))
                    dataLine = line["data: ".Length..];
                else if (line.Length == 0 && dataLine is not null)
                {
                    events.Add(JsonSerializer.Deserialize(dataLine, ConversationContractsJsonContext.Default.ConversationEvent)!);
                    dataLine = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // A timeout while confirming "nothing more arrives" is the expected outcome, not a
            // test failure — the caller reads an incomplete/empty result as exactly that signal.
        }
        return events;
    }

    /// <summary>Test-only <see cref="IConversationEventStore"/> decorator: on the
    /// <paramref name="injectOnCallNumber"/>th call to <see cref="ReadAfterAsync"/> across this
    /// store's whole lifetime, awaits <paramref name="injectAsync"/> BEFORE querying the real
    /// store — so whatever it durably appends is guaranteed visible to that same read, exactly as
    /// if another request's grain call had landed at that precise moment.</summary>
    private sealed class InjectOnNthReadEventStore(IConversationEventStore inner, int injectOnCallNumber, Func<Task> injectAsync)
        : IConversationEventStore
    {
        private int _readCallCount;

        public Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct)
            => inner.FindByEventIdAsync(address, eventId, ct);

        public Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct)
            => inner.ReadStateAsync(address, ct);

        public Task<StoredStateToken?> CommitAsync(
            ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
            IReadOnlyList<ConversationTransition> updates, CancellationToken ct)
            => inner.CommitAsync(address, expected, confirmed, updates, ct);

        public async IAsyncEnumerable<ConversationEventRow> ReadAfterAsync(
            ConversationAddress address, long sequence, [EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref _readCallCount) == injectOnCallNumber)
                await injectAsync();

            await foreach (var @event in inner.ReadAfterAsync(address, sequence, ct))
                yield return @event;
        }

        public Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct)
            => inner.ReadLatestForRunAsync(address, runId, ct);
    }
}
