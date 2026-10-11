using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>Compares a validated manifest with the run's canonical binary Artifact facts.</summary>
internal static class MissionProducedFilesAdmission
{
    public static bool Matches(MissionProducedFile[] files, IReadOnlyList<ConversationEvent> artifacts)
    {
        if (files.Length != artifacts.Count) return false;
        var remaining = artifacts.Select(item => (item.Artifact?.RelativePath, item.Artifact?.Content, item.Attempt)).ToHashSet();
        if (remaining.Count != artifacts.Count) return false;
        foreach (var file in files)
            if (!remaining.Remove((file.RelativePath, file.Content, file.ProducingAttempt))) return false;
        return true;
    }
}
