using System.Text.Json;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Exercises the generated binary-content wire format without starting a Host or
/// implying descriptor validation, admission, storage, or read authority.</summary>
public class MissionContentContractsTests
{
    [Theory]
    [InlineData(MissionContentKind.Input, 0, "input")]
    [InlineData(MissionContentKind.Output, 1, "output")]
    public void Kind_HasStableOrdinalAndWireName(MissionContentKind kind, int ordinal, string name)
    {
        Assert.Equal(ordinal, (int)kind);
        var json = JsonSerializer.Serialize(kind, ConversationContractsJsonContext.Default.MissionContentKind);
        Assert.Equal($"\"{name}\"", json);
        Assert.Equal(kind, JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.MissionContentKind));
    }

    [Fact]
    public void Reference_PreservesExactFieldsAnd64BitLength()
    {
        var reference = Reference() with { ByteLength = 4_294_967_297L };
        var json = JsonSerializer.Serialize(reference, ConversationContractsJsonContext.Default.MissionContentReference);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(reference.ContentId.ToString(), document.RootElement.GetProperty("contentId").GetString());
        Assert.Equal(reference.ByteLength, document.RootElement.GetProperty("byteLength").GetInt64());
        Assert.Equal(reference.Sha256, document.RootElement.GetProperty("sha256").GetString());
        Assert.Equal(reference.ContentType, document.RootElement.GetProperty("contentType").GetString());
        Assert.Equal("input", document.RootElement.GetProperty("kind").GetString());
        Assert.Equal(reference, JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.MissionContentReference));
    }

    [Fact]
    public void NamedInputs_PreserveAuthoredKeysAndBothMaps()
    {
        var inputs = new MissionNamedInputs(
            new() { ["Prompt"] = "héllo 世界", ["emptyValue"] = "" },
            new() { ["SourceFile"] = Reference(), ["anotherFile"] = Reference() with { ContentId = Guid.NewGuid() } });
        var json = JsonSerializer.Serialize(inputs, ConversationContractsJsonContext.Default.MissionNamedInputs);
        var actual = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.MissionNamedInputs)!;
        Assert.Equal(inputs.Strings.Count, actual.Strings.Count);
        Assert.Equal(inputs.Artifacts.Count, actual.Artifacts.Count);
        foreach (var (name, value) in inputs.Strings)
            Assert.Equal(value, actual.Strings[name]);
        foreach (var (name, value) in inputs.Artifacts)
            Assert.Equal(value, actual.Artifacts[name]);
        Assert.False(actual.Strings.ContainsKey("prompt"));
        Assert.False(actual.Artifacts.ContainsKey("sourceFile"));
    }

    [Fact]
    public void Chunk_PreservesOwnershipSequenceAndBinaryBytes()
    {
        var chunk = Chunk();
        var json = JsonSerializer.Serialize(chunk, ConversationContractsJsonContext.Default.StageMissionContentChunkRequest);
        using var document = JsonDocument.Parse(json);
        Assert.Equal("AAF/gP8=", document.RootElement.GetProperty("bytes").GetString());
        var actual = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.StageMissionContentChunkRequest)!;
        Assert.Equal(chunk.ConversationId, actual.ConversationId);
        Assert.Equal(chunk.OwnerCommandId, actual.OwnerCommandId);
        Assert.Equal(chunk.Slot, actual.Slot);
        Assert.Equal(chunk.Reference, actual.Reference);
        Assert.Equal(chunk.Index, actual.Index);
        Assert.Equal(chunk.Count, actual.Count);
        Assert.Equal(chunk.Bytes, actual.Bytes);
    }

    [Fact]
    public void Query_PreservesBothIds()
    {
        var request = new GetMissionContentRequest(Guid.NewGuid(), Guid.NewGuid());
        var json = JsonSerializer.Serialize(request, ConversationContractsJsonContext.Default.GetMissionContentRequest);
        Assert.Equal(request, JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.GetMissionContentRequest));
    }

    [Fact]
    public void MalformedBase64_FailsAtTheJsonBoundary()
    {
        var json = JsonSerializer.Serialize(Chunk(), ConversationContractsJsonContext.Default.StageMissionContentChunkRequest);
        json = json.Replace("AAF/gP8=", "!invalid!");
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json,
            ConversationContractsJsonContext.Default.StageMissionContentChunkRequest));
    }

    [Fact]
    public void UnknownStringKind_FailsAtTheJsonBoundary()
    {
        var json = JsonSerializer.Serialize(Reference(), ConversationContractsJsonContext.Default.MissionContentReference);
        json = json.Replace("\"input\"", "\"archive\"");
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json,
            ConversationContractsJsonContext.Default.MissionContentReference));
    }

    [Fact]
    public void ExistingTurnAndTextBodyShapes_RemainUnchanged()
    {
        var conversation = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var command = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var body = new ConversationBodyReference(command, 3, "abc");
        Assert.Equal("""{"bodyId":"22222222-2222-2222-2222-222222222222","utf8Bytes":3,"sha256":"abc"}""",
            JsonSerializer.Serialize(body, ConversationContractsJsonContext.Default.ConversationBodyReference));
        Assert.Equal("""{"conversationId":"11111111-1111-1111-1111-111111111111","commandId":"22222222-2222-2222-2222-222222222222","text":"old text"}""",
            JsonSerializer.Serialize(new SubmitMissionTurnRequest(conversation, command, "old text"),
                ConversationContractsJsonContext.Default.SubmitMissionTurnRequest));
        Assert.Equal("""{"conversationId":"11111111-1111-1111-1111-111111111111","commandId":"22222222-2222-2222-2222-222222222222","text":{"bodyId":"22222222-2222-2222-2222-222222222222","utf8Bytes":3,"sha256":"abc"}}""",
            JsonSerializer.Serialize(new SubmitMissionTurnIngress(conversation, command, body),
                ConversationContractsJsonContext.Default.SubmitMissionTurnIngress));
    }

    [Fact]
    public void ContentOperations_PreserveFixedNamesAndBodyBounds()
    {
        Assert.Equal(18, ConversationMessageNames.All.Count);
        Assert.Equal(10, ConversationQueryNames.All.Count);
        Assert.Contains(ConversationMessageNames.StageMissionContentChunk, ConversationMessageNames.All);
        Assert.Contains(ConversationQueryNames.GetMissionContent, ConversationQueryNames.All);
        Assert.Equal(104_857_600, MissionContentLimits.MaxContentBytes);
        Assert.Equal(32, MissionContentLimits.MaxInputCount);
        Assert.Equal(104_857_600, MissionContentLimits.MaxInputBytes);
        Assert.Equal(32_768, MissionContentLimits.MaxDescriptorBytes);
        Assert.Equal(196_608, ConversationBodyLimits.ChunkBytes);
        Assert.Equal(4_194_304, ConversationBodyLimits.MaxBodyBytes);
    }

    [Fact]
    public void NamedTurn_RoundTripsFinalConstructorAndUsesOneCanonicalBody()
    {
        var request = new SubmitMissionTurnRequest(Guid.NewGuid(), Guid.NewGuid(), null,
            new(new() { ["task"] = "" }, new() { ["source_file"] = Reference() }), null);
        var json = JsonSerializer.Serialize(request, ConversationContractsJsonContext.StrictMissionInputs.SubmitMissionTurnRequest);
        var actual = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.StrictMissionInputs.SubmitMissionTurnRequest)!;
        Assert.Equal("", actual.Inputs!.Strings["task"]);
        Assert.Equal(Reference(), actual.Inputs.Artifacts["source_file"]);
        var extraction = ConversationIngressBodies.SubmitMissionTurn(actual)!;
        Assert.Null(extraction.Command.Text);
        Assert.Equal(Assert.Single(extraction.Bodies).Reference, extraction.Command.Inputs);
        Assert.Equal(ConversationDeterministicIds.Body(request.CommandId, "mission-inputs"), extraction.Command.Inputs!.BodyId);
        Assert.NotNull(typeof(SubmitMissionTurnRequest).GetConstructor([typeof(Guid), typeof(Guid), typeof(string)]));
        Assert.Null(ConversationIngressBodies.SubmitMissionTurn(request with { Text = "both" }));
        Assert.Null(ConversationIngressBodies.SubmitMissionTurn(request with { Workspace = new(["folder"]) }));
    }

    [Theory]
    [InlineData("{\"strings\":{\"task\":\"first\",\"task\":\"second\"},\"artifacts\":{}}")]
    [InlineData("{\"strings\":{},\"strings\":{},\"artifacts\":{}}")]
    public void StrictInputJson_RejectsDuplicatesWithoutChangingOtherPaths(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json,
            ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs));
        Assert.NotNull(JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.MissionNamedInputs));
    }

    [Fact]
    public void RawEnvelope_RequiresExactAmqpTypesAndPreservesBinary()
    {
        var properties = new Dictionary<string, object>
        {
            ["message_kind"] = "missionContentChunk", ["conversation_id"] = Guid.NewGuid().ToString(),
            ["owner_command_id"] = Guid.NewGuid().ToString(), ["slot"] = "input/source_file",
            ["content_id"] = Reference().ContentId.ToString(), ["content_bytes"] = 4_294_967_297L,
            ["content_sha256"] = Reference().Sha256, ["content_type"] = Reference().ContentType,
            ["content_kind"] = "input", ["chunk_index"] = 0, ["chunk_count"] = 2,
        };
        byte[] bytes = [0, 128, 255];
        Assert.True(MissionContentChunkProperties.TryRead(properties, bytes, out var envelope));
        Assert.Equal(4_294_967_297L, envelope.Reference.ByteLength);
        Assert.Equal(bytes, envelope.Bytes.ToArray());
        properties["content_bytes"] = 5;
        Assert.False(MissionContentChunkProperties.TryRead(properties, bytes, out _));
        properties["content_bytes"] = 5L;
        properties["chunk_index"] = 0L;
        Assert.False(MissionContentChunkProperties.TryRead(properties, bytes, out _));
        properties["chunk_index"] = 0;
        properties["content_kind"] = "output";
        Assert.False(MissionContentChunkProperties.TryRead(properties, bytes, out _));
    }

    [Fact]
    public void StrictSubmit_RejectsDuplicateOuterAndDescriptorProperties()
    {
        var request = new SubmitMissionTurnRequest(Guid.NewGuid(), Guid.NewGuid(), null,
            new(new() { ["task"] = "work" }, new() { ["source_file"] = Reference() }), null);
        var json = JsonSerializer.Serialize(request, ConversationContractsJsonContext.StrictMissionInputs.SubmitMissionTurnRequest);
        var outer = json.Replace("\"commandId\":", $"\"commandId\":\"{request.CommandId}\",\"commandId\":");
        var descriptor = json.Replace("\"sha256\":", $"\"sha256\":\"{Reference().Sha256}\",\"sha256\":");
        foreach (var malformed in new[] { outer, descriptor })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(malformed,
                ConversationContractsJsonContext.StrictMissionInputs.SubmitMissionTurnRequest));
    }

    [Fact]
    public void CommandContinuation_PreservesCanonicalReferencesAndOldJsonHasNone()
    {
        var goal = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, "work").Reference;
        var inputs = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.MissionInputs, "{}").Reference;
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            ConversationCommandKind.StartMission, "Durable", goal, [], null, NamedInputs: inputs);
        var continuation = command with { Kind = ConversationCommandKind.ContinueAfterTool };
        var json = JsonSerializer.Serialize(continuation, ConversationContractsJsonContext.Default.ConversationCommand);
        var restored = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationCommand)!;
        Assert.Equal(inputs, restored.NamedInputs);
        Assert.Null(restored.Workspace);
        json = JsonSerializer.Serialize(command with { NamedInputs = null }, ConversationContractsJsonContext.Default.ConversationCommand);
        Assert.DoesNotContain("namedInputs", json);
        Assert.Null(JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationCommand)!.NamedInputs);
    }

    private static MissionContentReference Reference() => new(
        Guid.Parse("33333333-3333-3333-3333-333333333333"), 5, new string('a', 64),
        "application/octet-stream", MissionContentKind.Input);

    private static StageMissionContentChunkRequest Chunk() => new(
        Guid.NewGuid(), Guid.NewGuid(), "sourceFile", Reference(), 1, 2, [0, 1, 127, 128, 255]);
}
