using System.Net;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

public sealed class AzureTableProjectMissionConversationDirectoryStore(TableServiceClient tables, ConversationStorageOptions options)
    : IProjectMissionConversationDirectoryStore
{
    private const string RunRowPrefix = "0-";
    private const string RunRowUpperBound = "0.";
    private const string ProjectRow = "1-project";
    private const string SummaryProperty = "SummaryJson";
    private const string NameProperty = "Name";

    private readonly TableClient table = tables.GetTableClient(options.EventTableName);

    public Task UpsertAsync(string tenantId, MissionConversationSummary summary, CancellationToken ct) =>
        table.UpsertEntityAsync(new TableEntity(Partition(tenantId, summary.ProjectId), Row(summary.ConversationId))
        {
            [SummaryProperty] = JsonSerializer.Serialize(summary, ConversationContractsJsonContext.Default.MissionConversationSummary),
        }, TableUpdateMode.Replace, ct);

    public async Task SeedProjectNameAsync(string tenantId, Guid projectId, string name, CancellationToken ct)
    {
        try
        {
            await table.AddEntityAsync(NameEntity(Partition(tenantId, projectId), ProjectRow, name), ct);
        }
        catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.Conflict && ex.ErrorCode == "EntityAlreadyExists")
        {
            // The first seed or an explicit rename already established the name.
        }
    }

    public async Task<MissionProjectRenameResult> RenameProjectAsync(
        string tenantId, RenameMissionProjectRequest request, CancellationToken ct)
    {
        var partition = Partition(tenantId, request.ProjectId);
        var receiptRow = $"2-rename-{request.CommandId:N}";
        if (!await HasRunsAsync(partition, ct))
            return await ReadRenameReceiptAsync(partition, receiptRow, request.Name, ct)
                ?? new(MissionProjectRenameOutcome.NotFound);

        try
        {
            await table.SubmitTransactionAsync(
                [
                    new(TableTransactionActionType.Add, NameEntity(partition, receiptRow, request.Name)),
                    new(TableTransactionActionType.UpsertReplace, NameEntity(partition, ProjectRow, request.Name)),
                ], ct);
            return new(MissionProjectRenameOutcome.Renamed, request.Name);
        }
        catch (TableTransactionFailedException ex) when (ex.Status == (int)HttpStatusCode.Conflict && ex.FailedTransactionActionIndex == 0)
        {
            var replay = await ReadRenameReceiptAsync(partition, receiptRow, request.Name, ct);
            if (replay is null)
                throw;
            return replay;
        }
    }

    public async Task<Guid[]> ReadProjectIdsAsync(Guid memberId, CancellationToken ct) =>
        [.. (await ReadProjectSummariesAsync(memberId, ct)).Select(project => project.ProjectId)];

    public async Task<MissionProjectSummary[]> ReadProjectSummariesAsync(Guid memberId, CancellationToken ct)
    {
        var prefix = PartitionPrefix(ConversationAddress.MemberTenant(memberId));
        // ';' is the lexical successor of the prefix's final ':'.
        var upperBound = $"{prefix[..^1]};";
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey ge {prefix} and PartitionKey lt {upperBound} and ((RowKey ge {RunRowPrefix} and RowKey lt {RunRowUpperBound}) or RowKey eq {ProjectRow})");

        var projects = new SortedSet<Guid>();
        var names = new Dictionary<Guid, string?>();
        await foreach (var entity in table.QueryAsync<TableEntity>(filter, select: ["PartitionKey", "RowKey", NameProperty], cancellationToken: ct))
        {
            if (!Guid.TryParseExact(entity.PartitionKey.AsSpan(prefix.Length), "N", out var projectId))
                continue;

            if (entity.RowKey == ProjectRow)
                names[projectId] = entity.GetString(NameProperty);
            else
                projects.Add(projectId);
        }

        return [.. projects.Select(projectId => new MissionProjectSummary(projectId, names.GetValueOrDefault(projectId)))];
    }

    public async Task<MissionProjectSummary> ReadProjectNameAsync(Guid memberId, Guid projectId, CancellationToken ct)
    {
        var entity = await table.GetEntityIfExistsAsync<TableEntity>(
            Partition(ConversationAddress.MemberTenant(memberId), projectId), ProjectRow, select: [NameProperty], cancellationToken: ct);
        return new(projectId, entity.HasValue ? entity.Value!.GetString(NameProperty) : null);
    }

    public async Task<MissionConversationSummary[]> ReadAsync(string tenantId, Guid projectId, CancellationToken ct)
    {
        var values = new List<MissionConversationSummary>();
        await foreach (var entity in table.QueryAsync<TableEntity>(RunFilter(Partition(tenantId, projectId)), cancellationToken: ct))
        {
            var value = JsonSerializer.Deserialize(entity.GetString(SummaryProperty), ConversationContractsJsonContext.Default.MissionConversationSummary);
            if (value is not null) values.Add(value);
        }
        return [.. values.OrderByDescending(value => value.UpdatedAtUtc)];
    }

    public async Task RemoveAsync(string tenantId, Guid projectId, Guid conversationId, CancellationToken ct) =>
        await table.DeleteEntityAsync(Partition(tenantId, projectId), Row(conversationId), cancellationToken: ct);

    private async Task<MissionProjectRenameResult?> ReadRenameReceiptAsync(string partition, string receiptRow, string name, CancellationToken ct)
    {
        var receipt = await table.GetEntityIfExistsAsync<TableEntity>(partition, receiptRow, select: [NameProperty], cancellationToken: ct);
        if (!receipt.HasValue) return null;

        var acceptedName = receipt.Value!.GetString(NameProperty);
        return string.Equals(acceptedName, name, StringComparison.Ordinal)
            ? new(MissionProjectRenameOutcome.Renamed, acceptedName)
            : new(MissionProjectRenameOutcome.Conflict);
    }

    private async Task<bool> HasRunsAsync(string partition, CancellationToken ct)
    {
        await foreach (var _ in table.QueryAsync<TableEntity>(RunFilter(partition), maxPerPage: 1, select: ["RowKey"], cancellationToken: ct))
            return true;
        return false;
    }

    private static string RunFilter(string partition) =>
        TableClient.CreateQueryFilter($"PartitionKey eq {partition} and RowKey ge {RunRowPrefix} and RowKey lt {RunRowUpperBound}");

    private static TableEntity NameEntity(string partition, string row, string name) => new(partition, row)
    {
        [NameProperty] = name,
        // Hosts without the run filter deserialize every row and skip JSON null on rollback.
        [SummaryProperty] = "null",
    };

    private static string Partition(string tenantId, Guid projectId) => $"{PartitionPrefix(tenantId)}{projectId:N}";
    private static string PartitionPrefix(string tenantId) => $"5-mission-directory:{tenantId}:";
    private static string Row(Guid conversationId) => $"{RunRowPrefix}{conversationId:N}";
}
