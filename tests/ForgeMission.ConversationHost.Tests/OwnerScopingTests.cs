using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Phase 52.1 Task 5 owner link: a conversation belongs to the member that created it. A second
/// member gets not found — never forbidden — on every query and on every command that targets an
/// existing id; a create by the second member makes that member's own conversation and leaves the
/// owner's untouched. A request with no member is rejected before any grain call.
/// </summary>
[Collection("Azurite")]
public class OwnerScopingTests(AzuriteFixture fixture)
{
    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;

    [Fact]
    public async Task ASecondMember_GetsNotFound_OnEveryQueryAndEveryCommandOnAnExistingId()
    {
        await using var host = await fixture.StartHostAsync();
        var owned = await OwnedStateAsync(host);
        using var other = TestMembers.Client(host, TestMembers.Other);
        using var owner = TestMembers.Client(host);

        // Queries: the owner reads each one; the second member gets 404 on each.
        string[] queries =
        [
            $"/conversations/{owned.Conversation}",
            $"/conversations/{owned.Conversation}/events",
            $"/evaluations/{owned.EvaluationResultId}",
            $"/conversations/{owned.Container}/runs",
            $"/conversations/{owned.Container}/runs/{owned.Run}",
            $"/conversations/{owned.Container}/runs/{owned.Run}/events",
            $"/conversations/{owned.Container}/project-commands/{owned.RunCommand}",
        ];
        foreach (var query in queries)
        {
            if (!query.EndsWith("/events", StringComparison.Ordinal) || query.Contains("/runs/", StringComparison.Ordinal))
                Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(query)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(query)).StatusCode);
        }

        var work = new GetMissionHandsWorkRequest(owned.MissionConversation, owned.Attachment, owned.Session);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync("/mission-hands/work", work, Json.GetMissionHandsWorkRequest)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync("/mission-hands/work", work, Json.GetMissionHandsWorkRequest)).StatusCode);

        // The directory is per member: the second member's view of the owner's Project is empty.
        Assert.Single((await owner.GetFromJsonAsync($"/mission-conversations/{owned.ProjectId}", Json.ListMissionConversationsResponse))!.Conversations);
        Assert.Empty((await other.GetFromJsonAsync($"/mission-conversations/{owned.ProjectId}", Json.ListMissionConversationsResponse))!.Conversations);

        // Commands on an existing id, over the bus as the second member: every one is not found.
        var bus = new InMemoryIngress(host);
        var tool = Guid.NewGuid();
        await AssertNotFoundAsync(bus, ConversationMessageNames.SubmitConversationCommand,
            new SubmitConversationCommandRequest(owned.Conversation, Guid.NewGuid(), "hi"), Json.SubmitConversationCommandRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.SubmitToolResult,
            new SubmitToolResultRequest(owned.Conversation, Guid.NewGuid(), owned.ToolRequest, "x", false), Json.SubmitToolResultRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.StartProjectMissionRun,
            new StartProjectMissionRunRequest(owned.Container, Guid.NewGuid(), ProjectMissionNames.Naive, "task"), Json.StartProjectMissionRunRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.SubmitMissionTurn,
            new SubmitMissionTurnRequest(owned.MissionConversation, Guid.NewGuid(), "hi"), Json.SubmitMissionTurnRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.RetryMissionTurn,
            new RetryMissionTurnRequest(owned.MissionConversation, owned.Turn, Guid.NewGuid()), Json.RetryMissionTurnRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.CancelMissionTurn,
            new CancelMissionTurnRequest(owned.MissionConversation, owned.Turn, owned.TurnAttempt, Guid.NewGuid()), Json.CancelMissionTurnRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.AttachMissionHands,
            new AttachMissionHandsRequest(owned.MissionConversation, Guid.NewGuid(), Guid.NewGuid(), owned.Launch), Json.AttachMissionHandsRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.DetachMissionHands,
            new DetachMissionHandsRequest(owned.MissionConversation, owned.Attachment), Json.DetachMissionHandsRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.SubmitMissionHandsResult,
            new SubmitMissionToolResultRequest(owned.MissionConversation, owned.Attachment, owned.TurnAttempt, Guid.NewGuid(), tool,
                MissionToolOutcome.Succeeded, "x", null), Json.SubmitMissionToolResultRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.ClaimMissionHandsWork,
            new ClaimMissionHandsWorkRequest(owned.MissionConversation, owned.Attachment, owned.Session), Json.ClaimMissionHandsWorkRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.BeginMissionHandsConfirmation,
            new BeginMissionHandsConfirmationRequest(owned.MissionConversation, owned.Attachment, tool), Json.BeginMissionHandsConfirmationRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.CancelMissionHandsAttempt,
            new CancelMissionHandsAttemptRequest(owned.MissionConversation, owned.Attachment, owned.TurnAttempt, tool, "stop"),
            Json.CancelMissionHandsAttemptRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.RecoverMissionHandsInFlight,
            new RecoverMissionHandsInFlightRequest(owned.MissionConversation, owned.Attachment, owned.Session), Json.RecoverMissionHandsInFlightRequest);

        // The same holds on the remaining HTTP command routes.
        var httpTurn = await other.PostAsJsonAsync($"/mission-conversations/{owned.MissionConversation}/turns",
            new SubmitMissionTurnRequest(owned.MissionConversation, Guid.NewGuid(), "hi"), Json.SubmitMissionTurnRequest);
        Assert.Equal(HttpStatusCode.NotFound, httpTurn.StatusCode);

        Assert.Equal(owned.DispatchedBefore, host.Dispatcher.Sent.Count); // Nothing the second member sent reached mission-command.
    }

    [Fact]
    public async Task ASecondMembersCreate_WithTheOwnersIds_MakesItsOwnConversation_AndLeavesTheOwnersUntouched()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var projectId = Guid.NewGuid();
        var create = new CreateProjectMissionContainerRequest(projectId, ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "goal");
        var ownerContainer = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.CreateProjectMissionContainer, create,
            Json.CreateProjectMissionContainerRequest), Json.CreateProjectMissionContainerResponse).ContainerId;
        Assert.Equal(202, (await bus.SendAsync(ConversationMessageNames.StartProjectMissionRun,
            new StartProjectMissionRunRequest(ownerContainer, Guid.NewGuid(), ProjectMissionNames.Naive, "task"), Json.StartProjectMissionRunRequest)).Status);
        var ownerEvents = (await host.GetConversationGrain(TestMembers.Address(ownerContainer)).ReadAfterAsync(0)).EventJson.Length;

        var otherCreate = await bus.SendAsync(ConversationMessageNames.CreateProjectMissionContainer, create,
            Json.CreateProjectMissionContainerRequest, TestMembers.Other);
        Assert.Equal(201, otherCreate.Status);
        Assert.Equal(0, InMemoryIngress.Body(otherCreate, Json.CreateProjectMissionContainerResponse).AcceptedSequence); // A fresh container.

        Assert.Equal(ownerEvents, (await host.GetConversationGrain(TestMembers.Address(ownerContainer)).ReadAfterAsync(0)).EventJson.Length);
        using var owner = TestMembers.Client(host);
        using var other = TestMembers.Client(host, TestMembers.Other);
        Assert.Single((await owner.GetFromJsonAsync($"/conversations/{ownerContainer}/runs", Json.ProjectRunPage))!.Runs);
        Assert.Empty((await other.GetFromJsonAsync($"/conversations/{ownerContainer}/runs", Json.ProjectRunPage))!.Runs);
    }

    [Fact]
    public async Task ARequestWithNoMember_IsRejectedBeforeAnyGrainCall()
    {
        await using var host = await fixture.StartHostAsync();
        using var anonymous = new HttpClient { BaseAddress = host.BaseAddress };
        using var malformed = new HttpClient { BaseAddress = host.BaseAddress };
        malformed.DefaultRequestHeaders.Add(ConversationMemberHeader.Name, "not-a-guid");

        foreach (var client in new[] { anonymous, malformed })
        {
            var start = await client.PostAsJsonAsync("/conversations",
                new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), Json.StartConversationRequest);
            Assert.Equal(HttpStatusCode.BadRequest, start.StatusCode);
            Assert.Equal("memberRequired", (await start.Content.ReadFromJsonAsync(Json.ConversationApiError))!.Code);

            var read = await client.GetAsync($"/conversations/{Guid.NewGuid()}");
            Assert.Equal(HttpStatusCode.BadRequest, read.StatusCode);
        }

        Assert.Empty(host.Dispatcher.Sent);
        using var health = new HttpClient { BaseAddress = host.BaseAddress };
        Assert.NotEqual(HttpStatusCode.BadRequest, (await health.GetAsync("/health")).StatusCode);
    }

    private static async Task AssertNotFoundAsync<T>(InMemoryIngress bus, string name, T request, JsonTypeInfo<T> type)
    {
        var reply = await bus.SendAsync(name, request, type, TestMembers.Other);
        Assert.True(reply.Status == 404, $"{name} returned {reply.Status} {reply.Error}");
        Assert.Equal("notFound", reply.Error!.Code);
    }

    private sealed record OwnedState(
        Guid Conversation, Guid ToolRequest, Guid ProjectId, Guid Container, Guid Run, Guid RunCommand,
        Guid MissionConversation, DurableMissionLaunch Launch, Guid Attachment, Guid Session, Guid Turn, Guid TurnAttempt,
        Guid EvaluationResultId, int DispatchedBefore);

    /// <summary>One of each kind of conversation, all owned by <see cref="TestMembers.Owner"/>.</summary>
    private static async Task<OwnedState> OwnedStateAsync(ConversationHostInstance host)
    {
        var bus = new InMemoryIngress(host);
        var start = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.StartConversation,
            new StartConversationRequest(Guid.NewGuid(), "Janus", "goal", []), Json.StartConversationRequest), Json.StartConversationResponse);
        var toolRequest = await ConversationIngressTests.RequestToolAsync(host, start.ConversationId, start.RunId);

        var projectId = Guid.NewGuid();
        var container = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.CreateProjectMissionContainer,
            new CreateProjectMissionContainerRequest(projectId, ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "goal"),
            Json.CreateProjectMissionContainerRequest), Json.CreateProjectMissionContainerResponse).ContainerId;
        var runCommand = Guid.NewGuid();
        var run = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.StartProjectMissionRun,
            new StartProjectMissionRunRequest(container, runCommand, ProjectMissionNames.Naive, "task"), Json.StartProjectMissionRunRequest),
            Json.StartProjectMissionRunResponse).RunId;

        var launch = TestLaunches.Launch(MissionHandsProfile.ProjectWorkspace);
        var missionConversation = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(projectId, Guid.NewGuid(), launch), Json.CreateMissionConversationRequest),
            Json.CreateMissionConversationResponse).ConversationId;
        var attachment = Guid.NewGuid();
        var session = Guid.NewGuid();
        Assert.Equal(200, (await bus.SendAsync(ConversationMessageNames.AttachMissionHands,
            new AttachMissionHandsRequest(missionConversation, attachment, session, launch), Json.AttachMissionHandsRequest)).Status);
        var turn = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.SubmitMissionTurn,
            new SubmitMissionTurnRequest(missionConversation, Guid.NewGuid(), "hello"), Json.SubmitMissionTurnRequest), Json.SubmitMissionTurnResponse);

        var evaluation = TestLaunches.Evaluation(projectId);
        Assert.Equal(202, (await bus.SendAsync(ConversationMessageNames.StartEvaluation, evaluation, Json.StartEvaluationRequest)).Status);

        return new OwnedState(start.ConversationId, toolRequest, projectId, container, run, runCommand, missionConversation, launch,
            attachment, session, turn.TurnId, turn.TurnAttemptId, evaluation.EvaluationResultId, host.Dispatcher.Sent.Count);
    }
}
