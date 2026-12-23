using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using ForgeMission.ConversationHost.Api;
using ForgeMission.Conversations.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace ForgeMission.ConversationHost.Tests;

[Collection("Azurite")]
public sealed class ConversationReadAuthTests(AzuriteFixture fixture)
{
    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.Default;

    [Theory]
    [InlineData("ConversationReadAuth:Audience", null)]
    [InlineData("ConversationReadAuth:ViewerPrincipalId", "not-a-guid")]
    public void Registration_RejectsMissingOrInvalidSettings(string setting, string? value)
    {
        var settings = TestConversationReadAuth.Settings();
        settings[setting] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var failure = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddConversationReadAuth(configuration));

        Assert.Contains(setting, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemberHeaderWithoutToken_IsUnauthorizedAndHealthIsReachable()
    {
        await using var host = await fixture.StartHostAsync();
        using var client = TestMembers.Client(host);
        client.DefaultRequestHeaders.Authorization = null;
        var id = Guid.NewGuid();
        string[] reads =
        [
            "/mission-projects",
            "/mission-project-summaries",
            $"/mission-projects/{id}/name",
            $"/mission-conversations/{id}",
            $"/conversations/{id}",
            $"/conversations/{id}/events",
        ];

        foreach (var read in reads)
        {
            using var response = await client.GetAsync(read);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        }

        await AssertStatusAsync(HttpStatusCode.OK, client.GetAsync("/health"));
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("expiry")]
    public async Task Projects_RejectsInvalidServiceTokens(string invalidClaim)
    {
        await using var host = await fixture.StartHostAsync();
        using var client = TestMembers.Client(host, caller: TestConversationReadAuth.Viewer);
        var viewer = TestConversationReadAuth.Viewer;
        var token = invalidClaim switch
        {
            "signature" => TestConversationReadAuth.Token(viewer,
                signingKey: new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32))),
            "issuer" => TestConversationReadAuth.Token(viewer, issuer: "https://example.invalid/v2.0"),
            "audience" => TestConversationReadAuth.Token(viewer, audience: Guid.NewGuid().ToString("D")),
            "expiry" => TestConversationReadAuth.Token(viewer, expires: DateTime.UtcNow.AddMinutes(-30)),
            _ => throw new ArgumentOutOfRangeException(nameof(invalidClaim)),
        };
        TestConversationReadAuth.Authorize(client, token);

