using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

public class LocalRunContractsTests
{
    private static readonly ConversationContractsJsonContext Json = ConversationContractsJsonContext.Default;
    private static readonly ConversationContractsJsonContext Strict = ConversationContractsJsonContext.StrictLocalRun;
    private static readonly Guid ConversationId = Guid.Parse("7a7fb87e-1033-46e0-af30-aee38e025129");
    private static readonly Guid RunId = Guid.Parse("c26ada1a-c401-4089-b702-91b3f119cf04");

    [Theory]
    [InlineData(typeof(LocalRunStepStarted), """{"kind":"stepStarted","missionPath":["VanillaChat"],"expertName":"Responder","stepKey":"responder","attempt":1}""")]
    [InlineData(typeof(LocalRunModelRequested), """{"kind":"modelRequested","stepOrdinal":1,"messages":[{"role":"system","text":"Guide"},{"role":"user","text":"Hello"},{"role":"assistant","text":"Prior reply"}]}""")]
    [InlineData(typeof(LocalRunModelSucceeded), """{"kind":"modelSucceeded","stepOrdinal":1,"text":"Raw reply"}""")]
    [InlineData(typeof(LocalRunModelFailed), """{"kind":"modelFailed","stepOrdinal":1,"text":"Call failed"}""")]
    [InlineData(typeof(LocalRunStepSucceeded), """{"kind":"stepSucceeded","stepOrdinal":1,"text":"Parsed reply"}""")]
    [InlineData(typeof(LocalRunStepFailed), """{"kind":"stepFailed","stepOrdinal":1,"text":"Step failed"}""")]
    [InlineData(typeof(LocalRunSucceeded), """{"kind":"runSucceeded","text":""}""")]
    [InlineData(typeof(LocalRunFailed), """{"kind":"runFailed","text":"Run failed"}""")]
    public void AppendFact_RoundTripsEachExactDiscriminatorAndShape(Type factType, string factJson)
    {
        var wire = AppendJson(factJson);
        var request = JsonSerializer.Deserialize(wire, Strict.AppendLocalRunFactRequest);

        Assert.NotNull(request);
        Assert.IsType(factType, request.Fact);
        Assert.Equal(wire, JsonSerializer.Serialize(request, Json.AppendLocalRunFactRequest));
    }

