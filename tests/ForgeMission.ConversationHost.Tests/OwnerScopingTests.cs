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
            $"/conversations/{owned.MissionConversation}",
            $"/conversations/{owned.MissionConversation}/events",
        ];
        foreach (var query in queries)
        {
            // The events route is a live stream, so only the snapshot is read to completion by the owner.
            if (!query.EndsWith("/events", StringComparison.Ordinal))
                Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(query)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(query)).StatusCode);
        }

        // The directory is per member: the second member's view of the owner's Project is empty.
        Assert.Single((await owner.GetFromJsonAsync($"/mission-conversations/{owned.ProjectId}", Json.ListMissionConversationsResponse))!.Conversations);
        Assert.Empty((await other.GetFromJsonAsync($"/mission-conversations/{owned.ProjectId}", Json.ListMissionConversationsResponse))!.Conversations);

        // Commands on an existing id, over the bus as the second member: every one is not found.
        var bus = new InMemoryIngress(host);
        await AssertNotFoundAsync(bus, ConversationMessageNames.StartLocalMissionTurn,
            new SubmitMissionTurnRequest(owned.MissionConversation, Guid.NewGuid(), "hi"), Json.SubmitMissionTurnRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.CancelMissionTurn,
            new CancelMissionTurnRequest(owned.MissionConversation, owned.Turn, owned.TurnAttempt, Guid.NewGuid()), Json.CancelMissionTurnRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.RenewLocalRun,
            new RenewLocalRunRequest(owned.MissionConversation, owned.TurnAttempt, 1), Json.RenewLocalRunRequest);
        await AssertNotFoundAsync(bus, ConversationMessageNames.AppendLocalRunFact,
            new AppendLocalRunFactRequest(owned.MissionConversation, owned.TurnAttempt, 1, new LocalRunSucceeded("foreign")),
            Json.AppendLocalRunFactRequest);
        var snapshot = (await owner.GetFromJsonAsync($"/conversations/{owned.MissionConversation}", Json.GetConversationResponse))!.Snapshot;
        Assert.Equal(2, snapshot.LastSequence);
        Assert.Equal(ConversationRunStatus.Running, snapshot.Status);
    }

    [Fact]
    public async Task ASecondMembersCreate_WithTheOwnersIds_MakesItsOwnConversation_AndLeavesTheOwnersUntouched()
    {
        await using var host = await fixture.StartHostAsync();
        var bus = new InMemoryIngress(host);
        var projectId = Guid.NewGuid();
        var create = new CreateMissionConversationRequest(projectId, Guid.NewGuid(), TestLaunches.LocalLaunch());
        var ownerConversation = InMemoryIngress.Body(await bus.SendAsync(ConversationMessageNames.CreateMissionConversation, create,
            Json.CreateMissionConversationRequest), Json.CreateMissionConversationResponse).ConversationId;
        await host.SubmitTurnAsync(ownerConversation);
        var ownerEvents = (await host.GetConversationGrain(TestMembers.Address(ownerConversation)).ReadAfterAsync(0)).EventJson.Length;

        var otherCreate = await bus.SendAsync(ConversationMessageNames.CreateMissionConversation, create,
            Json.CreateMissionConversationRequest, TestMembers.Other);
        Assert.Equal(201, otherCreate.Status);
        var otherConversation = InMemoryIngress.Body(otherCreate, Json.CreateMissionConversationResponse);
        Assert.Equal(ownerConversation, otherConversation.ConversationId); // The same id, in the second member's own space.
        Assert.Equal(0, otherConversation.AcceptedSequence); // A fresh conversation.

        Assert.Equal(ownerEvents, (await host.GetConversationGrain(TestMembers.Address(ownerConversation)).ReadAfterAsync(0)).EventJson.Length);
        using var owner = TestMembers.Client(host);
        using var other = TestMembers.Client(host, TestMembers.Other);
        Assert.Equal(ownerEvents, (await owner.GetFromJsonAsync($"/conversations/{ownerConversation}", Json.GetConversationResponse))!.Snapshot.LastSequence);
        Assert.Equal(0, (await other.GetFromJsonAsync($"/conversations/{ownerConversation}", Json.GetConversationResponse))!.Snapshot.LastSequence);
        Assert.Single((await owner.GetFromJsonAsync($"/mission-conversations/{projectId}", Json.ListMissionConversationsResponse))!.Conversations);
        Assert.Single((await other.GetFromJsonAsync($"/mission-conversations/{projectId}", Json.ListMissionConversationsResponse))!.Conversations);
    }

    [Fact]
    public async Task ARequestWithNoMember_IsRejectedBeforeAnyGrainCall()
    {
        await using var host = await fixture.StartHostAsync();
        using var missing = TestMembers.Client(host);
        missing.DefaultRequestHeaders.Remove(ConversationMemberHeader.Name);
        using var malformed = TestMembers.Client(host);
        malformed.DefaultRequestHeaders.Remove(ConversationMemberHeader.Name);
        malformed.DefaultRequestHeaders.Add(ConversationMemberHeader.Name, "not-a-guid");

        foreach (var client in new[] { missing, malformed })
        {
            // Commands without a member are covered on the bus (ConversationIngressTests); every
            // remaining HTTP route is a query.
            var read = await client.GetAsync($"/conversations/{Guid.NewGuid()}");
            Assert.Equal(HttpStatusCode.BadRequest, read.StatusCode);
            Assert.Equal("memberRequired", (await read.Content.ReadFromJsonAsync(Json.ConversationApiError))!.Code);
        }

        using var health = new HttpClient { BaseAddress = host.BaseAddress };
        Assert.Equal(HttpStatusCode.OK, (await health.GetAsync("/health")).StatusCode);
    }

    private static async Task AssertNotFoundAsync<T>(InMemoryIngress bus, string name, T request, JsonTypeInfo<T> type)
    {
        var reply = await bus.SendAsync(name, request, type, TestMembers.Other);
        Assert.True(reply.Status == 404, $"{name} returned {reply.Status} {reply.Error}");
        Assert.Equal("notFound", reply.Error!.Code);
    }

    private sealed record OwnedState(Guid ProjectId, Guid MissionConversation, Guid Turn, Guid TurnAttempt);

    private static async Task<OwnedState> OwnedStateAsync(ConversationHostInstance host)
    {
        var projectId = Guid.NewGuid();
        var conversation = await host.CreateMissionConversationAsync(projectId: projectId);
        var turn = await host.SubmitTurnAsync(conversation, "hello");
        return new OwnedState(projectId, conversation, turn.TurnId, turn.TurnAttemptId);
    }
}
