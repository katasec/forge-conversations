using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;
using static ForgeMission.ConversationHost.Tests.MissionProducedFilesContractsTests;

namespace ForgeMission.ConversationHost.Tests;

public class MissionProducedFilesAdmissionTests
{
    [Fact]
    public void Canonical_membership_is_exact_and_order_independent()
    {
        var first = File();
        var second = File("second.bin");
        var facts = new[] { Fact(first), Fact(second) };
        Assert.True(MissionProducedFilesAdmission.Matches([second, first], facts));
        Assert.True(MissionProducedFilesAdmission.Matches([], []));
        Assert.False(MissionProducedFilesAdmission.Matches([], facts));
        Assert.False(MissionProducedFilesAdmission.Matches([first], facts));
        Assert.False(MissionProducedFilesAdmission.Matches([first, first], facts));
        Assert.False(MissionProducedFilesAdmission.Matches([first, File("invented.bin")], facts));
    }

    [Fact]
    public void Canonical_path_descriptor_and_fact_attempt_must_match()
    {
        var file = File();
        Assert.False(MissionProducedFilesAdmission.Matches([file], [Fact(file) with { Attempt = 2 }]));
        Assert.False(MissionProducedFilesAdmission.Matches([file], [Fact(file) with { Artifact = Fact(file).Artifact! with { RelativePath = "changed" } }]));
        Assert.False(MissionProducedFilesAdmission.Matches([file], [Fact(file) with { Artifact = Fact(file).Artifact! with {
            Content = file.Content with { Sha256 = new string('b', 64) } } }]));
    }

    [Fact]
    public void Duplicate_canonical_facts_cannot_hide_an_unbacked_manifest_entry()
    {
        var accepted = File();
        var invented = File("invented.bin");
        Assert.False(MissionProducedFilesAdmission.Matches([accepted, invented], [Fact(accepted), Fact(accepted)]));
    }

    internal static ConversationEvent Fact(MissionProducedFile file) => new(Guid.NewGuid(), 1, Guid.NewGuid(), RunId, 1,
        ConversationEventKind.Artifact, ConversationParticipant.Forge, file.ProducingAttempt, null, null, null, null, null,
        new(file.Content.ContentId.ToString("N"), file.Content.ContentType, null, file.Content, file.RelativePath), null, DateTimeOffset.UtcNow);
}
