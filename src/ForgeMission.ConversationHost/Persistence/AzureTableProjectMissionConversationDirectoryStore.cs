using System.Text.Json;
using Azure.Data.Tables;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

public sealed class AzureTableProjectMissionConversationDirectoryStore(TableServiceClient tables, ConversationStorageOptions options)
    : IProjectMissionConversationDirectoryStore
{
    private readonly TableClient table = tables.GetTableClient(options.EventTableName);

    public Task UpsertAsync(string tenantId, MissionConversationSummary summary, CancellationToken ct) =>
        table.UpsertEntityAsync(new TableEntity(Partition(tenantId, summary.ProjectId), Row(summary.ConversationId))
        {
            ["SummaryJson"] = JsonSerializer.Serialize(summary, ConversationContractsJsonContext.Default.MissionConversationSummary),
        }, TableUpdateMode.Replace, ct);

    public async Task<Guid[]> ReadProjectIdsAsync(Guid memberId, CancellationToken ct)
    {
        var prefix = PartitionPrefix(ConversationAddress.MemberTenant(memberId));
        // ';' is the lexical successor of the prefix's final ':'.
        var upperBound = $"{prefix[..^1]};";
        var filter = TableClient.CreateQueryFilter($"PartitionKey ge {prefix} and PartitionKey lt {upperBound}");

        var projects = new SortedSet<Guid>();
        await foreach (var entity in table.QueryAsync<TableEntity>(filter, select: ["PartitionKey"], cancellationToken: ct))
        {
            if (Guid.TryParseExact(entity.PartitionKey.AsSpan(prefix.Length), "N", out var projectId))
                projects.Add(projectId);
        }
        return [.. projects];
    }

    public async Task<MissionConversationSummary[]> ReadAsync(string tenantId, Guid projectId, CancellationToken ct)
    {
        var values = new List<MissionConversationSummary>();
        await foreach (var entity in table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {Partition(tenantId, projectId)}"), cancellationToken: ct))
        {
            var value = JsonSerializer.Deserialize(entity.GetString("SummaryJson"), ConversationContractsJsonContext.Default.MissionConversationSummary);
            if (value is not null) values.Add(value);
        }
        return [.. values.OrderByDescending(value => value.UpdatedAtUtc)];
    }

    public async Task RemoveAsync(string tenantId, Guid projectId, Guid conversationId, CancellationToken ct) =>
        await table.DeleteEntityAsync(Partition(tenantId, projectId), Row(conversationId), cancellationToken: ct);

    private static string Partition(string tenantId, Guid projectId) => $"{PartitionPrefix(tenantId)}{projectId:N}";
    private static string PartitionPrefix(string tenantId) => $"5-mission-directory:{tenantId}:";
    private static string Row(Guid conversationId) => $"0-{conversationId:N}";
}
