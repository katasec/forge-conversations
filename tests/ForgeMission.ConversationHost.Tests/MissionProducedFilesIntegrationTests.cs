using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using static ForgeMission.ConversationHost.Tests.MissionProducedFilesContractsTests;

namespace ForgeMission.ConversationHost.Tests;

[Collection("Azurite")]
public class MissionProducedFilesIntegrationTests(AzuriteFixture fixture)
{
    [Fact]
    public async Task Manifest_survives_restart_and_result_dispatches_the_same_reference_once()
    {
        Setup setup;
        ConversationProgress pause;
        await using (var host = await fixture.StartHostAsync())
        {
            setup = await StartAsync(host);
            await OutputAsync(host, setup);
            pause = await PauseAsync(host, setup, Json([setup.File]));
            Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await Handler(host).HandleAsync(Message(pause), default)).Outcome);
            Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await Handler(host).HandleAsync(Message(pause), default)).Outcome);
        }
        await using var recovered = await fixture.StartHostAsync();
        var grain = recovered.GetConversationGrain(setup.Address);
        var claim = new ClaimMissionHandsWorkRequest(setup.Address.ConversationId, setup.Attachment.AttachmentId,
            setup.Attachment.ApplicationSessionId);
        Assert.True((await grain.ClaimMissionHandsWorkAsync(Input(JsonSerializer.Serialize(claim,
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)))).Accepted);
        var result = new SubmitMissionToolResultRequest(setup.Address.ConversationId, setup.Attachment.AttachmentId,
            setup.Command.CommandId, Guid.NewGuid(), pause.EventId, MissionToolOutcome.Succeeded, "done", null);
        var input = await fixture.HandsResultInputAsync(setup.Address, result);
        Assert.True((await grain.AcceptMissionHandsResultAsync(input)).Accepted);
        Assert.True((await grain.AcceptMissionHandsResultAsync(input)).Accepted);
        var continuation = Assert.Single(recovered.Dispatcher.Sent).Command;
        Assert.Equal(ConversationDeterministicIds.MissionHandsContinuation(pause.EventId), continuation.CommandId);
        Assert.Equal(pause.ProducedFiles, continuation.ProducedFiles);
        Assert.Equal(pause.OpaqueContinuation, continuation.OpaqueContinuation);
        Assert.Equal(new byte[] { 0, 255, 128 }, await recovered.Bodies.ReadContentAsync(setup.Address, setup.File.Content, default));
        var events = Events(await grain.ReadAfterAsync(0));
        Assert.Single(events, item => item.Kind == ConversationEventKind.Artifact);
        Assert.Single(events, item => item.Kind == ConversationEventKind.MissionHandsRequested);
        Assert.Single(events, item => item.Kind == ConversationEventKind.MissionHandsResult);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("descriptor")]
    [InlineData("path-attempt")]
    [InlineData("canonical-attempt")]
    [InlineData("missing-chunk")]
    [InlineData("malformed")]
    [InlineData("oversize")]
    public async Task Invalid_current_new_pause_fails_once_without_a_usable_request(string fault)
    {
        await using var host = await fixture.StartHostAsync();
        var setup = await StartAsync(host);
        await OutputAsync(host, setup, fault == "canonical-attempt" ? 2 : 1);
        var file = fault == "descriptor" ? setup.File with { Content = setup.File.Content with { ByteLength = 4 } }
            : fault == "path-attempt" ? setup.File with { ProducingAttempt = 2 } : setup.File;
        var json = fault switch { "null" => null, "empty" => "[]", "malformed" => "{",
            "oversize" => "[]".PadRight(MissionProducedFiles.MaxManifestBytes + 1), _ => Json([file]) };
        var pause = await PauseAsync(host, setup, json, fault != "missing-chunk");
        var handler = Handler(host);
        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, (await handler.HandleAsync(Message(pause), default)).Outcome);
        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, (await handler.HandleAsync(Message(pause), default)).Outcome);
        var grain = host.GetConversationGrain(setup.Address);
        var events = Events(await grain.ReadAfterAsync(0));
        Assert.Single(events, item => item.Kind == ConversationEventKind.Error);
        Assert.Single(events, item => item.RunStatus == ConversationRunStatus.Failed);
        Assert.DoesNotContain(events, item => item.Kind == ConversationEventKind.MissionHandsRequested);
        Assert.NotNull(await grain.ReadContentReferenceAsync(setup.File.Content.ContentId));
    }

    [Fact]
    public async Task Wrong_correlation_and_changed_replays_with_bad_bodies_do_not_fail_the_run()
    {
        await using var host = await fixture.StartHostAsync();
        var setup = await StartAsync(host);
        var pause = await PauseAsync(host, setup, "[]");
        var handler = Handler(host);
        var wrong = pause with { MissionHandsRequest = pause.MissionHandsRequest! with { TurnAttemptId = Guid.NewGuid() },
            ProducedFiles = pause.ProducedFiles! with { Utf8Bytes = MissionProducedFiles.MaxManifestBytes + 1 } };
        Assert.Equal(ConversationProgressHandlingOutcome.Rejected, (await handler.HandleAsync(Message(wrong), default)).Outcome);
        Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(Message(pause), default)).Outcome);
        var changed = new[] {
            pause with { ProducedFiles = null },
            pause with { OpaqueContinuation = null },
            pause with { MissionHandsRequest = pause.MissionHandsRequest! with { ToolName = "changed" } },
            pause with { ProducedFiles = pause.ProducedFiles! with { Utf8Bytes = MissionProducedFiles.MaxManifestBytes + 1 } },
        };
        foreach (var replay in changed)
            Assert.Equal(ConversationProgressHandlingOutcome.Rejected, (await handler.HandleAsync(Message(replay), default)).Outcome);
        Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(Message(pause), default)).Outcome);
        var events = Events(await host.GetConversationGrain(setup.Address).ReadAfterAsync(0));
        Assert.DoesNotContain(events, item => item.Kind == ConversationEventKind.Error);
        Assert.Single(events, item => item.Kind == ConversationEventKind.MissionHandsRequested);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    public async Task No_outputs_accepts_null_or_empty_manifest(string? json)
    {
        await using var host = await fixture.StartHostAsync();
        var setup = await StartAsync(host);
        var pause = await PauseAsync(host, setup, json);
        Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await Handler(host).HandleAsync(Message(pause), default)).Outcome);
    }

    private async Task<Setup> StartAsync(ConversationHostInstance host)
    {
        var address = new ConversationAddress("dev", Guid.NewGuid());
        var launch = TestLaunches.Launch(MissionHandsProfile.ProjectWorkspace);
        var command = new ConversationCommand(Guid.NewGuid(), address.ConversationId, RunId, ConversationCommandKind.StartMission,
            "Durable", await fixture.BodyAsync(address, "goal"), [], null, Launch: launch);
        var grain = host.GetConversationGrain(address);
        Assert.Equal(ConversationCommandOutcome.Accepted, (await grain.AcceptCommandAsync(new(JsonSerializer.Serialize(command,
            ConversationContractsJsonContext.Default.ConversationCommand)))).Outcome);
        var attachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.True((await grain.AttachMissionHandsAsync(Input(JsonSerializer.Serialize(attachment,
            ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
        var file = File();
        file = file with { Content = file.Content with { ByteLength = 3, Sha256 = ConversationBodies.Sha256Hex(new byte[] { 0, 255, 128 }) } };
        return new(address, command, attachment, file);
    }

    private static async Task OutputAsync(ConversationHostInstance host, Setup setup, int attempt = 1)
    {
        var slot = MissionProducedFiles.OutputPathSlot(setup.File.RelativePath)!;
        var chunk = new MissionContentChunkEnvelope(setup.Address.ConversationId, RunId, slot, setup.File.Content, 0, 1, new byte[] { 0, 255, 128 });
        var handler = Handler(host);
        Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(
            ConversationProgressMessageClassifierTests.ContentMessage(chunk), default)).Outcome);
        var progress = new ConversationProgress(Guid.NewGuid(), setup.Address.ConversationId, RunId, ConversationEventKind.Artifact,
            ConversationParticipant.Forge, attempt, null, null, null, null, null,
            new(setup.File.Content.ContentId.ToString("N"), setup.File.Content.ContentType, null, setup.File.Content, setup.File.RelativePath), null, DateTimeOffset.UtcNow);
        Assert.Equal(ConversationProgressHandlingOutcome.Applied, (await handler.HandleAsync(Message(progress), default)).Outcome);
    }

    private async Task<ConversationProgress> PauseAsync(ConversationHostInstance host, Setup setup, string? manifest, bool stage = true)
    {
        var id = ConversationDeterministicIds.MissionHandsRequest(setup.Address.ConversationId, setup.Command.CommandId, 0);
        var request = new MissionToolRequest(id, setup.Address.ConversationId, setup.Command.CommandId, "Durable", "Researcher",
            "call", "Read", JsonSerializer.Deserialize("{}", ConversationContractsJsonContext.Default.JsonElement));
        var pause = await fixture.PauseAsync(setup.Address, request, RunId, "opaque");
        if (manifest is null) return pause;
        var body = ConversationBodies.Create(id, ConversationBodyFields.MissionProducedFiles, manifest);
        if (stage) await TestBodies.StageAsync(host.Bodies, setup.Address, body);
        return pause with { ProducedFiles = body.Reference };
    }

    private static ConversationProgressHandler Handler(ConversationHostInstance host) => new(host.GrainFactory, host.Bodies);
    private static MissionHandsJsonInput Input(string json) => new(json);
    private static IEnumerable<ConversationEvent> Events(ConversationEventBatch batch) => batch.EventJson.Select(json =>
        JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)!);
    private static ServiceBusReceivedMessage Message(ConversationProgress progress) => ServiceBusModelFactory.ServiceBusReceivedMessage(
        body: BinaryData.FromString(JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress)),
        messageId: progress.EventId.ToString("N"), sessionId: progress.ConversationId.ToString("N"),
        properties: new Dictionary<string, object> { ["tenant_id"] = "dev" });
    private sealed record Setup(ConversationAddress Address, ConversationCommand Command, AttachMissionHandsRequest Attachment, MissionProducedFile File);
}
