using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Starts a run the <c>forge run</c> way, for tests that need an active run as setup: the member
/// creates a Mission Conversation pinned to a launch, then submits one text turn. The run id is the
/// turn attempt id, and the turn's StartMission command id is the submitted command id.
/// </summary>
public static class TestRuns
{
    /// <summary>The member's address of a new Mission Conversation, its id derived from a fresh
    /// create command id exactly as <c>CreateMissionConversation</c> derives it.</summary>
    public static ConversationAddress NewAddress(Guid? member = null) =>
        ConversationAddress.ForMember(member ?? TestMembers.Owner, ConversationDeterministicIds.MissionConversation(Guid.NewGuid()));

    /// <summary>Creates the Mission Conversation at <paramref name="grain"/> pinned to
    /// <paramref name="launch"/> (a no-hands test launch by default).</summary>
    public static async Task CreateAsync(IConversationGrain grain, DurableMissionLaunch? launch = null, Guid? projectId = null)
    {
        var created = await grain.AcceptMissionConversationCreateAsync(new MissionConversationCreateInput(Guid.NewGuid(),
            projectId ?? Guid.NewGuid(), JsonSerializer.Serialize(launch ?? TestLaunches.LocalLaunch(),
                ConversationContractsJsonContext.Default.DurableMissionLaunch)));
        Assert.Equal(ConversationCommandOutcome.Accepted, created.Outcome);
    }

    /// <summary>Submits one text turn to an existing Mission Conversation, its text body committed
    /// first as the edge does, and returns the outcome.</summary>
    public static async Task<ConversationCommandOutcomeResult> SubmitTurnAsync(this AzuriteFixture fixture, IConversationGrain grain,
        ConversationAddress address, Guid commandId, string text = "goal")
    {
        var body = await fixture.BodyAsync(address, text, commandId);
        return await grain.StartLocalMissionTurnAsync(new MissionConversationTurnInput(commandId, ConversationBodyJson.Serialize(body)));
    }

    /// <summary>Creates a Mission Conversation at <paramref name="address"/> and submits one text
    /// turn; returns its acceptance (<c>RunId</c> is the turn attempt id).</summary>
    public static async Task<ConversationCommandAcceptance> StartRunAsync(this AzuriteFixture fixture, IConversationGrain grain,
        ConversationAddress address, string text = "goal", DurableMissionLaunch? launch = null, Guid? commandId = null)
    {
        await CreateAsync(grain, launch);
        var command = commandId ?? Guid.NewGuid();
        var result = await fixture.SubmitTurnAsync(grain, address, command, text);
        Assert.Equal(ConversationCommandOutcome.Accepted, result.Outcome);
        Assert.Equal(ConversationDeterministicIds.MissionTurnAttempt(command), result.Acceptance!.RunId);
        return result.Acceptance;
    }

    /// <summary>The <see cref="StartRunAsync"/> of <paramref name="host"/>'s grain at <paramref name="address"/>.</summary>
    public static Task<ConversationCommandAcceptance> StartRunAsync(this AzuriteFixture fixture, ConversationHostInstance host,
        ConversationAddress address, string text = "goal", DurableMissionLaunch? launch = null, Guid? commandId = null) =>
        fixture.StartRunAsync(host.GetConversationGrain(address), address, text, launch, commandId);

    /// <summary>Over the bus, as the edge sends them: <paramref name="member"/> creates a Mission
    /// Conversation (a no-hands test launch by default) and submits one text turn. Returns the
    /// turn's acceptance; its <c>TurnAttemptId</c> is the run id.</summary>
    public static async Task<StartLocalMissionTurnResponse> StartRunAsync(this ConversationHostInstance host, string text = "goal",
        Guid? member = null, DurableMissionLaunch? launch = null, Guid? commandId = null)
    {
        var conversationId = await host.CreateMissionConversationAsync(member, launch);
        return await host.SubmitTurnAsync(conversationId, text, member, commandId);
    }

    /// <summary>Creates a Mission Conversation over the bus and returns its id.</summary>
    public static async Task<Guid> CreateMissionConversationAsync(this ConversationHostInstance host, Guid? member = null,
        DurableMissionLaunch? launch = null, Guid? projectId = null)
    {
        var createCommandId = Guid.NewGuid();
        var created = await new InMemoryIngress(host).SendAsync(ConversationMessageNames.CreateMissionConversation,
            new CreateMissionConversationRequest(projectId ?? Guid.NewGuid(), createCommandId, launch ?? TestLaunches.LocalLaunch()),
            ConversationContractsJsonContext.Default.CreateMissionConversationRequest, member);
        Assert.Equal(201, created.Status);
        var conversationId = InMemoryIngress.Body(created, ConversationContractsJsonContext.Default.CreateMissionConversationResponse).ConversationId;
        Assert.Equal(ConversationDeterministicIds.MissionConversation(createCommandId), conversationId);
        return conversationId;
    }

    public static async Task AppendFactAsync(this ConversationHostInstance host, Guid conversationId, Guid runId, int ordinal,
        LocalRunFact fact, Guid? member = null)
    {
        var request = new AppendLocalRunFactRequest(conversationId, runId, ordinal, fact);
        var reply = await new InMemoryIngress(host).SendAsync(ConversationMessageNames.AppendLocalRunFact,
            request, ConversationContractsJsonContext.Default.AppendLocalRunFactRequest, member);
        Assert.True(reply.Status == 200, $"Append returned {reply.Status} {reply.Error}");
    }

    /// <summary>Submits one text turn over the bus and asserts it was accepted.</summary>
    public static async Task<StartLocalMissionTurnResponse> SubmitTurnAsync(this ConversationHostInstance host, Guid conversationId,
        string text = "goal", Guid? member = null, Guid? commandId = null)
    {
        var command = commandId ?? Guid.NewGuid();
        var reply = await new InMemoryIngress(host).SendAsync(ConversationMessageNames.StartLocalMissionTurn,
            new SubmitMissionTurnRequest(conversationId, command, text), ConversationContractsJsonContext.Default.SubmitMissionTurnRequest, member);
        Assert.Equal(202, reply.Status);
        var accepted = InMemoryIngress.Body(reply, ConversationContractsJsonContext.Default.StartLocalMissionTurnResponse);
        Assert.Equal(ConversationDeterministicIds.MissionTurnAttempt(command), accepted.TurnAttemptId);
        return accepted;
    }
}
