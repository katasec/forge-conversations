using System.Text;
using System.Text.Json;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

public class MissionProducedFilesContractsTests
{
    internal static readonly Guid RunId = Guid.Parse("31415926-5358-9793-2384-626433832795");

    [Fact]
    public void Generated_manifest_roundtrips_exact_bytes_and_internal_references_default_to_null()
    {
        var file = File();
        Assert.Equal(file, Assert.Single(MissionProducedFiles.Parse(RunId, Json([file]))));
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.MissionProducedFiles, Json([file]));
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), RunId, ConversationCommandKind.ContinueAfterTool,
            "Durable", body.Reference, [], null, ProducedFiles: body.Reference);
        var json = JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand);
        Assert.Equal(body.Reference, JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationCommand)!.ProducedFiles);
        json = JsonSerializer.Serialize(command with { ProducedFiles = null }, ConversationContractsJsonContext.Default.ConversationCommand);
        Assert.DoesNotContain("producedFiles", json);
        Assert.Null(JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationCommand)!.ProducedFiles);
        var pause = new ConversationProgress(Guid.NewGuid(), Guid.NewGuid(), RunId, ConversationEventKind.MissionHandsRequested,
            ConversationParticipant.Forge, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow, ProducedFiles: body.Reference);
        json = JsonSerializer.Serialize(pause, ConversationContractsJsonContext.Default.ConversationProgress);
        Assert.Equal(body.Reference, JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationProgress)!.ProducedFiles);
        json = JsonSerializer.Serialize(pause with { ProducedFiles = null }, ConversationContractsJsonContext.Default.ConversationProgress);
        Assert.Null(JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationProgress)!.ProducedFiles);
        Assert.Null(typeof(ConversationEvent).GetProperty("ProducedFiles"));
        Assert.Null(typeof(ConversationSnapshot).GetProperty("ProducedFiles"));
        Assert.Null(typeof(MissionHandsWorkItem).GetProperty("ProducedFiles"));
    }

    [Theory]
    [InlineData("leading-zero")]
    [InlineData("attempt")]
    [InlineData("step")]
    [InlineData("foreign")]
    [InlineData("hash")]
    [InlineData("kind")]
    [InlineData("length")]
    [InlineData("filename")]
    [InlineData("null-content")]
    public void Invalid_entry_is_rejected(string mutation)
    {
        var file = File();
        file = mutation switch
        {
            "leading-zero" => file with { RelativePath = file.RelativePath.Replace("/1/", "/01/", StringComparison.Ordinal) },
            "attempt" => file with { ProducingAttempt = 2 },
            "step" => file with { ProducingStepKey = "another" },
            "foreign" => file with { Content = file.Content with { ContentId = Guid.NewGuid() } },
            "hash" => file with { Content = file.Content with { Sha256 = new string('A', 64) } },
            "kind" => file with { Content = file.Content with { Kind = MissionContentKind.Input } },
            "length" => file with { Content = file.Content with { ByteLength = -1 } },
            "filename" => File(new string('é', 65)),
            "null-content" => file with { Content = null! },
            _ => throw new InvalidOperationException(),
        };
        Assert.Throws<ArgumentException>(() => MissionProducedFiles.Parse(RunId, Json([file])));
    }

    [Fact]
    public void Count_bytes_manifest_and_duplicate_bounds_are_enforced()
    {
        var files = Enumerable.Range(0, 32).Select(i => File($"{i}.bin")).ToArray();
        Assert.Equal(32, MissionProducedFiles.Parse(RunId, Json(files)).Length);
        Assert.Throws<ArgumentException>(() => MissionProducedFiles.Parse(RunId, Json([.. files, File("33.bin")])));
        Assert.Throws<ArgumentException>(() => MissionProducedFiles.Parse(RunId, Json([files[0], files[0]])));
        var full = File() with { Content = File().Content with { ByteLength = MissionContentLimits.MaxContentBytes } };
        Assert.Single(MissionProducedFiles.Parse(RunId, Json([full])));
        Assert.Throws<ArgumentException>(() => MissionProducedFiles.Parse(RunId, Json([full, File("extra.bin") with {
            Content = File("extra.bin").Content with { ByteLength = 1 } }])));
        Assert.Empty(MissionProducedFiles.Parse(RunId, "[]".PadRight(MissionProducedFiles.MaxManifestBytes)));
        Assert.Throws<ArgumentException>(() => MissionProducedFiles.Parse(RunId, "[]".PadRight(MissionProducedFiles.MaxManifestBytes + 1)));
        Assert.Throws<ArgumentException>(() => MissionProducedFiles.Parse(RunId, "null"));
        Assert.Throws<JsonException>(() => MissionProducedFiles.Parse(RunId, "{"));
    }

    [Fact]
    public void Utf8_step_and_filename_bounds_include_the_exact_limit()
    {
        Assert.Single(MissionProducedFiles.Parse(RunId, Json([File(new string('é', 64), new string('é', 128))])));
        Assert.Throws<ArgumentException>(() => MissionProducedFiles.Parse(RunId, Json([File("a.bin", new string('é', 129))])));
        Assert.Null(MissionProducedFiles.OutputPathSlot(new string('a', MissionProducedFiles.MaxPathBytes + 1)));
    }

    [Theory]
    [InlineData("a.bin", true)]
    [InlineData("..", false)]
    [InlineData("bad\\name", false)]
    [InlineData("bad:name", false)]
    [InlineData("bad\nname", false)]
    public void Shared_output_grammar_validates_filenames(string name, bool valid) =>
        Assert.Equal(valid, MissionProducedFiles.OutputPathSlot(File(name).RelativePath) is not null);

    internal static MissionProducedFile File(string name = "result.bin", string step = "Durable/Export", int attempt = 1, Guid? runId = null)
    {
        var hash = ConversationBodies.Sha256Hex(Encoding.UTF8.GetBytes(step));
        var slot = $"output/{hash}/{attempt}/{name}";
        return new("outputs/" + slot["output/".Length..], new(ConversationDeterministicIds.Body(runId ?? RunId, "mission-content/" + slot),
            0, ConversationBodies.Sha256Hex([]), "application/octet-stream", MissionContentKind.Output), step, attempt);
    }

    internal static string Json(MissionProducedFile[] files) =>
        JsonSerializer.Serialize(files, ConversationContractsJsonContext.Default.MissionProducedFileArray);
}
