using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>Compares a validated manifest with the run's canonical binary Artifact facts.</summary>
internal static class MissionProducedFilesAdmission
{
    public static bool Matches(MissionProducedFile[] files, IReadOnlyList<ConversationEvent> artifacts)
    {
        if (files.Length != artifacts.Count) return false;
        return artifacts.All(item => files.Count(file => item.Attempt == file.ProducingAttempt &&
            item.Artifact?.RelativePath == file.RelativePath && item.Artifact.Content == file.Content) == 1);
    }
}
