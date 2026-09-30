using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Azure;

namespace ForgeMission.ConversationHost.Tests;

[Collection("Azurite")]
public sealed class ProjectRunHistoryTests(AzuriteFixture fixture)
{
    [Fact]
    public async Task CreateStartAndReadHistory_UsesTypedContractsAndExactEvents()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = TestMembers.Client(host);
        var projectId = Guid.NewGuid();
        var create = new CreateProjectMissionContainerRequest(projectId,
            ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "Ship the feature");

        var createResponse = await host.SendCommandAsync(ConversationMessageNames.CreateProjectMissionContainer, create, ConversationContractsJsonContext.Default.CreateProjectMissionContainerRequest);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var container = await createResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateProjectMissionContainerResponse);
        Assert.NotNull(container);

        var commandId = Guid.NewGuid();
        var start = new StartProjectMissionRunRequest(container!.ContainerId, commandId, ProjectMissionNames.Janus, "Implement the history view");
        var startResponse = await host.SendCommandAsync(ConversationMessageNames.StartProjectMissionRun, start, ConversationContractsJsonContext.Default.StartProjectMissionRunRequest);
        Assert.Equal(HttpStatusCode.Accepted, startResponse.StatusCode);
        var accepted = await startResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartProjectMissionRunResponse);
        Assert.NotNull(accepted);

        var pageResponse = await client.GetAsync($"/conversations/{container.ContainerId}/runs");
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        var page = await pageResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.ProjectRunPage);
        Assert.NotNull(page);
        Assert.False(page!.Synchronizing);
        var summary = Assert.Single(page.Runs);
        Assert.Equal(accepted!.RunId, summary.RunId);
        Assert.Equal(commandId, summary.CommandId);
        Assert.Equal(ProjectMissionNames.Janus, summary.Mission);
        Assert.Equal("Implement the history view", summary.Title);

        var detailResponse = await client.GetAsync($"/conversations/{container.ContainerId}/runs/{accepted.RunId}");
        var detail = await detailResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.ProjectRunDetail);
        Assert.Equal(start.Input, detail!.Input);

        var traceResponse = await client.GetAsync($"/conversations/{container.ContainerId}/runs/{accepted.RunId}/events?after=0");
        var trace = await traceResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.ProjectRunEventPage);
        Assert.Equal(2, trace!.Events.Length);
        Assert.All(trace.Events, item => Assert.Equal(accepted.RunId, item.RunId));

        var receiptResponse = await client.GetAsync($"/conversations/{container.ContainerId}/project-commands/{commandId}");
        var receipt = await receiptResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.ProjectCommandReceipt);
        Assert.Equal(start.Input, receipt!.Input);
        Assert.Equal(create.ProjectGoal, receipt.ProjectGoal);
    }

    [Fact]
    public async Task StartRejectsUnknownMissionWithTypedErrorWithoutAppending()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = TestMembers.Client(host);
        var projectId = Guid.NewGuid();
        var create = new CreateProjectMissionContainerRequest(projectId,
            ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "Goal");
        var createResponse = await host.SendCommandAsync(ConversationMessageNames.CreateProjectMissionContainer, create, ConversationContractsJsonContext.Default.CreateProjectMissionContainerRequest);
        var container = await createResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateProjectMissionContainerResponse);

        var response = await host.SendCommandAsync(ConversationMessageNames.StartProjectMissionRun, new StartProjectMissionRunRequest(container!.ContainerId, Guid.NewGuid(), "Other", "input"), ConversationContractsJsonContext.Default.StartProjectMissionRunRequest);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.ConversationApiError);
        Assert.Equal("unknownMission", error!.Code);
        Assert.Empty((await host.GetConversationGrain(TestMembers.Address(container.ContainerId)).ReadAfterAsync(0)).EventJson);
    }

    [Fact]
    public async Task HistoryAdvance_IsBoundedAndResumesAcrossCalls()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = TestMembers.Client(host);
        var projectId = Guid.NewGuid();
        var create = new CreateProjectMissionContainerRequest(projectId,
            ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "Goal");
        var createResponse = await host.SendCommandAsync(ConversationMessageNames.CreateProjectMissionContainer, create, ConversationContractsJsonContext.Default.CreateProjectMissionContainerRequest);
        var container = await createResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateProjectMissionContainerResponse);
        var address = TestMembers.Address(container!.ContainerId);
        var grain = host.GetConversationGrain(address);

        for (var i = 0; i < 11; i++)
        {
            var commandId = Guid.NewGuid();
            var response = await host.SendCommandAsync(ConversationMessageNames.StartProjectMissionRun, new StartProjectMissionRunRequest(container.ContainerId, commandId, ProjectMissionNames.Naive, $"task {i}"), ConversationContractsJsonContext.Default.StartProjectMissionRunRequest);
            var accepted = await response.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.StartProjectMissionRunResponse);
            var completed = new ConversationProgress(Guid.NewGuid(), container.ContainerId, accepted!.RunId,
                ConversationEventKind.RunStatus, ConversationParticipant.Forge, null, null, null, null, null, null, null,
                ConversationRunStatus.Completed, DateTimeOffset.UtcNow);
            await grain.RecordProgressAsync(new ConversationProgressInput(JsonSerializer.Serialize(completed,
                ConversationContractsJsonContext.Default.ConversationProgress)));
        }

        var first = await client.GetFromJsonAsync($"/conversations/{container.ContainerId}/runs",
            ConversationContractsJsonContext.Default.ProjectRunPage);
        Assert.True(first!.Synchronizing);
        Assert.True(first.IndexedSequence <= 25);

        var resumed = await client.GetFromJsonAsync($"/conversations/{container.ContainerId}/runs",
            ConversationContractsJsonContext.Default.ProjectRunPage);
        Assert.False(resumed!.Synchronizing);
        Assert.Equal(11, resumed.Runs.Length);
    }

    [Fact]
    public async Task CreateRejectsANonDeterministicCommandIdBeforeAllocatingAContainer()
    {
        await using var host = await fixture.StartHostAsync();
        var projectId = Guid.NewGuid();
        var outcome = await ForgeMission.ConversationHost.Api.ConversationApiEndpoints.HandleCreateProjectMissionContainerAsync(
            TestMembers.Owner, ConversationIngressBodies.CreateProjectMissionContainer(
                new CreateProjectMissionContainerRequest(projectId, Guid.NewGuid(), "Goal"))!.Command, host.GrainFactory);

        Assert.Equal(ConversationCommandOutcome.Invalid, outcome.Outcome);
        var expectedContainer = ConversationDeterministicIds.Conversation(
            ConversationDeterministicIds.ProjectMissionContainerCreate(projectId));
        Assert.Empty((await host.GetConversationGrain(TestMembers.Address(expectedContainer)).ReadAfterAsync(0)).EventJson);
    }

    [Fact]
    public async Task GrainRejectsUnknownMissionBeforeAnyAppend()
    {
        await using var host = await fixture.StartHostAsync();
        var projectId = Guid.NewGuid();
        var createCommand = ConversationDeterministicIds.ProjectMissionContainerCreate(projectId);
        var address = TestMembers.Address(ConversationDeterministicIds.Conversation(createCommand));
        var grain = host.GetConversationGrain(address);
        await grain.AcceptProjectMissionContainerCreateAsync(
            new ConversationProjectMissionCreateInput(createCommand, projectId, await fixture.BodyJsonAsync(address, "Goal")));

        var outcome = await grain.AcceptProjectMissionRunAsync(
            new ConversationProjectMissionRunInput(Guid.NewGuid(), "Other", await fixture.BodyJsonAsync(address, "input")));

        Assert.Equal(ConversationCommandOutcome.Invalid, outcome.Outcome);
        Assert.Empty((await grain.ReadAfterAsync(0)).EventJson);
    }

    [Fact]
    public async Task StorageFailureOnProjectStartIsAbandonedForBrokerRetryWithoutAReply()
    {
        await using var host = await fixture.StartHostAsync(inner => new UnavailableReceiptLookupEventStore(inner));
        var projectId = Guid.NewGuid();
        var create = new CreateProjectMissionContainerRequest(projectId,
            ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), "Goal");
        var createResponse = await host.SendCommandAsync(ConversationMessageNames.CreateProjectMissionContainer, create,
            ConversationContractsJsonContext.Default.CreateProjectMissionContainerRequest);
        var container = await createResponse.Content.ReadFromJsonAsync(ConversationContractsJsonContext.Default.CreateProjectMissionContainerResponse);

        // The failure reaches the consumer, which abandons the message for redelivery; the edge
        // gets no reply and answers its caller 503 when its wait ends.
        var bus = new InMemoryIngress(host);
        var extraction = ConversationIngressBodies.StartProjectMissionRun(
            new StartProjectMissionRunRequest(container!.ContainerId, Guid.NewGuid(), ProjectMissionNames.Janus, "input"))!;
        foreach (var body in extraction.Bodies)
            await fixture.StoreAsync(TestMembers.Address(extraction.ConversationId), body);
        var start = InMemoryIngress.Message(BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(
                extraction.Command, ConversationContractsJsonContext.Default.StartProjectMissionRunIngress)),
            ConversationMessageNames.StartProjectMissionRun, TestMembers.Owner);

        await Assert.ThrowsAsync<RequestFailedException>(() => bus.SendRawAsync(start));
        Assert.Empty(bus.Replies.Sent);
        Assert.Empty(host.Dispatcher.Sent);
    }

    /// <summary>Table fault seam: every receipt lookup fails as an unavailable store would, while
    /// the state commit (a container create needs no lookup) still reaches the real Table.</summary>
    private sealed class UnavailableReceiptLookupEventStore(IConversationEventStore inner) : IConversationEventStore
    {
        private static RequestFailedException Failure() => new(503, "Unavailable", "ServiceUnavailable", null);
        public Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct) => Task.FromException<StoredConversationEvent?>(Failure());
        public Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct) => inner.ReadStateAsync(address, ct);
        public Task<StoredStateToken?> CommitAsync(ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
            IReadOnlyList<ConversationTransition> updates, CancellationToken ct) => inner.CommitAsync(address, expected, confirmed, updates, ct);
        public IAsyncEnumerable<ConversationEventRow> ReadAfterAsync(ConversationAddress address, long sequence, CancellationToken ct) => inner.ReadAfterAsync(address, sequence, ct);
        public Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct) => Task.FromException<ConversationEvent?>(Failure());
    }
}
