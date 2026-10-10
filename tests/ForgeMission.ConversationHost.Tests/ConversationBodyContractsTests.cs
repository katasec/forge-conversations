using System.Text;
using System.Text.Json;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Phase 54 Task 8 (Contracts 0.7.0): body references, chunking, deterministic ids, and the
/// edge's per-message extractors. Pure unit tests.</summary>
public class ConversationBodyContractsTests
{
    [Fact]
    public void Reference_IsTheSha256OfTheUtf8Bytes_AndTheIdIsOwnedByOwnerAndField()
    {
        var owner = Guid.NewGuid();
        var body = ConversationBodies.Create(owner, ConversationBodyFields.Text, "héllo");

        Assert.Equal(Encoding.UTF8.GetByteCount("héllo"), body.Reference.Utf8Bytes);
        Assert.Equal(ConversationDeterministicIds.Body(owner, ConversationBodyFields.Text), body.Reference.BodyId);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("héllo"))), body.Reference.Sha256);
        Assert.True(ConversationBodies.IsValid(body.Reference));
        Assert.NotEqual(body.Reference.BodyId, ConversationDeterministicIds.Body(owner, ConversationBodyFields.Reason));
    }

    [Fact]
    public void DeterministicBodyIds_AreStable()
    {
        var owner = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Assert.Equal(ConversationDeterministicIds.Body(owner, "text"), ConversationDeterministicIds.Body(owner, "text"));
        var bodyId = ConversationDeterministicIds.Body(owner, "text");
        Assert.NotEqual(ConversationDeterministicIds.BodyChunk(bodyId, 0), ConversationDeterministicIds.BodyChunk(bodyId, 1));
        Assert.Equal(5, (ConversationDeterministicIds.BodyChunk(bodyId, 0).ToByteArray()[7] >> 4));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(ConversationBodyLimits.ChunkBytes, 1)]
    [InlineData(ConversationBodyLimits.ChunkBytes + 1, 2)]
    [InlineData(ConversationBodyLimits.MaxBodyBytes, 22)]
    public void Chunks_CoverTheBodyInOrder_WithinTheChunkSize(int bytes, int expectedChunks)
    {
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, new string('a', bytes));

        var chunks = ConversationBodies.Chunks(body).ToArray();

        Assert.Equal(expectedChunks, chunks.Length);
        Assert.All(chunks, chunk => Assert.True(chunk.Bytes.Length <= ConversationBodyLimits.ChunkBytes));
        Assert.All(chunks, chunk => Assert.Equal(expectedChunks, chunk.Count));
        Assert.Equal(body.Utf8.ToArray(), chunks.SelectMany(chunk => chunk.Bytes.ToArray()).ToArray());
        Assert.Equal(chunks.Select((_, i) => ConversationDeterministicIds.BodyChunk(body.Reference.BodyId, i)), chunks.Select(c => c.MessageId));
    }

    [Fact]
    public void IsValid_RejectsABodyOverFourMiB_AndAMalformedHash()
    {
        var reference = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, "x").Reference;
        Assert.False(ConversationBodies.IsValid(reference with { Utf8Bytes = ConversationBodyLimits.MaxBodyBytes + 1 }));
        Assert.False(ConversationBodies.IsValid(reference with { Sha256 = reference.Sha256.ToUpperInvariant() }));
        Assert.False(ConversationBodies.IsValid(reference with { BodyId = Guid.Empty }));
        Assert.True(ConversationBodies.IsValid(reference with { Utf8Bytes = ConversationBodyLimits.MaxBodyBytes }));
    }

    [Fact]
    public void Extractors_OwnEachBodyByTheCommandAndAddressTheHostsConversation()
    {
        var command = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var turn = ConversationIngressBodies.SubmitMissionTurn(new SubmitMissionTurnRequest(Guid.NewGuid(), command, "hi"))!;
        Assert.NotNull(turn.Command.Text);
        Assert.Equal(ConversationDeterministicIds.Body(command, ConversationBodyFields.Text), turn.Command.Text.BodyId);
        Assert.Equal("hi", Encoding.UTF8.GetString(Assert.Single(turn.Bodies).Utf8.Span));

        var start = ConversationIngressBodies.StartConversation(new StartConversationRequest(command, "Janus", "goal", []))!;
        Assert.Equal(ConversationDeterministicIds.Conversation(command), start.ConversationId);

        var createId = ConversationDeterministicIds.ProjectMissionContainerCreate(projectId);
        var container = ConversationIngressBodies.CreateProjectMissionContainer(new CreateProjectMissionContainerRequest(projectId, createId, "goal"))!;
        Assert.Equal(ConversationDeterministicIds.Conversation(createId), container.ConversationId);

        var evaluation = TestLaunches.Evaluation(projectId);
        var evaluated = ConversationIngressBodies.StartEvaluation(evaluation)!;
        Assert.Equal(ConversationDeterministicIds.EvaluationConversation(evaluation.EvaluationResultId), evaluated.ConversationId);
        Assert.Equal(ConversationDeterministicIds.Body(evaluation.EvaluationResultId, ConversationBodyFields.Input), evaluated.Command.Input.BodyId);

        var toolRequest = Guid.NewGuid();
        var cancel = ConversationIngressBodies.CancelMissionHandsAttempt(
            new CancelMissionHandsAttemptRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), toolRequest, "stop"))!;
        Assert.Equal(ConversationDeterministicIds.Body(ConversationDeterministicIds.MissionHandsCancellation(toolRequest), ConversationBodyFields.Reason),
            cancel.Command.Reason.BodyId);

        var noBodies = ConversationIngressBodies.SubmitMissionHandsResult(new SubmitMissionToolResultRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), command, Guid.NewGuid(), MissionToolOutcome.Succeeded, null, null));
        Assert.Empty(noBodies.Bodies);
        Assert.Null(noBodies.Command.Content);
    }

    /// <summary>B6 (amended): a missing required body field is a typed failure (null) the edge maps to
    /// 400 invalidRequest — never an exception. A hands result's content and reason are optional.</summary>
    [Fact]
    public void Extractors_ReturnNull_ForAMissingRequiredBody()
    {
        var id = Guid.NewGuid();
        string missing = null!;
        Assert.Null(ConversationIngressBodies.StartConversation(new StartConversationRequest(id, "Janus", missing, [])));
        Assert.Null(ConversationIngressBodies.SubmitConversationCommand(new SubmitConversationCommandRequest(id, id, missing)));
        Assert.Null(ConversationIngressBodies.SubmitToolResult(new SubmitToolResultRequest(id, id, id, missing, false)));
        Assert.Null(ConversationIngressBodies.CreateProjectMissionContainer(new CreateProjectMissionContainerRequest(id, id, missing)));
        Assert.Null(ConversationIngressBodies.StartProjectMissionRun(new StartProjectMissionRunRequest(id, id, "Durable", missing)));
        Assert.Null(ConversationIngressBodies.SubmitMissionTurn(new SubmitMissionTurnRequest(id, id, missing)));
        Assert.Null(ConversationIngressBodies.StartEvaluation(TestLaunches.Evaluation(id) with { Input = missing }));
        Assert.Null(ConversationIngressBodies.CancelMissionHandsAttempt(new CancelMissionHandsAttemptRequest(id, id, id, id, missing)));

        // What the edge actually meets: a client JSON body without the field.
        var parsed = JsonSerializer.Deserialize($$"""{"conversationId":"{{id}}","commandId":"{{id}}"}""",
            ConversationContractsJsonContext.Default.SubmitMissionTurnRequest)!;
        Assert.Null(ConversationIngressBodies.SubmitMissionTurn(parsed));
        Assert.NotNull(ConversationIngressBodies.SubmitMissionTurn(parsed with { Text = "" })); // empty is a body; the Host judges blankness
    }

    [Fact]
    public void WireRecords_RoundTrip_AndReferencesReplaceInlineText()
    {
        var text = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, "answer").Reference;
        var progress = new ConversationProgress(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationEventKind.ParticipantMessage,
            ConversationParticipant.Naive, 1, text, null, null, null, null, null, null, DateTimeOffset.UnixEpoch);

        var json = JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);

        Assert.DoesNotContain("\"answer\"", json);
        Assert.Contains($"\"sha256\":\"{text.Sha256}\"", json);
        Assert.DoesNotContain("deltaText", json);
        var back = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationProgress)!;
        Assert.True(ConversationBodies.Same(text, back.Text));

        var claim = new ClaimMissionHandsWorkResponse(MissionHandsStatus.InFlight, null, Guid.NewGuid());
        Assert.Equal(claim, JsonSerializer.Deserialize(
            JsonSerializer.Serialize(claim, ConversationContractsJsonContext.Default.ClaimMissionHandsWorkResponse),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkResponse));
    }
}
