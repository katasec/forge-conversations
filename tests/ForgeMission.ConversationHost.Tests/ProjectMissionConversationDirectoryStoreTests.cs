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
        var metadataOnlyProject = Guid.NewGuid();
        var launch = TestLaunches.Launch(MissionHandsProfile.NoHands);

        await directory.UpsertAsync(ConversationAddress.MemberTenant(member), Summary(sharedProject, launch), default);
        await directory.UpsertAsync(ConversationAddress.MemberTenant(member), Summary(sharedProject, launch), default);
        await directory.UpsertAsync(ConversationAddress.MemberTenant(otherMember), Summary(sharedProject, launch), default);
        await directory.UpsertAsync(ConversationAddress.MemberTenant(otherMember), Summary(otherProject, launch), default);
        await directory.SeedProjectNameAsync(ConversationAddress.MemberTenant(member), sharedProject, "First", default);
        await directory.SeedProjectNameAsync(ConversationAddress.MemberTenant(member), sharedProject, "Other checkout", default);
        await directory.SeedProjectNameAsync(ConversationAddress.MemberTenant(otherMember), sharedProject, "Second", default);
        await directory.SeedProjectNameAsync(ConversationAddress.MemberTenant(member), metadataOnlyProject, "Without runs", default);

        var legacyRun = Summary(legacyProject, launch);
        var table = tableService.GetTableClient(options.EventTableName);
        await table.AddEntityAsync(new TableEntity($"5-mission-directory:{member:N}:{legacyProject:N}", $"0-{legacyRun.ConversationId:N}")
        {
            ["SummaryJson"] = JsonSerializer.Serialize(legacyRun, ConversationContractsJsonContext.Default.MissionConversationSummary),
        });

        Assert.Equal([legacyProject, sharedProject], await directory.ReadProjectIdsAsync(member, default));
        Assert.Equal([sharedProject, otherProject], await directory.ReadProjectIdsAsync(otherMember, default));
        Assert.Empty(await directory.ReadProjectIdsAsync(Guid.NewGuid(), default));
        Assert.Equal([new MissionProjectSummary(legacyProject, null), new(sharedProject, "First")],
            await directory.ReadProjectSummariesAsync(member, default));
        Assert.Equal([new MissionProjectSummary(sharedProject, "Second"), new(otherProject, null)],
            await directory.ReadProjectSummariesAsync(otherMember, default));
        Assert.Equal(new MissionProjectSummary(sharedProject, "First"), await directory.ReadProjectNameAsync(member, sharedProject, default));
        Assert.Equal(new MissionProjectSummary(otherProject, null), await directory.ReadProjectNameAsync(member, otherProject, default));
        Assert.Equal(new MissionProjectRenameResult(MissionProjectRenameOutcome.NotFound), await directory.RenameProjectAsync(
            ConversationAddress.MemberTenant(member), new(metadataOnlyProject, Guid.NewGuid(), "Rename without runs"), default));
    }

    [Fact]
    public async Task Rename_ReplaysTheOriginalNameWithoutRevertingANewerRename()
    {
        var tables = new TableServiceClient(fixture.ConnectionString);
        var options = new ConversationStorageOptions();
        var directory = new AzureTableProjectMissionConversationDirectoryStore(tables, options);
        var member = Guid.NewGuid();
        var tenant = ConversationAddress.MemberTenant(member);
        var project = Guid.NewGuid();
        var run = Summary(project, TestLaunches.Launch(MissionHandsProfile.NoHands));
        await directory.UpsertAsync(tenant, run, default);
        var first = new RenameMissionProjectRequest(project, Guid.NewGuid(), "First rename");
        var later = new RenameMissionProjectRequest(project, Guid.NewGuid(), "Later rename");

        Assert.Equal(new MissionProjectRenameResult(MissionProjectRenameOutcome.Renamed, first.Name),
            await directory.RenameProjectAsync(tenant, first, default));
        Assert.Equal(new MissionProjectRenameResult(MissionProjectRenameOutcome.Renamed, later.Name),
            await directory.RenameProjectAsync(tenant, later, default));
        Assert.Equal(new MissionProjectRenameResult(MissionProjectRenameOutcome.Renamed, first.Name),
            await directory.RenameProjectAsync(tenant, first, default));
        Assert.Equal(new MissionProjectRenameResult(MissionProjectRenameOutcome.Conflict),
            await directory.RenameProjectAsync(tenant, first with { Name = "Different replay" }, default));

        await directory.SeedProjectNameAsync(tenant, project, "Older checkout", default);
        Assert.Equal(new MissionProjectSummary(project, later.Name), await directory.ReadProjectNameAsync(member, project, default));
        Assert.Equal(run.ConversationId, Assert.Single(await directory.ReadAsync(tenant, project, default)).ConversationId);
        Assert.Equal([new MissionProjectSummary(project, later.Name)], await directory.ReadProjectSummariesAsync(member, default));

        var partition = $"5-mission-directory:{tenant}:{project:N}";
        var table = tables.GetTableClient(options.EventTableName);
        var legacyRead = table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {partition}"));
        var rollbackRunIds = new List<Guid>();
        await foreach (var row in legacyRead)
        {
            var summary = JsonSerializer.Deserialize(row.GetString("SummaryJson"), ConversationContractsJsonContext.Default.MissionConversationSummary);
            if (summary is not null) rollbackRunIds.Add(summary.ConversationId);
        }
        Assert.Equal([run.ConversationId], rollbackRunIds);

        await directory.RemoveAsync(tenant, project, run.ConversationId, default);
        Assert.Equal(new MissionProjectRenameResult(MissionProjectRenameOutcome.Renamed, first.Name),
            await directory.RenameProjectAsync(tenant, first, default));
        Assert.Equal(new MissionProjectRenameResult(MissionProjectRenameOutcome.Conflict),
            await directory.RenameProjectAsync(tenant, first with { Name = "Different replay" }, default));
        Assert.Equal(new MissionProjectRenameResult(MissionProjectRenameOutcome.NotFound),
            await directory.RenameProjectAsync(tenant, new(project, Guid.NewGuid(), "New command without runs"), default));
        Assert.Equal(new MissionProjectSummary(project, later.Name), await directory.ReadProjectNameAsync(member, project, default));
        Assert.Empty(await directory.ReadProjectIdsAsync(member, default));
        Assert.Empty(await directory.ReadProjectSummariesAsync(member, default));
    }

    private static MissionConversationSummary Summary(Guid projectId, DurableMissionLaunch launch) =>
        new(Guid.NewGuid(), projectId, launch, ConversationRunStatus.Completed, 0, DateTimeOffset.UnixEpoch);
}
