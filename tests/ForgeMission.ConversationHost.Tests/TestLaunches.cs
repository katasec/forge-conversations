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

    public static DurableMissionLaunch MixedLaunch(MissionModelSelection? review = null, string? expertMarkdown = null) =>
        Launch(MissionHandsProfile.NoHands, pipeline: "Researcher -> Researcher using review", expertMarkdown: expertMarkdown,
            providerSelections: [
                new("default", new("codex-cli", "gpt-6.3-astra")),
                new("review", review ?? new("claude-cli", "claude-opus-5-5"))]);

    public static DurableMissionLaunch Launch(MissionHandsProfile profile, MissionModelSelection? selection = null,
        string pipeline = "Researcher", string? expertMarkdown = null, MissionProviderSelection[]? providerSelections = null)
    {
        var source = $"mission Durable(task) = {{\n {pipeline}\n}}\n";
        var expert = expertMarkdown ?? "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var version = providerSelections is null ? DurableMissionPackageValidator.LegacyFormatVersion
            : DurableMissionPackageValidator.NamedProviderSelectionsFormatVersion;
        var input = new DurableMissionPackageInput(version, "", source, "Durable", "task",
            [new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)])
        {
            Selection = selection is null ? null : new(selection.Provider, selection.Model),
            ProviderSelections = providerSelections?.Select(entry => new DurableProviderSelection(
                entry.ProfileName, new(entry.Selection.Provider, entry.Selection.Model))).ToArray(),
        };
        var package = new DurableMissionPackage(version, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [resolved])
            { Selection = selection, ProviderSelections = providerSelections };
        const string definition = "approved";
        return new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, profile, package);
    }

    public static string Hash(string content) => "sha256:" + Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
}