        await AssertStatusAsync(HttpStatusCode.Unauthorized, client.GetAsync("/mission-projects"));
    }

    [Fact]
    public async Task DataRoutes_RejectOtherPrincipalsAndDelegatedTokensBeforeMemberValidation()
    {
        await using var host = await fixture.StartHostAsync();
        using var viewer = WithoutMember(host, TestConversationReadAuth.Viewer);
        using var api = WithoutMember(host, TestConversationReadAuth.Api);
        using var runner = WithoutMember(host, TestConversationReadAuth.Runner);
        using var unknown = WithoutMember(host, Guid.NewGuid());
        var id = Guid.NewGuid();

        await AssertStatusAsync(HttpStatusCode.Forbidden, api.GetAsync("/mission-projects"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, api.GetAsync("/mission-project-summaries"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, runner.GetAsync($"/mission-projects/{id}/name"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, unknown.GetAsync("/mission-projects"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, runner.GetAsync($"/mission-conversations/{id}"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, runner.GetAsync($"/conversations/{id}"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, runner.GetAsync($"/conversations/{id}/events"));

        TestConversationReadAuth.Authorize(viewer, TestConversationReadAuth.Token(TestConversationReadAuth.Viewer, kind: "user"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, viewer.GetAsync("/mission-projects"));
    }

    [Fact]
    public async Task RetiredReads_HaveNoRouteForPreviousCallersOrAnonymousRequests()
    {
        await using var host = await fixture.StartHostAsync();
        var id = Guid.NewGuid();
        using var runner = TestMembers.Client(host, caller: TestConversationReadAuth.Runner);
        using var api = TestMembers.Client(host, caller: TestConversationReadAuth.Api);

        await AssertStatusAsync(HttpStatusCode.NotFound, runner.GetAsync(ConversationBodies.Route(id, id)));
        await AssertStatusAsync(HttpStatusCode.NotFound, runner.GetAsync($"/conversations/{id}/contents/{id}"));
        await AssertStatusAsync(HttpStatusCode.NotFound, api.PostAsJsonAsync("/mission-hands/work",
            new GetMissionHandsWorkRequest(id, id, id), Json.GetMissionHandsWorkRequest));

        runner.DefaultRequestHeaders.Authorization = null;
        api.DefaultRequestHeaders.Authorization = null;
        await AssertStatusAsync(HttpStatusCode.NotFound, runner.GetAsync(ConversationBodies.Route(id, id)));
        await AssertStatusAsync(HttpStatusCode.NotFound, runner.GetAsync($"/conversations/{id}/contents/{id}"));
        await AssertStatusAsync(HttpStatusCode.NotFound, api.PostAsJsonAsync("/mission-hands/work",
            new GetMissionHandsWorkRequest(id, id, id), Json.GetMissionHandsWorkRequest));
    }

    [Fact]
    public async Task Viewer_ListsItsMembersProjectsAndRunsAndStreamsOnlyItsOwnConversation()
    {
        await using var host = await fixture.StartHostAsync();
        var member = Guid.NewGuid();
        var otherMember = Guid.NewGuid();
        var sharedProject = Guid.NewGuid();
        var ownProject = Guid.NewGuid();
        var otherProject = Guid.NewGuid();
        var ownRun = await host.CreateMissionConversationAsync(member: member, projectId: sharedProject);
        var otherRun = await host.CreateMissionConversationAsync(member: otherMember, projectId: sharedProject);
        await host.CreateMissionConversationAsync(member: member, projectId: ownProject);
        await host.CreateMissionConversationAsync(member: otherMember, projectId: otherProject);
        await host.MissionConversationDirectory.SeedProjectNameAsync(member.ToString("N"), ownProject, "Owner-only project", default);
        await host.MissionConversationDirectory.SeedProjectNameAsync(otherMember.ToString("N"), otherProject, "Other project", default);
        await host.SubmitTurnAsync(ownRun, "member-only goal", member);

        using var ownViewer = TestMembers.Client(host, member, TestConversationReadAuth.Viewer);
        using var otherViewer = TestMembers.Client(host, otherMember, TestConversationReadAuth.Viewer);
        Assert.Equal(new[] { sharedProject, ownProject }.Order(),
            (await ownViewer.GetFromJsonAsync("/mission-projects", Json.GuidArray))!);
        Assert.Equal(new[] { sharedProject, otherProject }.Order(),
            (await otherViewer.GetFromJsonAsync("/mission-projects", Json.GuidArray))!);
        var ownProjects = (await ownViewer.GetFromJsonAsync("/mission-project-summaries", Json.MissionProjectSummaryArray))!;
        Assert.Equal(new MissionProjectSummary[] { new(sharedProject, null), new(ownProject, "Owner-only project") }.OrderBy(p => p.ProjectId),
            ownProjects);
        var otherProjects = (await otherViewer.GetFromJsonAsync("/mission-project-summaries", Json.MissionProjectSummaryArray))!;
        Assert.Equal(new MissionProjectSummary[] { new(sharedProject, null), new(otherProject, "Other project") }.OrderBy(p => p.ProjectId),
            otherProjects);
        Assert.Equal(new MissionProjectSummary(ownProject, "Owner-only project"),
            await ownViewer.GetFromJsonAsync($"/mission-projects/{ownProject}/name", Json.MissionProjectSummary));
        Assert.Equal(new MissionProjectSummary(ownProject, null),
            await otherViewer.GetFromJsonAsync($"/mission-projects/{ownProject}/name", Json.MissionProjectSummary));
        await AssertStatusAsync(HttpStatusCode.BadRequest, ownViewer.GetAsync("/mission-projects/not-a-guid/name"));
        var route = $"/mission-conversations/{sharedProject}";
        Assert.Equal(ownRun, Assert.Single((await ownViewer.GetFromJsonAsync(route, Json.ListMissionConversationsResponse))!.Conversations).ConversationId);
        Assert.Equal(otherRun, Assert.Single((await otherViewer.GetFromJsonAsync(route, Json.ListMissionConversationsResponse))!.Conversations).ConversationId);

        Assert.Equal(ownRun, (await ownViewer.GetFromJsonAsync($"/conversations/{ownRun}", Json.GetConversationResponse))!.Snapshot.ConversationId);
        await AssertStatusAsync(HttpStatusCode.NotFound, otherViewer.GetAsync($"/conversations/{ownRun}"));
        await AssertStatusAsync(HttpStatusCode.NotFound, otherViewer.GetAsync($"/conversations/{ownRun}/events"));
        var @event = await ReadFirstEventAsync(ownViewer, ownRun);
        Assert.Equal(ownRun, @event.ConversationId);
        Assert.Equal(ConversationEventKind.UserMessage, @event.Kind);
        Assert.Equal("member-only goal", @event.Text);
    }

    private static HttpClient WithoutMember(ConversationHostInstance host, Guid caller)
    {
        var client = TestMembers.Client(host, caller: caller);
        client.DefaultRequestHeaders.Remove(ConversationMemberHeader.Name);
        return client;
    }

    private static async Task AssertStatusAsync(HttpStatusCode expected, Task<HttpResponseMessage> request)
    {
        using var response = await request;
        Assert.Equal(expected, response.StatusCode);
    }

    private static async Task<ConversationEvent> ReadFirstEventAsync(HttpClient client, Guid conversation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/conversations/{conversation}/events");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream);
        Assert.Equal("event: conversation-event", await reader.ReadLineAsync(timeout.Token));
        Assert.Equal("id: 1", await reader.ReadLineAsync(timeout.Token));
        var payload = await reader.ReadLineAsync(timeout.Token);
        Assert.NotNull(payload);
        Assert.StartsWith("data: ", payload);
        return JsonSerializer.Deserialize(payload.AsSpan("data: ".Length), Json.ConversationEvent)!;
    }
}