    [Theory]
    [InlineData("""{"kind":"output","stepOrdinal":1,"relativePath":"file"}""")]
    [InlineData("""{"kind":"ModelSucceeded","stepOrdinal":1,"text":"Raw"}""")]
    [InlineData("""{"kind":1,"stepOrdinal":1,"text":"Raw"}""")]
    [InlineData("""{"kind":"runFailed","kind":"runSucceeded","text":"Raw"}""")]
    [InlineData("""{"kind":"runFailed","text":"First","text":"Second"}""")]
    [InlineData("""{"kind":"runFailed","text":"Reason","status":"completed"}""")]
    [InlineData("""{"kind":"runFailed","text":null}""")]
    [InlineData("""{"kind":"runFailed"}""")]
    [InlineData("""{"kind":"modelRequested","stepOrdinal":1,"messages":[{"role":"user","text":"Prompt","actor":"forge"}]}""")]
    [InlineData("""{"kind":"modelRequested","stepOrdinal":1,"messages":[{"role":"user","role":"system","text":"Prompt"}]}""")]
    [InlineData("""{"kind":"modelRequested","stepOrdinal":1,"messages":[{"role":0,"text":"Prompt"}]}""")]
    [InlineData("""{"kind":"modelRequested","stepOrdinal":1,"messages":[{"role":"tool","text":"Prompt"}]}""")]
    public void AppendFact_StrictJsonRejectsInvalidFactFields(string fact)
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(AppendJson(fact), Strict.AppendLocalRunFactRequest));

    [Fact]
    public void AppendFact_RequiresDiscriminator()
        => Assert.Throws<NotSupportedException>(() =>
            JsonSerializer.Deserialize(AppendJson("""{"text":"Raw"}"""), Strict.AppendLocalRunFactRequest));

    [Theory]
    [InlineData("\"ordinal\":2")]
    [InlineData("\"memberId\":\"injected\"")]
    public void AppendFact_StrictJsonRejectsInvalidEnvelopeFields(string extraProperty)
    {
        var wire = AppendJson("""{"kind":"runSucceeded","text":"Answer"}""").Insert(1, extraProperty + ",");
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(wire, Strict.AppendLocalRunFactRequest));
    }

    [Fact]
    public void LocalStart_StrictJsonReusesTurnRequestAndBodyMapping()
    {
        var wire = $$"""{"conversationId":"{{ConversationId}}","commandId":"{{RunId}}","text":"Hello","memberId":"injected"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(wire, Strict.SubmitMissionTurnRequest));
        Assert.NotNull(JsonSerializer.Deserialize(wire, Json.SubmitMissionTurnRequest));

        var validWire = $$"""{"conversationId":"{{ConversationId}}","commandId":"{{RunId}}","text":"Hello"}""";
        var request = JsonSerializer.Deserialize(validWire, Strict.SubmitMissionTurnRequest);
        Assert.NotNull(request);
        var ingress = ConversationIngressBodies.SubmitMissionTurn(request);
        Assert.NotNull(ingress);
        Assert.Equal(ConversationDeterministicIds.Body(RunId, ConversationBodyFields.Text), ingress.Command.Text?.BodyId);
        Assert.Equal("Hello", Encoding.UTF8.GetString(Assert.Single(ingress.Bodies).Utf8.Span));
    }

    [Fact]
    public void LocalStartRenewalAndFactReceipts_RoundTrip()
    {
        var expiry = DateTimeOffset.Parse("2026-12-23T12:00:00Z");
        AssertRoundTrips(new StartLocalMissionTurnResponse(ConversationId, Guid.NewGuid(), RunId, 2,
            ConversationRunStatus.Running, expiry), Json.StartLocalMissionTurnResponse);
        AssertRoundTrips(new RenewLocalRunRequest(ConversationId, RunId, 1), Strict.RenewLocalRunRequest);
        AssertRoundTrips(new LocalRunLease(RunId, 1, expiry), Json.LocalRunLease);
        AssertRoundTrips(new LocalRunFactReceipt(RunId, 4, 10, ConversationRunStatus.Completed), Json.LocalRunFactReceipt);
    }

    [Fact]
    public void StepStarted_ExtractsBodylessMetadataAndRoundTrips()
    {
        var request = new AppendLocalRunFactRequest(ConversationId, RunId, 2,
            new LocalRunStepStarted(["Outer", "VanillaChat"], "Responder", "responder", 1));
        var extraction = ConversationIngressBodies.AppendLocalRunFact(request);

        Assert.NotNull(extraction);
        Assert.Empty(extraction.Bodies);
        Assert.Equal(ConversationId, extraction.ConversationId);
        Assert.Equal(RunId, extraction.Command.RunId);
        Assert.Equal(2, extraction.Command.Ordinal);
        var header = extraction.Command.FactHeader;
        Assert.Equal(LocalRunFactKind.StepStarted, header.Kind);
        Assert.Equal(1, header.Attempt);
        Assert.NotNull(header.StepLocation);
        Assert.Equal(["Outer", "VanillaChat"], header.StepLocation.MissionPath);
        Assert.Equal("Responder", header.StepLocation.ExpertName);
        Assert.Equal("responder", header.StepLocation.StepKey);
        Assert.Null(header.BodyDescriptor);

        var wire = JsonSerializer.Serialize(extraction.Command, Strict.AppendLocalRunFactIngress);
        var restored = JsonSerializer.Deserialize(wire, Strict.AppendLocalRunFactIngress);
        Assert.Equal(wire, JsonSerializer.Serialize(restored, Strict.AppendLocalRunFactIngress));
    }

    [Fact]
    public void ModelRequested_ExtractsOrderedMessagesAndBindsDescriptorWithoutInlineContent()
    {
        var request = new AppendLocalRunFactRequest(ConversationId, RunId, 3,
            new LocalRunModelRequested(2, [new(LocalRunModelRole.System, "Guide"), new(LocalRunModelRole.User, "Hello")]));
        var extraction = ConversationIngressBodies.AppendLocalRunFact(request);

        Assert.NotNull(extraction);
        var body = Assert.Single(extraction.Bodies);
        Assert.Equal("""[{"role":"system","text":"Guide"},{"role":"user","text":"Hello"}]""",
            Encoding.UTF8.GetString(body.Utf8.Span));
        var owner = ConversationDeterministicIds.LocalRunFact(RunId, 3);
        Assert.Equal(ConversationDeterministicIds.Body(owner, ConversationBodyFields.LocalRunText), body.Reference.BodyId);
        Assert.Equal(ConversationBodies.Reference(body.Reference.BodyId, body.Utf8.Span), body.Reference);
        Assert.Equal(new LocalRunFactHeader(LocalRunFactKind.ModelRequested, 2, BodyDescriptor: new(Text: body.Reference)),
            extraction.Command.FactHeader);
        AssertRoundTrips(extraction.Command, Strict.AppendLocalRunFactIngress);
        var wire = JsonSerializer.Serialize(extraction.Command, Strict.AppendLocalRunFactIngress);
        Assert.DoesNotContain("Guide", wire);
        Assert.DoesNotContain("Hello", wire);
    }

    [Fact]
    public void ModelFailed_ExtractsReasonUnderItsFactAndPreservesStepOrdinal()
    {
        var extraction = ConversationIngressBodies.AppendLocalRunFact(
            new(ConversationId, RunId, 4, new LocalRunModelFailed(2, "Call failed")));

        Assert.NotNull(extraction);
        var body = Assert.Single(extraction.Bodies);
        var owner = ConversationDeterministicIds.LocalRunFact(RunId, 4);
        Assert.Equal(ConversationDeterministicIds.Body(owner, ConversationBodyFields.LocalRunReason), body.Reference.BodyId);
        Assert.Equal("Call failed", Encoding.UTF8.GetString(body.Utf8.Span));
        Assert.Equal(new LocalRunFactHeader(LocalRunFactKind.ModelFailed, 2, BodyDescriptor: new(Text: body.Reference)),
            extraction.Command.FactHeader);
    }

    [Fact]
    public void Chunk_BindsRawBytesToItsSingleSerializedHeader()
    {
        var output = new MissionContentReference(RunId, 1, "hash", "text/plain", MissionContentKind.Output);
        var header = new LocalRunFactHeader(LocalRunFactKind.Output, 1, RelativePath: "example",
            BodyDescriptor: new(Output: output));
        var chunk = new StageLocalRunFactChunk(ConversationId, RunId, 2, header, 0, 1, new byte[] { 0xff });

        AssertRoundTrips(chunk.FactHeader, Strict.LocalRunFactHeader);
        Assert.Equal(new byte[] { 0xff }, chunk.Bytes.ToArray());
        Assert.Null(Json.GetTypeInfo(typeof(StageLocalRunFactChunk)));
    }

    [Fact]
    public void OldEvent_ReadsWithoutStepFieldsAndNewStepStartKeepsItsLocation()
    {
        var wire = $$"""{"eventId":"{{RunId}}","version":1,"conversationId":"{{ConversationId}}","runId":"{{RunId}}","sequence":4,"kind":"participantStarted","participant":"forge","occurredAtUtc":"2026-12-23T12:00:00+00:00"}""";
        var old = JsonSerializer.Deserialize(wire, Json.ConversationEvent);

        Assert.NotNull(old);
        Assert.Null(old.StepOrdinal);
        Assert.Null(old.StepLocation);
        Assert.Equal(wire, JsonSerializer.Serialize(old, Json.ConversationEvent));

        var started = old with { StepOrdinal = 2, StepLocation = new(["VanillaChat"], "Responder", "responder") };
        var startedWire = JsonSerializer.Serialize(started, Json.ConversationEvent);
        Assert.Contains("\"stepLocation\":{\"missionPath\":[\"VanillaChat\"],\"expertName\":\"Responder\",\"stepKey\":\"responder\"}", startedWire);
        var restored = JsonSerializer.Deserialize(startedWire, Json.ConversationEvent);
        Assert.Equal(startedWire, JsonSerializer.Serialize(restored, Json.ConversationEvent));
    }

    [Fact]
    public void LocalEventKinds_AppendToHistoricalValues()
    {
        Assert.Equal([0, 1, 2, 6, 7, 8, 9, 10, 11, 13, 14, 15, 16, 17, 18],
            Enum.GetValues<ConversationEventKind>().Select(kind => (int)kind).ToArray());
        Assert.Equal(17, (int)ConversationEventKind.ModelRequested);
        Assert.Equal(18, (int)ConversationEventKind.ModelResult);
        Assert.Equal("\"modelRequested\"", JsonSerializer.Serialize(ConversationEventKind.ModelRequested, Json.ConversationEventKind));
        Assert.Equal("\"modelResult\"", JsonSerializer.Serialize(ConversationEventKind.ModelResult, Json.ConversationEventKind));
    }

    private static string AppendJson(string fact)
        => $$"""{"conversationId":"{{ConversationId}}","runId":"{{RunId}}","ordinal":5,"fact":{{fact}}}""";

    private static void AssertRoundTrips<T>(T value, JsonTypeInfo<T> metadata)
        => Assert.Equal(value, JsonSerializer.Deserialize(JsonSerializer.Serialize(value, metadata), metadata));
}
