using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>The member's run directory, project display names and rename receipts.</summary>
public interface IProjectMissionConversationDirectoryStore
{
    Task UpsertAsync(string tenantId, MissionConversationSummary summary, CancellationToken ct);
    Task SeedProjectNameAsync(string tenantId, Guid projectId, string name, CancellationToken ct);
    Task<MissionProjectRenameResult> RenameProjectAsync(string tenantId, RenameMissionProjectRequest request, CancellationToken ct);
    Task<Guid[]> ReadProjectIdsAsync(Guid memberId, CancellationToken ct);
    Task<MissionProjectSummary[]> ReadProjectSummariesAsync(Guid memberId, CancellationToken ct);
    Task<MissionProjectSummary> ReadProjectNameAsync(Guid memberId, Guid projectId, CancellationToken ct);
    Task<MissionConversationSummary[]> ReadAsync(string tenantId, Guid projectId, CancellationToken ct);
    Task RemoveAsync(string tenantId, Guid projectId, Guid conversationId, CancellationToken ct);
}

public enum MissionProjectRenameOutcome { Renamed, NotFound, Conflict }

public sealed record MissionProjectRenameResult(MissionProjectRenameOutcome Outcome, string? Name = null);
