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

    private static string SerializeProgress(ConversationProgress progress)
        => JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);

    // ── 1. Start + deterministic exact retry, snapshot, health ──────────────────────

    [Fact]
    public async Task StartConversation_Returns201AndTwoEvents_ExactRetryReturnsOriginalAcceptance()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);

        var commandId = Guid.NewGuid();
        var request = new StartConversationRequest(commandId, "Janus", "goal text", []);

        var response = await host.SendCommandAsync(ConversationMessageNames.StartConversation, request, ConversationContractsJsonContext.Default.StartConversationRequest);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse);
        Assert.NotNull(body);
        Assert.Equal(2, body!.AcceptedSequence);
        Assert.Equal(ConversationRunStatus.Queued, body.Status);

        // Deterministic, not random: derivable from the CommandId alone.
        Assert.Equal(ConversationDeterministicIds.Conversation(commandId), body.ConversationId);
        Assert.Equal(ConversationDeterministicIds.InitialRun(commandId), body.RunId);

        var snapshotResponse = await client.GetAsync($"/conversations/{body.ConversationId}");
        Assert.Equal(HttpStatusCode.OK, snapshotResponse.StatusCode);
        var getResponseBody = await snapshotResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.GetConversationResponse);
        Assert.NotNull(getResponseBody);
        Assert.Equal("Janus", getResponseBody!.Snapshot.MissionRef);
        Assert.Equal(2, getResponseBody.Snapshot.LastSequence);

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // Exact retry of the same request: same deterministic conversation/run, original
        // acceptance, no additional durable event.
        var retryResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, request, ConversationContractsJsonContext.Default.StartConversationRequest);
        Assert.Equal(HttpStatusCode.Created, retryResponse.StatusCode);
        var retryBody = await retryResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse);
        Assert.Equal(body.ConversationId, retryBody!.ConversationId);
        Assert.Equal(body.RunId, retryBody.RunId);
        Assert.Equal(body.AcceptedSequence, retryBody.AcceptedSequence);
        Assert.Equal(body.Status, retryBody.Status);

        var grain = host.GetConversationGrain(TestMembers.Address(body.ConversationId));
        Assert.Equal(2, (await grain.ReadAfterAsync(0)).EventJson.Length);
    }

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
            "/mission-hands/recover",
        ];

        foreach (var route in retired)
        {
            var response = await client.PostAsync(route, new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{route} → {response.StatusCode}");
        }
        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task RetiredProjectControlPosts_AreNotMapped()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);

        var create = await client.PostAsync("/conversations/project-control", new StringContent("{}", Encoding.UTF8, "application/json"));
        var submit = await client.PostAsync($"/conversations/{Guid.NewGuid()}/control-messages", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.True(create.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        Assert.True(submit.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Invalid_generic_package_is_rejected_before_any_worker_dispatch()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var projectId = Guid.NewGuid();
        var created = await host.SendCommandAsync(ConversationMessageNames.CreateProjectMissionContainer, new CreateProjectMissionContainerRequest(projectId, ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "goal"), ConversationContractsJsonContext.Default.CreateProjectMissionContainerRequest);
        var container = await created.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateProjectMissionContainerResponse);
        Assert.NotNull(container);

        const string expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        const string source = "mission Durable(task) = {\n Researcher using forbidden\n}\n";
        var packageInput = new DurableMissionPackageInput(1, "", source, "Durable", "task", [
            new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(packageInput), source, "Durable", "task", [resolved]);
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition", MissionHandsProfile.NoHands, package);

        var response = await host.SendCommandAsync(ConversationMessageNames.StartProjectMissionRun, new StartProjectMissionRunRequest(container.ContainerId, Guid.NewGuid(), "Durable", "input", launch), ConversationContractsJsonContext.Default.StartProjectMissionRunRequest);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Dispatcher.Sent);
    }

    // Phase 53.4: a Mission Conversation whose package selects a Core-listed profile is admitted
    // and dispatched; an unlisted profile is still rejected before anything is persisted or sent.
    [Fact]
    public async Task Mission_conversation_using_anthropic_is_admitted_and_dispatched()
    {
        await using var host = await fixture.StartHostAsync();
        var launch = ProfileLaunch("anthropic");

        var created = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(Guid.NewGuid(), Guid.NewGuid(), launch), ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var conversation = (await created.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateMissionConversationResponse))!;
        var submitted = await host.SendCommandAsync(ConversationMessageNames.SubmitMissionTurn,
            new SubmitMissionTurnRequest(conversation.ConversationId, Guid.NewGuid(), "hello"), ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);

        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var dispatched = Assert.Single(host.Dispatcher.Sent).Command;
        Assert.Equal(launch.Package!.PackageHash, dispatched.Launch!.Package!.PackageHash);
    }

    [Fact]
    public async Task Mission_conversation_using_an_unlisted_profile_is_rejected_before_dispatch()
    {
        await using var host = await fixture.StartHostAsync();

        var created = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(Guid.NewGuid(), Guid.NewGuid(), ProfileLaunch("forbidden")), ConversationContractsJsonContext.Default.CreateMissionConversationRequest);

        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.Contains("provider profile", await created.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(host.Dispatcher.Sent);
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
    public async Task Null_generic_definition_is_a_bad_request_before_dispatch()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var projectId = Guid.NewGuid();
        var created = await host.SendCommandAsync(ConversationMessageNames.CreateProjectMissionContainer, new CreateProjectMissionContainerRequest(projectId, ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "goal"), ConversationContractsJsonContext.Default.CreateProjectMissionContainerRequest);
        var container = await created.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateProjectMissionContainerResponse);
        const string source = "mission Durable(task) = {\n Researcher\n}\n";
        const string expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task", [new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved]);
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:x", null!, MissionHandsProfile.NoHands, package);
        var response = await host.SendCommandAsync(ConversationMessageNames.StartProjectMissionRun, new StartProjectMissionRunRequest(container!.ContainerId, Guid.NewGuid(), "Durable", "input", launch), ConversationContractsJsonContext.Default.StartProjectMissionRunRequest);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task Valid_generic_package_starts_and_is_readable_as_a_project_run()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var projectId = Guid.NewGuid();
        var created = await host.SendCommandAsync(ConversationMessageNames.CreateProjectMissionContainer, new CreateProjectMissionContainerRequest(projectId, ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "goal"), ConversationContractsJsonContext.Default.CreateProjectMissionContainerRequest);
        var container = await created.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateProjectMissionContainerResponse);
        Assert.NotNull(container);
        const string expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        const string source = "mission Durable(task) = {\n Researcher\n}\n";
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task", [
            new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved]);
        const string definition = "approved durable profile";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.NoHands, package);
        var commandId = Guid.NewGuid();

        var response = await host.SendCommandAsync(ConversationMessageNames.StartProjectMissionRun, new StartProjectMissionRunRequest(container.ContainerId, commandId, "Durable", "input", launch), ConversationContractsJsonContext.Default.StartProjectMissionRunRequest);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var dispatch = Assert.Single(host.Dispatcher.Sent).Command;
        Assert.Equal("Durable", dispatch.MissionRef);
        Assert.Equal(package.PackageHash, dispatch.Launch!.Package!.PackageHash);
        var grain = host.GetConversationGrain(TestMembers.Address(container.ContainerId));
        var receipt = await grain.ReadProjectCommandAsync(commandId);
        Assert.Null(receipt.ErrorCode);
        Assert.NotNull(receipt.PayloadJson);
    }

    [Fact]
    public async Task Generic_package_over_checkpoint_budget_is_rejected_before_dispatch()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var projectId = Guid.NewGuid();
        var created = await host.SendCommandAsync(ConversationMessageNames.CreateProjectMissionContainer, new CreateProjectMissionContainerRequest(projectId, ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "goal"), ConversationContractsJsonContext.Default.CreateProjectMissionContainerRequest);
        var container = await created.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateProjectMissionContainerResponse);
        const string source = "mission Durable(task) = {\n Researcher\n}\n";
        var expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n" +
            new string('x', ConversationJsonLimits.MaxStartCommandJsonBytes);
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task", [
            new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved]);
        const string definition = "approved";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.NoHands, package);

        var response = await host.SendCommandAsync(ConversationMessageNames.StartProjectMissionRun, new StartProjectMissionRunRequest(container!.ContainerId, Guid.NewGuid(), "Durable", new string('i', 4_096), launch), ConversationContractsJsonContext.Default.StartProjectMissionRunRequest);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task MissionConversation_CreateListTurnRetryAndTerminalCancel_AreTypedAndIdempotent()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var project = Guid.NewGuid();
        const string source = "mission Durable(task) = {\n Researcher\n}\n";
        const string expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task", [new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved]);
        const string definition = "approved";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.NoHands, package);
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
        var submitted = await host.SendCommandAsync(ConversationMessageNames.SubmitMissionTurn, turn, ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var accepted = (await submitted.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.SubmitMissionTurnResponse))!;
        Assert.NotEqual(turn.CommandId, accepted.TurnId); // Host allocates durable turn identity.
        var duplicateSubmit = await host.SendCommandAsync(ConversationMessageNames.SubmitMissionTurn, turn, ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);
        var duplicateAccepted = (await duplicateSubmit.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.SubmitMissionTurnResponse))!;
        Assert.Equal(accepted, duplicateAccepted);
        var retry = new RetryMissionTurnRequest(value.ConversationId, accepted.TurnId, Guid.NewGuid());
        var blocked = await host.SendCommandAsync(ConversationMessageNames.RetryMissionTurn, retry, ConversationContractsJsonContext.Default.RetryMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);

        var grain = host.GetConversationGrain(TestMembers.Address(value.ConversationId));
        var completed = new ConversationProgress(Guid.NewGuid(), value.ConversationId, accepted.TurnAttemptId,
            ConversationEventKind.RunStatus, ConversationParticipant.Forge, null, null, null, null, null, null, null,
            ConversationRunStatus.Completed, DateTimeOffset.UtcNow);
        Assert.Equal(ConversationProgressOutcome.Appended,
            (await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(completed)))).Outcome);

        var retried = await host.SendCommandAsync(ConversationMessageNames.RetryMissionTurn, retry, ConversationContractsJsonContext.Default.RetryMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Accepted, retried.StatusCode);
        var retryAccepted = (await retried.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.SubmitMissionTurnResponse))!;
        Assert.Equal(accepted.TurnId, retryAccepted.TurnId);
        Assert.NotEqual(accepted.TurnAttemptId, retryAccepted.TurnAttemptId);

        var retryCompleted = completed with { EventId = Guid.NewGuid(), RunId = retryAccepted.TurnAttemptId };
        Assert.Equal(ConversationProgressOutcome.Appended,
            (await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(retryCompleted)))).Outcome);
        var beforeCancel = (await grain.ReadAfterAsync(0)).EventJson.Length;
        var cancel = new CancelMissionTurnRequest(value.ConversationId, accepted.TurnId, retryAccepted.TurnAttemptId, Guid.NewGuid());
        var cancelled = await host.SendCommandAsync(ConversationMessageNames.CancelMissionTurn, cancel, ConversationContractsJsonContext.Default.CancelMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Accepted, cancelled.StatusCode);
        var cancelResult = (await cancelled.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CancelMissionTurnResponse))!;
        Assert.Equal(ConversationRunStatus.Completed, cancelResult.Status);
        Assert.Equal(beforeCancel, (await grain.ReadAfterAsync(0)).EventJson.Length); // Terminal completion wins.
    }

    // ── Phase 53.3: Mission Conversation memory ─────────────────────────────────────

    [Fact]
    public async Task MissionConversation_TurnMemory_CarriesEarlierLatestAttemptsOnceWithPlaceholderReplies()
    {
        await using var host = await fixture.StartHostAsync();
        var (conversationId, _) = await CreateMissionConversationAsync(host);
        var grain = host.GetConversationGrain(TestMembers.Address(conversationId));

        var first = await SubmitTurnAsync(host, conversationId, "my name is Ameer");
        Assert.Null(SentStart(host, first.TurnAttemptId).MissionInput); // no earlier turn: no history
        await FinishAttemptAsync(grain, conversationId, first.TurnAttemptId, ConversationRunStatus.Completed, "Hi Ameer");

        var second = await SubmitTurnAsync(host, conversationId, "what is my name?");
        var secondStart = SentStart(host, second.TurnAttemptId);
        Assert.Equal("what is my name?", await BodyAsync(conversationId, secondStart.Goal));
        Assert.Equal([User("my name is Ameer"), Assistant("Hi Ameer")], await HistoryAsync(conversationId, secondStart.MissionInput));
        await FinishAttemptAsync(grain, conversationId, second.TurnAttemptId, ConversationRunStatus.Failed, null);

        // A retry does not list its own turn as history.
        var retry = await RetryTurnAsync(host, conversationId, second.TurnId);
        Assert.Equal([User("my name is Ameer"), Assistant("Hi Ameer")],
            await HistoryAsync(conversationId, SentStart(host, retry.TurnAttemptId).MissionInput));
        await FinishAttemptAsync(grain, conversationId, retry.TurnAttemptId, ConversationRunStatus.Completed, "Your name is Ameer");

        var third = await SubmitTurnAsync(host, conversationId, "remember blue");
        await FinishAttemptAsync(grain, conversationId, third.TurnAttemptId, ConversationRunStatus.Failed, null);

        var fourth = await SubmitTurnAsync(host, conversationId, "what colour?");
        var fourthStart = SentStart(host, fourth.TurnAttemptId);
        Assert.Equal(
            [User("my name is Ameer"), Assistant("Hi Ameer"),
             User("what is my name?"), Assistant("Your name is Ameer"),
             User("remember blue"), Assistant("(no reply: run failed)")],
            await HistoryAsync(conversationId, fourthStart.MissionInput));
        Assert.Equal("what colour?", await BodyAsync(conversationId, fourthStart.Goal));
    }

    [Fact]
    public async Task MissionConversation_TurnMemory_EveryNoReplyTurnEndsWithAPlaceholderAssistantMessage()
    {
        await using var host = await fixture.StartHostAsync();
        var (conversationId, _) = await CreateMissionConversationAsync(host);
        var grain = host.GetConversationGrain(TestMembers.Address(conversationId));
        var rejected = await SubmitTurnAsync(host, conversationId, "a");
        await FinishAttemptAsync(grain, conversationId, rejected.TurnAttemptId, ConversationRunStatus.Rejected, null);
        var interrupted = await SubmitTurnAsync(host, conversationId, "b");
        await FinishAttemptAsync(grain, conversationId, interrupted.TurnAttemptId, ConversationRunStatus.Interrupted, null);
        // Completed without any participant message: no answer to send.
        var silent = await SubmitTurnAsync(host, conversationId, "c");
        await RecordAsync(grain, conversationId, silent.TurnAttemptId, ConversationEventKind.RunStatus, null, ConversationRunStatus.Completed);

        var next = await SubmitTurnAsync(host, conversationId, "next");
        var history = await HistoryAsync(conversationId, SentStart(host, next.TurnAttemptId).MissionInput);
        Assert.Equal(
            [User("a"), Assistant("(no reply: rejected)"),
             User("b"), Assistant("(no reply: run interrupted)"),
             User("c"), Assistant("(no reply)")],
            history);
        Assert.All(history, (message, i) => Assert.Equal(i % 2 == 0 ? MissionHistoryRole.User : MissionHistoryRole.Assistant, message.Role));
    }

    [Fact]
    public async Task MissionConversation_TurnMemory_StoresNonLatinTextAsUtf8Characters()
    {
        await using var host = await fixture.StartHostAsync();
        var (conversationId, _) = await CreateMissionConversationAsync(host);
        var grain = host.GetConversationGrain(TestMembers.Address(conversationId));
        const string tamilQuestion = "வணக்கம், என் பெயர் அமீர்";
        const string tamilAnswer = "வணக்கம் அமீர்!";
        var first = await SubmitTurnAsync(host, conversationId, tamilQuestion);
        await FinishAttemptAsync(grain, conversationId, first.TurnAttemptId, ConversationRunStatus.Completed, tamilAnswer);

        var next = await SubmitTurnAsync(host, conversationId, "என் பெயர் என்ன?");
        var reference = SentStart(host, next.TurnAttemptId).MissionInput;
        var stored = await BodyAsync(conversationId, reference);
        Assert.Contains(tamilQuestion, stored);
        Assert.Contains(tamilAnswer, stored);
        Assert.DoesNotContain("\\u", stored);
        Assert.Equal(Encoding.UTF8.GetByteCount(stored!), reference!.Utf8Bytes);
        Assert.Equal([User(tamilQuestion), Assistant(tamilAnswer)], await HistoryAsync(conversationId, reference));
    }

    [Fact]
    public async Task MissionConversation_TurnMemoryBudget_DropsOldestTurnsAndCountsTheGoal()
    {
        await using var host = await fixture.StartHostAsync();
        var (conversationId, _) = await CreateMissionConversationAsync(host);
        var grain = host.GetConversationGrain(TestMembers.Address(conversationId));
        for (var i = 0; i < 15; i++)
        {
            var turn = await SubmitTurnAsync(host, conversationId, $"turn-{i:00}");
            await FinishAttemptAsync(grain, conversationId, turn.TurnAttemptId, ConversationRunStatus.Completed,
                $"answer-{i:00} " + new string('x', 3000));
        }

        var latest = await SubmitTurnAsync(host, conversationId, "latest message");
        var latestStart = SentStart(host, latest.TurnAttemptId);
        var memory = await BodyAsync(conversationId, latestStart.MissionInput);
        // The fixed budget (B14) covers the goal plus the history JSON.
        Assert.True(latestStart.Goal.Utf8Bytes + Encoding.UTF8.GetByteCount(memory!) <= 32 * 1024);
        var history = MissionHistoryJson.Deserialize(memory!)!.Messages;
        Assert.DoesNotContain(history, message => message.Text == "turn-00");
        Assert.Equal(User("turn-14"), history[^2]);
        Assert.StartsWith("answer-14", history[^1].Text);
        Assert.DoesNotContain(history, message => message.Text == "latest message"); // the new message stays in Goal
        await FinishAttemptAsync(grain, conversationId, latest.TurnAttemptId, ConversationRunStatus.Completed, "ok");

        // Under ~1 KB of budget left after the new message: the goal alone, still accepted.
        var longGoal = new string('y', 32 * 1024 - 512);
        var large = await SubmitTurnAsync(host, conversationId, longGoal);
        var largeStart = SentStart(host, large.TurnAttemptId);
        Assert.Null(largeStart.MissionInput);
        Assert.Equal(longGoal, await BodyAsync(conversationId, largeStart.Goal));
    }

    [Fact]
    public async Task MissionConversation_ABodyLargerThanTheMemoryBudget_IsLeftOutOfMemory()
    {
        await using var host = await fixture.StartHostAsync();
        var (conversationId, _) = await CreateMissionConversationAsync(host);
        var grain = host.GetConversationGrain(TestMembers.Address(conversationId));
        var small = await SubmitTurnAsync(host, conversationId, "small question");
        await FinishAttemptAsync(grain, conversationId, small.TurnAttemptId, ConversationRunStatus.Completed, "small answer");
        var big = await SubmitTurnAsync(host, conversationId, new string('h', 400_000));
        Assert.Null(SentStart(host, big.TurnAttemptId).MissionInput); // the goal alone is over the budget
        await FinishAttemptAsync(grain, conversationId, big.TurnAttemptId, ConversationRunStatus.Completed, "noted");

        var next = await SubmitTurnAsync(host, conversationId, "and now?");
        // B14: the turn over the budget is left out; the rest of memory is unchanged.
        Assert.Equal([User("small question"), Assistant("small answer")],
            await HistoryAsync(conversationId, SentStart(host, next.TurnAttemptId).MissionInput));
    }

    [Fact]
    public async Task MissionConversation_LargeMessage_IsAcceptedAsABody_ReachesTheRunnerByReference_AndReplaysHydrated()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var (conversationId, _) = await CreateMissionConversationAsync(host);
        var goal = string.Concat(Enumerable.Repeat("0123456789abcdef", 25_000)) + "END"; // ~400 KB: three chunks

        var accepted = await SubmitTurnAsync(host, conversationId, goal);

        var start = SentStart(host, accepted.TurnAttemptId);
        Assert.True(start.Goal.Utf8Bytes > 2 * ConversationBodyLimits.ChunkBytes);
        var read = await client.GetAsync(ConversationBodies.Route(conversationId, start.Goal.BodyId));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(goal, await read.Content.ReadAsStringAsync());
        var events = await ConversationApiEndpoints.HandleReadConversationEventsAsync(TestMembers.Owner,
            new ReadConversationEventsRequest(conversationId, 0), host.GrainFactory, host.Hydrator);
        Assert.Equal(goal, events.Events!.Single(e => e.Kind == ConversationEventKind.UserMessage).Text);
    }

    private static async Task<(Guid ConversationId, DurableMissionLaunch Launch)> CreateMissionConversationAsync(
        ConversationHostInstance host, string definition = "approved")
    {
        var request = NewMissionConversation(Guid.NewGuid(), MissionHandsProfile.NoHands, Guid.NewGuid(), "experts/Researcher/expert.md", definition);
        var created = await host.SendCommandAsync(ConversationMessageNames.CreateMissionConversation, request,
            ConversationContractsJsonContext.Default.CreateMissionConversationRequest);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var value = (await created.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateMissionConversationResponse))!;
        return (value.ConversationId, request.Launch);
    }

    private static async Task<SubmitMissionTurnResponse> SubmitTurnAsync(ConversationHostInstance host, Guid conversationId,
        string text, Guid? commandId = null)
    {
        var response = await host.SendCommandAsync(ConversationMessageNames.SubmitMissionTurn,
            new SubmitMissionTurnRequest(conversationId, commandId ?? Guid.NewGuid(), text),
            ConversationContractsJsonContext.Default.SubmitMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.SubmitMissionTurnResponse))!;
    }

    private static async Task<SubmitMissionTurnResponse> RetryTurnAsync(ConversationHostInstance host, Guid conversationId, Guid turnId)
    {
        var response = await host.SendCommandAsync(ConversationMessageNames.RetryMissionTurn,
            new RetryMissionTurnRequest(conversationId, turnId, Guid.NewGuid()),
            ConversationContractsJsonContext.Default.RetryMissionTurnRequest);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.SubmitMissionTurnResponse))!;
    }

    /// <summary>Records what the runner emits for one attempt: an intermediate step message, the
    /// final answer (or an error), then the terminal status.</summary>
    private async Task FinishAttemptAsync(IConversationGrain grain, Guid conversationId, Guid attemptId,
        ConversationRunStatus status, string? answer)
    {
        await RecordAsync(grain, conversationId, attemptId, ConversationEventKind.ParticipantMessage, "intermediate step", null);
        if (answer is not null)
            await RecordAsync(grain, conversationId, attemptId, ConversationEventKind.ParticipantMessage, answer, null);
        else
            await RecordAsync(grain, conversationId, attemptId, ConversationEventKind.Error, null, null);
        await RecordAsync(grain, conversationId, attemptId, ConversationEventKind.RunStatus, null, status);
    }

    private async Task RecordAsync(IConversationGrain grain, Guid conversationId, Guid attemptId,
        ConversationEventKind kind, string? text, ConversationRunStatus? status)
    {
        var address = TestMembers.Address(conversationId);
        var eventId = Guid.NewGuid();
        var progress = new ConversationProgress(eventId, conversationId, attemptId, kind, ConversationParticipant.Forge,
            null, text is null ? null : await fixture.BodyAsync(address, text, eventId),
            kind == ConversationEventKind.Error ? await fixture.BodyAsync(address, "boom", eventId, ConversationBodyFields.Reason) : null,
            null, null, null, null, status, DateTimeOffset.UtcNow);
        Assert.Equal(ConversationProgressOutcome.Appended,
            (await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(progress)))).Outcome);
    }

    /// <summary>The text of a body in the owner's conversation, as the runner reads it.</summary>
    private async Task<string?> BodyAsync(Guid conversationId, ConversationBodyReference? reference) =>
        reference is null ? null : await fixture.ReadBodyAsync(TestMembers.Address(conversationId), reference);

    private async Task<ConversationToolRequestWire> ToolWireAsync(JsonElement arguments, Guid requestId, Guid conversationId) =>
        new(requestId, "read_file", await fixture.BodyAsync(TestMembers.Address(conversationId), arguments.GetRawText(),
            field: ConversationBodyFields.Arguments));

    /// <summary>Stores a converted command's bodies (as its chunks would have) and returns the ingress command.</summary>
    private async Task<T> IngressAsync<T>(ConversationIngressExtraction<T> extraction)
    {
        foreach (var body in extraction.Bodies)
            await fixture.StoreAsync(TestMembers.Address(extraction.ConversationId), body);
        return extraction.Command;
    }

    /// <summary>The history a start command carries, as the runner reads it; the command must carry one.</summary>
    private async Task<MissionHistoryMessage[]> HistoryAsync(Guid conversationId, ConversationBodyReference? reference)
    {
        var json = await BodyAsync(conversationId, reference);
        Assert.NotNull(json);
        return [.. MissionHistoryJson.Deserialize(json)!.Messages];
    }

    private static MissionHistoryMessage User(string text) => new(MissionHistoryRole.User, text);

    private static MissionHistoryMessage Assistant(string text) => new(MissionHistoryRole.Assistant, text);

    private static ConversationCommand SentStart(ConversationHostInstance host, Guid attemptId) =>
        host.Dispatcher.Sent.Last(sent => sent.Command.RunId == attemptId && sent.Command.Kind == ConversationCommandKind.StartMission).Command;

    private static int CommandBytes(ConversationCommand command) => Encoding.UTF8.GetByteCount(
        JsonSerializer.Serialize(command with { MemberId = null }, ConversationContractsJsonContext.Default.ConversationCommand));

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

    [Fact]
    public async Task Evaluation_IsHiddenAndDispatchesNoHandsEvenWhenCandidateDeclaresWorkspace()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);
        var project = Guid.NewGuid();
        var launch = NewMissionConversation(project, MissionHandsProfile.ProjectWorkspace).Launch;
        var request = new StartEvaluationRequest(project, Guid.NewGuid(), launch.MissionVersionId, Guid.NewGuid(), Guid.NewGuid(),
            1, launch.DefinitionHash, launch, "evaluate this");

        var mismatched = request with { DefinitionHash = Hash("different") };
        var refused = await host.SendCommandAsync(ConversationMessageNames.StartEvaluation, mismatched, ConversationContractsJsonContext.Default.StartEvaluationRequest);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Empty(host.Dispatcher.Sent);

        var started = await host.SendCommandAsync(ConversationMessageNames.StartEvaluation, request, ConversationContractsJsonContext.Default.StartEvaluationRequest);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        // B13: the reply carries ids and status; the projection is read through GetEvaluation.
        var startedReply = (await started.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartEvaluationResponse))!;
        Assert.Equal(ConversationRunStatus.Queued, startedReply.Status);
        var pending = (await client.GetFromJsonAsync($"/evaluations/{request.EvaluationResultId}",
            ConversationContractsJsonContext.Default.GetEvaluationResponse))!.Projection;
        Assert.Equal(startedReply.TurnAttemptId, pending.TurnAttemptId);
        Assert.False(pending.IsTerminal);
        Assert.Null(pending.TraceOrigin);
        var dispatch = Assert.Single(host.Dispatcher.Sent).Command;
        Assert.Equal(MissionHandsProfile.NoHands, dispatch.Launch!.Profile);
        Assert.Empty(dispatch.Capabilities);
        var listed = await client.GetFromJsonAsync($"/mission-conversations/{project}",
            ConversationContractsJsonContext.Default.ListMissionConversationsResponse);
        Assert.Empty(listed!.Conversations);

        var grain = host.GetConversationGrain(TestMembers.Address(pending.ConversationId));
        var outputId = Guid.NewGuid();
        var output = new ConversationProgress(outputId, pending.ConversationId, pending.TurnAttemptId,
            ConversationEventKind.ParticipantMessage, ConversationParticipant.Implementer, null,
            await fixture.BodyAsync(TestMembers.Address(pending.ConversationId), "observed answer", outputId), null,
            null, null, null, null, null, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(output)));
        var finished = output with { EventId = Guid.NewGuid(), Kind = ConversationEventKind.RunStatus, Text = null, RunStatus = ConversationRunStatus.Completed };
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(finished)));

        var terminal = await client.GetFromJsonAsync($"/evaluations/{request.EvaluationResultId}",
            ConversationContractsJsonContext.Default.GetEvaluationResponse);
        Assert.True(terminal!.Projection.IsTerminal);
        Assert.Equal(EvaluationOutcomeWire.Succeeded, terminal.Projection.ObservedOutcome);
        Assert.Equal("observed answer", terminal.Projection.ObservedOutputSummary);
        Assert.NotNull(terminal.Projection.TraceOrigin);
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

    // ── 2. Follow-up: pinned mission/capabilities, not client-supplied ──────────────

    [Fact]
    public async Task Followup_AcceptsWithoutClientSuppliedMissionOrCapabilities_DispatcherObservesPinnedCapabilities()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);

        using var schemaDoc = JsonDocument.Parse("""{"type":"object"}""");
        var capabilities = new[] { new ConversationCapabilityDeclaration("read_file", "Reads a file", schemaDoc.RootElement) };
        var startRequest = new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", capabilities);

        var startResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, startRequest, ConversationContractsJsonContext.Default.StartConversationRequest);
        var startBody = await startResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse);

        // Terminate the first run — Task 6 adds no completion route, so this goes straight through
        // the grain, exactly as a real Worker-reported RunStatus(Completed) fact would arrive.
        var address = TestMembers.Address(startBody!.ConversationId);
        var grain = host.GetConversationGrain(address);
        var completed = new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, startBody.RunId, ConversationEventKind.RunStatus,
            ConversationParticipant.Forge, null, null, null, null, null, null, null,
            ConversationRunStatus.Completed, DateTimeOffset.UtcNow);
        var completeAcceptance = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(completed)));
        Assert.Equal(ConversationProgressOutcome.Appended, completeAcceptance.Outcome);

        var followupRequest = new SubmitConversationCommandRequest(startBody.ConversationId, Guid.NewGuid(), "follow-up text");
        var followupResponse = await host.SendCommandAsync(ConversationMessageNames.SubmitConversationCommand, followupRequest, ConversationContractsJsonContext.Default.SubmitConversationCommandRequest);

        Assert.Equal(HttpStatusCode.Accepted, followupResponse.StatusCode);
        var followupBody = await followupResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.SubmitConversationCommandResponse);
        Assert.NotNull(followupBody);
        Assert.NotEqual(startBody.RunId, followupBody!.RunId);
        Assert.Equal(ConversationRunStatus.Queued, followupBody.Status);

        var followupDispatch = Assert.Single(
            host.Dispatcher.Sent, s => s.Command.Kind == ConversationCommandKind.StartMission && s.Command.RunId == followupBody.RunId);
        Assert.Equal("follow-up text", await BodyAsync(startBody.ConversationId, followupDispatch.Command.Goal));
        Assert.Equal(capabilities.Length, followupDispatch.Command.Capabilities.Length);
        Assert.Equal(capabilities[0].Name, followupDispatch.Command.Capabilities[0].Name);
        Assert.Equal(capabilities[0].Description, followupDispatch.Command.Capabilities[0].Description);
    }

    // ── 3. Tool results: expected-request validation, exact duplicate, mismatch ─────

    [Fact]
    public async Task ToolResult_ValidatesExpectedRequest_ExactDuplicateReturnsOriginal_MismatchIs409()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);

        var startRequest = new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []);
        var startResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, startRequest, ConversationContractsJsonContext.Default.StartConversationRequest);
        var startBody = await startResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse);

        var address = TestMembers.Address(startBody!.ConversationId);
        var grain = host.GetConversationGrain(address);

        var toolRequestId = Guid.NewGuid();
        using var argsDoc = JsonDocument.Parse("""{"path":"mission/notes.md"}""");
        var toolRequested = new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, startBody.RunId, ConversationEventKind.ToolRequested,
            ConversationParticipant.Implementer, 1, null, null, null,
            await ToolWireAsync(argsDoc.RootElement, toolRequestId, address.ConversationId), null, null, null, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(toolRequested)));

        var commandId = Guid.NewGuid();
        var toolResultRequest = new SubmitToolResultRequest(startBody.ConversationId, commandId, toolRequestId, "file contents", false);

        var firstResponse = await host.SendCommandAsync(ConversationMessageNames.SubmitToolResult, toolResultRequest, ConversationContractsJsonContext.Default.SubmitToolResultRequest);
        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
        var firstBody = await firstResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.SubmitToolResultResponse);
        Assert.NotNull(firstBody);
        Assert.Equal(ConversationRunStatus.WaitingForTool, firstBody!.Status);

        // Exact duplicate retry: original acceptance, no new event/dispatch.
        var duplicateResponse = await host.SendCommandAsync(ConversationMessageNames.SubmitToolResult, toolResultRequest, ConversationContractsJsonContext.Default.SubmitToolResultRequest);
        Assert.Equal(HttpStatusCode.Accepted, duplicateResponse.StatusCode);
        var duplicateBody = await duplicateResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.SubmitToolResultResponse);
        Assert.Equal(firstBody.AcceptedSequence, duplicateBody!.AcceptedSequence);

        var toolContinuation = Assert.Single(host.Dispatcher.Sent, s => s.Command.Kind == ConversationCommandKind.ContinueAfterTool).Command;
        Assert.Null(toolContinuation.MissionInput); // a turn with no history: its continuation carries none either
        var eventsAfterDuplicate = await grain.ReadAfterAsync(0);
        var deserialized = eventsAfterDuplicate.EventJson
            .Select(json => JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)!).ToList();
        Assert.Single(deserialized, e => e.Kind == ConversationEventKind.ToolResult);

        // Same CommandId, different content: 409, no state advance.
        var mismatchRequest = new SubmitToolResultRequest(startBody.ConversationId, commandId, toolRequestId, "different content", false);
        var mismatchResponse = await host.SendCommandAsync(ConversationMessageNames.SubmitToolResult, mismatchRequest, ConversationContractsJsonContext.Default.SubmitToolResultRequest);
        Assert.Equal(HttpStatusCode.Conflict, mismatchResponse.StatusCode);

        var eventsAfterMismatch = await grain.ReadAfterAsync(0);
        Assert.Equal(eventsAfterDuplicate.EventJson.Length, eventsAfterMismatch.EventJson.Length);
    }

    // ── 4. Malformed / unknown / active-run inputs ───────────────────────────────────

    [Fact]
    public async Task MalformedUnknownActiveRunInputs_MapToDocumentedStatusCodes()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = CreateClient(host);

        // 400: malformed JSON body — the edge gets a 400 reply and the message is dead-lettered.
        var (malformed, malformedReply) = await new InMemoryIngress(host).SendRawAsync(InMemoryIngress.Message(
            BinaryData.FromString("{not valid json"), ConversationMessageNames.StartConversation, TestMembers.Owner));
        Assert.Equal(ConversationIngressOutcome.DeadLettered, malformed.Outcome);
        Assert.Equal(400, malformedReply!.Status);

        // 400: empty required field.
        var emptyFieldResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, new StartConversationRequest(Guid.Empty, "Janus", "goal", []), ConversationContractsJsonContext.Default.StartConversationRequest);
        Assert.Equal(HttpStatusCode.BadRequest, emptyFieldResponse.StatusCode);

        // 400: unsupported mission.
        var wrongMissionResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, new StartConversationRequest(Guid.NewGuid(), "NotJanus", "goal", []), ConversationContractsJsonContext.Default.StartConversationRequest);
        Assert.Equal(HttpStatusCode.BadRequest, wrongMissionResponse.StatusCode);

        // 400: invalid route GUID.
        var badRouteResponse = await client.GetAsync("/conversations/not-a-guid");
        Assert.Equal(HttpStatusCode.BadRequest, badRouteResponse.StatusCode);

        var validStartResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), ConversationContractsJsonContext.Default.StartConversationRequest);
        var validStartBody = await validStartResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse);

        // 400: negative / non-numeric `after`.
        var negativeAfterResponse = await client.GetAsync($"/conversations/{validStartBody!.ConversationId}/events?after=-1");
        Assert.Equal(HttpStatusCode.BadRequest, negativeAfterResponse.StatusCode);
        var nonNumericAfterResponse = await client.GetAsync($"/conversations/{validStartBody.ConversationId}/events?after=abc");
        Assert.Equal(HttpStatusCode.BadRequest, nonNumericAfterResponse.StatusCode);

        // 404: unknown conversation, on every route that names one.
        var unknownId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/conversations/{unknownId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/conversations/{unknownId}/events")).StatusCode);
        var unknownFollowupResponse = await host.SendCommandAsync(ConversationMessageNames.SubmitConversationCommand, new SubmitConversationCommandRequest(unknownId, Guid.NewGuid(), "text"), ConversationContractsJsonContext.Default.SubmitConversationCommandRequest);
        Assert.Equal(HttpStatusCode.NotFound, unknownFollowupResponse.StatusCode);
        var unknownToolResultResponse = await host.SendCommandAsync(ConversationMessageNames.SubmitToolResult, new SubmitToolResultRequest(unknownId, Guid.NewGuid(), Guid.NewGuid(), "content", false), ConversationContractsJsonContext.Default.SubmitToolResultRequest);
        Assert.Equal(HttpStatusCode.NotFound, unknownToolResultResponse.StatusCode);

        // 409: an active run already exists (follow-up while the first run is still Queued).
        var activeFollowupResponse = await host.SendCommandAsync(ConversationMessageNames.SubmitConversationCommand, new SubmitConversationCommandRequest(validStartBody.ConversationId, Guid.NewGuid(), "text"), ConversationContractsJsonContext.Default.SubmitConversationCommandRequest);
        Assert.Equal(HttpStatusCode.Conflict, activeFollowupResponse.StatusCode);

        // Bodies (Phase 54 Task 8): a goal or tool result past the old inline limits is a stored body, accepted.
        var largeGoal = new string('x', 40_000);
        var largeStartResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, new StartConversationRequest(Guid.NewGuid(), "Janus", largeGoal, []), ConversationContractsJsonContext.Default.StartConversationRequest);
        Assert.Equal(HttpStatusCode.Created, largeStartResponse.StatusCode);

        var oversizedToolRequestId = Guid.NewGuid();
        using var oversizedArgsDoc = JsonDocument.Parse("""{"path":"mission/notes.md"}""");
        var toolRequestedForOversized = new ConversationProgress(
            Guid.NewGuid(), validStartBody.ConversationId, validStartBody.RunId, ConversationEventKind.ToolRequested,
            ConversationParticipant.Implementer, 1, null, null, null,
            await ToolWireAsync(oversizedArgsDoc.RootElement, oversizedToolRequestId, validStartBody.ConversationId), null, null, null,
            DateTimeOffset.UtcNow);
        var validGrain = host.GetConversationGrain(TestMembers.Address(validStartBody.ConversationId));
        await validGrain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(toolRequestedForOversized)));
        var eventsBeforeOversizedToolResult = await validGrain.ReadAfterAsync(0);

        var largeContent = new string('y', 60_000);
        var largeToolResultResponse = await host.SendCommandAsync(ConversationMessageNames.SubmitToolResult, new SubmitToolResultRequest(validStartBody.ConversationId, Guid.NewGuid(), oversizedToolRequestId, largeContent, false), ConversationContractsJsonContext.Default.SubmitToolResultRequest);
        Assert.Equal(HttpStatusCode.Accepted, largeToolResultResponse.StatusCode);

        var eventsAfterLargeToolResult = await validGrain.ReadAfterAsync(0);
        Assert.Equal(eventsBeforeOversizedToolResult.EventJson.Length + 1, eventsAfterLargeToolResult.EventJson.Length);
    }

    // ── 4b. Transport-neutral: the same Contracts message works without HTTP meaning ─

    [Fact]
    public async Task ContractsMessages_UsableDirectly_WithoutHttpMeaning()
    {
        await using var host = await fixture.StartHostAsync();
        var grainFactory = host.GrainFactory;

        var startRequest = new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []);
        var startResult = await ConversationApiEndpoints.HandleStartConversationAsync(TestMembers.Owner,
            await IngressAsync(ConversationIngressBodies.StartConversation(startRequest)!), grainFactory);
        Assert.Equal(ConversationCommandOutcome.Accepted, startResult.Outcome);
        var conversationId = startResult.Acceptance!.ConversationId;
        var runId = startResult.Acceptance.RunId;

        // Terminate the run directly, then submit a follow-up purely through the message handler —
        // no HttpContext, no route, no header anywhere in this call.
        var grain = host.GetConversationGrain(TestMembers.Address(conversationId));
        var completed = new ConversationProgress(
            Guid.NewGuid(), conversationId, runId, ConversationEventKind.RunStatus,
            ConversationParticipant.Forge, null, null, null, null, null, null, null,
            ConversationRunStatus.Completed, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(completed)));

        var followupRequest = new SubmitConversationCommandRequest(conversationId, Guid.NewGuid(), "message-only follow-up");
        var followupResult = await ConversationApiEndpoints.HandleSubmitCommandAsync(TestMembers.Owner,
            await IngressAsync(ConversationIngressBodies.SubmitConversationCommand(followupRequest)!), grainFactory);
        Assert.Equal(ConversationCommandOutcome.Accepted, followupResult.Outcome);

        // Not-found is expressed the same typed way for a message-level caller as for HTTP.
        var unknownResult = await ConversationApiEndpoints.HandleSubmitCommandAsync(
            TestMembers.Owner, await IngressAsync(ConversationIngressBodies.SubmitConversationCommand(
                new SubmitConversationCommandRequest(Guid.NewGuid(), Guid.NewGuid(), "text"))!), grainFactory);
        Assert.Equal(ConversationCommandOutcome.NotFound, unknownResult.Outcome);
    }

    [Fact]
    public async Task HandleGetConversationAsync_UsableDirectly_ReturnsRealGetConversationResponse()
    {
        await using var host = await fixture.StartHostAsync();
        var grainFactory = host.GrainFactory;

        var startResult = await ConversationApiEndpoints.HandleStartConversationAsync(
            TestMembers.Owner, await IngressAsync(ConversationIngressBodies.StartConversation(
                new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []))!), grainFactory);
        var conversationId = startResult.Acceptance!.ConversationId;

        var found = await ConversationApiEndpoints.HandleGetConversationAsync(TestMembers.Owner, new GetConversationRequest(conversationId), grainFactory, host.Hydrator);
        Assert.Equal(ConversationQueryOutcome.Found, found.Outcome);
        Assert.NotNull(found.Response);
        Assert.Equal("Janus", found.Response!.Snapshot.MissionRef);
        Assert.Equal(conversationId, found.Response.Snapshot.ConversationId);

        var notFound = await ConversationApiEndpoints.HandleGetConversationAsync(TestMembers.Owner, new GetConversationRequest(Guid.NewGuid()), grainFactory, host.Hydrator);
        Assert.Equal(ConversationQueryOutcome.NotFound, notFound.Outcome);
        Assert.Null(notFound.Response);
        Assert.NotNull(notFound.Reason);

        var invalid = await ConversationApiEndpoints.HandleGetConversationAsync(TestMembers.Owner, new GetConversationRequest(Guid.Empty), grainFactory, host.Hydrator);
        Assert.Equal(ConversationQueryOutcome.Invalid, invalid.Outcome);
        Assert.Null(invalid.Response);
    }

    [Fact]
    public async Task HandleReadConversationEventsAsync_UsableDirectly_YieldsRealOrderedEvents()
    {
        await using var host = await fixture.StartHostAsync();
        var grainFactory = host.GrainFactory;

        var startResult = await ConversationApiEndpoints.HandleStartConversationAsync(
            TestMembers.Owner, await IngressAsync(ConversationIngressBodies.StartConversation(
                new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []))!), grainFactory);
        var conversationId = startResult.Acceptance!.ConversationId;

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

        var startResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), ConversationContractsJsonContext.Default.StartConversationRequest);
        var startBody = await startResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse);
        var address = TestMembers.Address(startBody!.ConversationId);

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

        var startResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), ConversationContractsJsonContext.Default.StartConversationRequest);
        var startBody = await startResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse);
        var address = TestMembers.Address(startBody!.ConversationId);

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
        var grain = host.GetConversationGrain(address);
        var progress = new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, startBody.RunId, ConversationEventKind.ParticipantStarted,
            ConversationParticipant.Proposer, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
        var progressAcceptance = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(progress)));
        Assert.Equal(ConversationProgressOutcome.Appended, progressAcceptance.Outcome);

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

        // Injects a REAL, concurrently-accepted progress fact (durable append + live publish,
        // through the actual grain) exactly during the writer's SECOND catch-up read — deterministic
        // reproduction of "an event landed between subscribe and the second read" without a timing
        // race. The route proves existence by the snapshot (Phase 54 B11), so call #1 is the
        // writer's first replay and #2 its second — injecting on call #2 lands exactly at that boundary.
        await using var host = await fixture.StartHostAsync(store => new InjectOnNthReadEventStore(store, injectOnCallNumber: 2, injectAsync: async () =>
        {
            var grain = capturedHost!.GetConversationGrain(capturedAddress!);
            var progress = new ConversationProgress(
                Guid.NewGuid(), capturedAddress!.ConversationId, runId, ConversationEventKind.ParticipantStarted,
                ConversationParticipant.Proposer, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
            await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(progress)));
        }));
        capturedHost = host;

        using var client = CreateClient(host);

        var startResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation, new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), ConversationContractsJsonContext.Default.StartConversationRequest);
        var startBody = await startResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse);
        capturedAddress = TestMembers.Address(startBody!.ConversationId);
        runId = startBody.RunId;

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
        var grain = host.GetConversationGrain(address);

        // A stale delta (behind the reader's cursor) is dropped; a delta at the cursor is written.
        host.EventHub.Publish(address, new ConversationEventRow(DeltaEvent(conversationId, runId, sequence: 2, "stale"), null));
        var published = await grain.PublishDeltaAsync(new ConversationProgressInput(SerializeProgress(Delta(conversationId, runId, "Hel"))));
        Assert.Equal(ConversationProgressOutcome.Published, published.Outcome);
        await RecordAsync(grain, conversationId, runId, ConversationEventKind.ParticipantMessage, "Hello");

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
        var grain = host.GetConversationGrain(TestMembers.Address(conversationId));

        await grain.PublishDeltaAsync(new ConversationProgressInput(SerializeProgress(Delta(conversationId, runId, "Hel"))));
        await RecordAsync(grain, conversationId, runId, ConversationEventKind.ParticipantMessage, "Hello");

        var next = FrameEvent(await ReadFrameAsync(reader, cts.Token));
        Assert.Equal(ConversationEventKind.ParticipantMessage, next.Kind);
        Assert.Equal(4, next.Sequence);
    }

    /// <summary>Starts a conversation (events 1–2), opens its stream, appends a step start (event 3)
    /// and reads through it — after which the writer is certainly subscribed to live events.</summary>
    private async Task<(Guid ConversationId, Guid RunId, StreamReader Reader, CancellationTokenSource Cts)> OpenStreamAfterFirstStepAsync(
        ConversationHostInstance host, string query)
    {
        var client = CreateClient(host);
        var startResponse = await host.SendCommandAsync(ConversationMessageNames.StartConversation,
            new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), ConversationContractsJsonContext.Default.StartConversationRequest);
        var start = (await startResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartConversationResponse))!;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/conversations/{start.ConversationId}/events?after=0{query}"),
            HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        Assert.Equal([1L, 2L], (await ReadSseEventsAsync(reader, expectedCount: 2, cts.Token)).Select(e => e.Sequence));

        await RecordAsync(host.GetConversationGrain(TestMembers.Address(start.ConversationId)), start.ConversationId, start.RunId,
            ConversationEventKind.ParticipantStarted, null);
        Assert.Equal(3, Assert.Single(await ReadSseEventsAsync(reader, expectedCount: 1, cts.Token)).Sequence);
        return (start.ConversationId, start.RunId, reader, cts);
    }

    private async Task RecordAsync(IConversationGrain grain, Guid conversationId, Guid runId, ConversationEventKind kind, string? text)
    {
        var eventId = Guid.NewGuid();
        var progress = new ConversationProgress(eventId, conversationId, runId, kind, ConversationParticipant.Forge,
            1, text is null ? null : await fixture.BodyAsync(TestMembers.Address(conversationId), text, eventId),
            null, null, null, null, null, null, DateTimeOffset.UtcNow);
        var acceptance = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(progress)));
        Assert.Equal(ConversationProgressOutcome.Appended, acceptance.Outcome);
    }

    private static ConversationProgress Delta(Guid conversationId, Guid runId, string text) => new(
        Guid.NewGuid(), conversationId, runId, ConversationEventKind.ParticipantDelta, ConversationParticipant.Forge,
        1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow, DeltaText: text);

    private static ConversationEvent DeltaEvent(Guid conversationId, Guid runId, long sequence, string text) => new(
        Guid.NewGuid(), 1, conversationId, runId, sequence, ConversationEventKind.ParticipantDelta, ConversationParticipant.Forge,
        1, text, null, null, null, null, null, null, DateTimeOffset.UtcNow);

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
