using System.Text;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Admissible immutable durable launches for tests that need a Mission Conversation,
/// or a mission-hands attachment.</summary>
public static class TestLaunches
{
    public static DurableMissionLaunch LocalLaunch(string? expertMarkdown = null) =>
        Launch(MissionHandsProfile.NoHands, new("claude-cli", "claude-opus-5-5"), expertMarkdown: expertMarkdown);

    public static DurableMissionLaunch Launch(MissionHandsProfile profile, MissionModelSelection? selection = null,
        string pipeline = "Researcher", string? expertMarkdown = null)
    {
        var source = $"mission Durable(task) = {{\n {pipeline}\n}}\n";
        var expert = expertMarkdown ?? "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task",
            [new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)])
        {
            Selection = selection is null ? null : new(selection.Provider, selection.Model),
        };
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved])
            { Selection = selection };
        const string definition = "approved";
        return new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, profile, package);
    }

    public static string Hash(string content) => "sha256:" + Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
}
