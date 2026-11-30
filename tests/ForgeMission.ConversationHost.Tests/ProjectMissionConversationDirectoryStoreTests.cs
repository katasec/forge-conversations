using System.Text.Json;
using Azure.Data.Tables;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

[Collection("Azurite")]
public sealed class ProjectMissionConversationDirectoryStoreTests(AzuriteFixture fixture)
{
    [Fact]
    public async Task ReadProjectIds_ReturnsDistinctSortedProjectsFromTheMembersDirectory()
    {
        var tableService = new TableServiceClient(fixture.ConnectionString);
        var options = new ConversationStorageOptions();
        var directory = new AzureTableProjectMissionConversationDirectoryStore(tableService, options);
        var member = Guid.NewGuid();
        var otherMember = Guid.NewGuid();
        var legacyProject = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var sharedProject = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var otherProject = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var launch = TestLaunches.Launch(MissionHandsProfile.NoHands);

        await directory.UpsertAsync(ConversationAddress.MemberTenant(member), Summary(sharedProject, launch), default);
        await directory.UpsertAsync(ConversationAddress.MemberTenant(member), Summary(sharedProject, launch), default);
        await directory.UpsertAsync(ConversationAddress.MemberTenant(otherMember), Summary(sharedProject, launch), default);
        await directory.UpsertAsync(ConversationAddress.MemberTenant(otherMember), Summary(otherProject, launch), default);

        var legacyRun = Summary(legacyProject, launch);
        var table = tableService.GetTableClient(options.EventTableName);
        await table.AddEntityAsync(new TableEntity($"5-mission-directory:{member:N}:{legacyProject:N}", $"0-{legacyRun.ConversationId:N}")
        {
            ["SummaryJson"] = JsonSerializer.Serialize(legacyRun, ConversationContractsJsonContext.Default.MissionConversationSummary),
        });

        Assert.Equal([legacyProject, sharedProject], await directory.ReadProjectIdsAsync(member, default));
        Assert.Equal([sharedProject, otherProject], await directory.ReadProjectIdsAsync(otherMember, default));
        Assert.Empty(await directory.ReadProjectIdsAsync(Guid.NewGuid(), default));
    }

    private static MissionConversationSummary Summary(Guid projectId, DurableMissionLaunch launch) =>
        new(Guid.NewGuid(), projectId, launch, ConversationRunStatus.Completed, 0, DateTimeOffset.UnixEpoch);
}
