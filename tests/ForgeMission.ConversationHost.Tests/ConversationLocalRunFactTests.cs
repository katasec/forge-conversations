using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeMission.ConversationHost.Tests;

public sealed partial class ConversationLocalRunTests
{
    private const string StepKey = "Durable@1#0";
    private static readonly LocalRunStepStarted StepStarted = new(["Durable"], "Researcher", StepKey, 1);

    [Fact]
    public async Task LocalFactsCommitAndReplayTheCompleteModelAndStepHistory()
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var started = await StartAsync(grain, await PrepareTurnAsync(grain, address));
        var runId = started.RunId!.Value;
        await AppendFactAsync(grain, address, runId, 1, StepStarted);

        var model = ExtractFact(address, runId, 2, new LocalRunModelRequested(1,
            [new(LocalRunModelRole.System, "Guide"), new(LocalRunModelRole.User, "Question")]));
        var modelChunk = Assert.Single(Chunks(model));
        Assert.Equal(LocalRunFactWriteOutcome.Accepted, (await grain.StageLocalRunFactChunkAsync(modelChunk)).Outcome);
        var modelReceipt = await grain.AppendLocalRunFactAsync(modelChunk.IngressJson);
        Assert.Equal(LocalRunFactWriteOutcome.Accepted, modelReceipt.Outcome);

        await AppendFactAsync(grain, address, runId, 3, new LocalRunModelSucceeded(1, """{"raw":true}"""));
        await AppendFactAsync(grain, address, runId, 4, new LocalRunStepSucceeded(1, "expert reply"));
        var final = await AppendFactAsync(grain, address, runId, 5, new LocalRunSucceeded("final answer"));

        var events = await fixture.HydrateAsync(address, await grain.ReadAfterAsync(0));
        Assert.Equal(8, events.Count);
        Assert.Equal("Durable:Researcher", events[2].Text);
        Assert.Equal(StepKey, events[2].StepLocation?.StepKey);
        Assert.All(events.Skip(2).Take(4), e => Assert.Equal(1, e.StepOrdinal));
        Assert.Equal(ConversationEventKind.ModelRequested, events[3].Kind);
        Assert.Equal("""[{"role":"system","text":"Guide"},{"role":"user","text":"Question"}]""", events[3].Text);
        Assert.Equal(ConversationEventKind.ModelResult, events[4].Kind);
        Assert.Equal("""{"raw":true}""", events[4].Text);
        Assert.Equal("expert reply", events[5].Text);
        Assert.Equal("final answer", events[6].Text);
        Assert.Equal(final.AcceptedSequence, events[7].Sequence);
        Assert.Equal(ConversationRunStatus.Completed, events[7].RunStatus);

        Assert.Equal(modelReceipt, await grain.StageLocalRunFactChunkAsync(modelChunk));
        Assert.Equal(modelReceipt, await grain.AppendLocalRunFactAsync(modelChunk.IngressJson));
        var modelBlob = Blob(host, address, $"bodies/{model.Bodies[0].Reference.BodyId:N}");
        var blocks = await modelBlob.GetBlockListAsync(BlockListTypes.Uncommitted);
        Assert.Empty(blocks.Value.UncommittedBlocks);

        var changed = ExtractFact(address, runId, 2, new LocalRunModelRequested(1, [new(LocalRunModelRole.User, "changed")]));
        Assert.Equal(LocalRunFactWriteOutcome.Conflict, (await grain.StageLocalRunFactChunkAsync(Assert.Single(Chunks(changed)))).Outcome);
        Assert.Equal(LocalRunFactWriteOutcome.Conflict, (await grain.AppendLocalRunFactAsync(IngressJson(changed.Command))).Outcome);
        Assert.Equal(8, (await grain.ReadAfterAsync(0)).EventJson.Length);
    }

    [Fact]
    public async Task LocalFactsRejectGapsInvalidShapesAndIncompleteModelPairs()
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var started = await StartAsync(grain, await PrepareTurnAsync(grain, address));
        var runId = started.RunId!.Value;
        Assert.Equal(LocalRunFactWriteOutcome.Conflict, (await grain.AppendLocalRunFactAsync(
            IngressJson(ExtractFact(address, runId, 2, StepStarted).Command))).Outcome);
        var wrongShape = ExtractFact(address, runId, 1, StepStarted).Command;
        Assert.Equal(LocalRunFactWriteOutcome.Invalid, (await grain.AppendLocalRunFactAsync(
            IngressJson(wrongShape with { FactHeader = wrongShape.FactHeader with { StepOrdinal = 1 } }))).Outcome);
        await AppendFactAsync(grain, address, runId, 1, StepStarted);

        var oversized = ExtractFact(address, runId, 2, new LocalRunModelRequested(1, [new(LocalRunModelRole.User, "question")]));
        var text = oversized.Bodies[0].Reference with { Utf8Bytes = ConversationBodyLimits.MaxBodyBytes + 1 };
        var oversizedCommand = oversized.Command with
        {
            FactHeader = oversized.Command.FactHeader with { BodyDescriptor = new(Text: text) },
        };
        Assert.Equal(LocalRunFactWriteOutcome.TooLarge, (await grain.StageLocalRunFactChunkAsync(
            Assert.Single(Chunks(oversized)) with { IngressJson = IngressJson(oversizedCommand) })).Outcome);
        await AssertStageRejectedAsync(grain, address, runId, 2, new LocalRunSucceeded("early"), LocalRunFactWriteOutcome.Conflict);
        await AssertStageRejectedAsync(grain, address, runId, 2, new LocalRunModelFailed(1, "no request"), LocalRunFactWriteOutcome.Conflict);
        await AppendFactAsync(grain, address, runId, 2, new LocalRunModelRequested(1, [new(LocalRunModelRole.User, "question")]));
        await AssertStageRejectedAsync(grain, address, runId, 3, new LocalRunStepFailed(1, "pending"), LocalRunFactWriteOutcome.Conflict);
        await AppendFactAsync(grain, address, runId, 3, new LocalRunModelFailed(1, "model stopped"));
        await AssertStageRejectedAsync(grain, address, runId, 4, new LocalRunStepSucceeded(1, "failed model"), LocalRunFactWriteOutcome.Conflict);
        await AppendFactAsync(grain, address, runId, 4, new LocalRunStepFailed(1, "step stopped"));
        await AssertStageRejectedAsync(grain, address, runId, 5, new LocalRunStepFailed(1, "closed"), LocalRunFactWriteOutcome.Conflict);
        var accepted = await AppendFactAsync(grain, address, runId, 5, new LocalRunSucceeded(""));
        Assert.Equal(7, accepted.AcceptedSequence);
        var events = await fixture.HydrateAsync(address, await grain.ReadAfterAsync(0));
        Assert.Equal("model stopped", events[4].Reason);
        Assert.Equal("step stopped", events[5].Reason);
        Assert.Equal(ConversationEventKind.RunStatus, events[6].Kind);
        Assert.Equal(ConversationRunStatus.Completed, events[6].RunStatus);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\n\u2003")]
    public async Task BlankFinalAnswerCommitsOnlyCompletedWithoutStagingOrStoringABody(string answer)
    {
        await using var host = await fixture.StartHostAsync();
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var started = await StartAsync(grain, await PrepareTurnAsync(grain, address));
        var runId = started.RunId!.Value;
        var startVersion = (await host.EventStore.ReadStateAsync(address, default)).Version;

        var extracted = ExtractFact(address, runId, 1, new LocalRunSucceeded(answer));
        Assert.Empty(extracted.Bodies);
        Assert.Null(extracted.Command.FactHeader.BodyDescriptor);
        var ingress = IngressJson(extracted.Command);
        Assert.Equal(LocalRunFactWriteOutcome.Invalid, (await grain.StageLocalRunFactChunkAsync(new(ingress, 0, 1, []))).Outcome);
        Assert.Equal(startVersion, (await host.EventStore.ReadStateAsync(address, default)).Version);
        var receipt = AcceptedReceipt(await grain.AppendLocalRunFactAsync(ingress));

        var events = await ReadEventsAsync(grain);
        Assert.Equal(3, events.Length);
        Assert.Equal(receipt.AcceptedSequence, events[^1].Sequence);
        Assert.Equal(ConversationEventKind.RunStatus, events[^1].Kind);
        Assert.Equal(ConversationRunStatus.Completed, events[^1].RunStatus);
        var factId = ConversationDeterministicIds.LocalRunFact(runId, 1);
        Assert.Equal(factId, events[^1].EventId);
        Assert.Null(await host.Bodies.ReadRawAsync(address, ConversationDeterministicIds.Body(factId, ConversationBodyFields.LocalRunText), default));
        Assert.Equal(receipt, AcceptedReceipt(await grain.AppendLocalRunFactAsync(ingress)));
    }

    [Fact]
    public async Task CancellingWithThePendingFactIdStillPurgesItsBlobsAndPreservesAdoptedBytes()
    {
        var clock = new LocalRunClock();
        await using var host = await fixture.StartHostAsync(timeProvider: clock);
        var address = TestRuns.NewAddress();
        var grain = host.GetConversationGrain(address);
        var started = await StartAsync(grain, await PrepareTurnAsync(grain, address, ExecLaunch()));
        var runId = started.RunId!.Value;
        await AppendFactAsync(grain, address, runId, 1, StepStarted);

        byte[] adoptedBytes = [0, 255, 7];
        var (adopted, adoptedRef) = Output(address, runId, 2, "adopted.bin", adoptedBytes);
        await StageAndAppendAsync(grain, adopted);
        Assert.Equal(LocalRunFactWriteOutcome.Conflict, (await grain.StageLocalRunFactChunkAsync(
            adopted with { IngressJson = IngressJson(ReadIngress(adopted) with { Ordinal = 3 }) })).Outcome);
        Assert.Equal(adoptedBytes, await host.Bodies.ReadContentAsync(address, adoptedRef, default));

        var (pending, pendingRef) = Output(address, runId, 3, "pending.bin", new byte[ConversationBodyLimits.ChunkBytes + 1]);
        Assert.Equal(LocalRunFactWriteOutcome.Accepted, (await grain.StageLocalRunFactChunkAsync(pending)).Outcome);
        Assert.DoesNotContain(await ReadEventsAsync(grain), e => e.Artifact?.Content?.ContentId == pendingRef.ContentId);
        var changed = ReadIngress(pending);
        Assert.Equal(LocalRunFactWriteOutcome.Conflict, (await grain.AppendLocalRunFactAsync(
            IngressJson(changed with { FactHeader = changed.FactHeader with { RelativePath = "different" } }))).Outcome);
        var stem = $"contents/{pendingRef.ContentId:N}";
        var payload = Blob(host, address, $"{stem}/payload");
        Assert.Single((await payload.GetBlockListAsync(BlockListTypes.Uncommitted)).Value.UncommittedBlocks);
        var descriptor = Blob(host, address, $"{stem}/descriptor");
        Assert.True(await descriptor.ExistsAsync());
        Assert.True(await Blob(host, address, $"{stem}/receipts/000000").ExistsAsync());

        var pendingFactId = ConversationDeterministicIds.LocalRunFact(runId, 3);
        var cancel = await grain.CancelMissionConversationTurnAsync(new(pendingFactId, started.TurnId!.Value, runId));
        Assert.Equal(ConversationRunStatus.Interrupted, cancel.Acceptance?.Status);
        var cancellation = await host.EventStore.FindByEventIdAsync(address, pendingFactId, default);
        Assert.Equal(ConversationRunStatus.Interrupted, cancellation?.Event.RunStatus);
        Assert.Null(cancellation?.LocalRunFactReceiptJson);
        var lease = descriptor.GetBlobLeaseClient();
        await lease.AcquireAsync(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<Azure.RequestFailedException>(() => TickAsync(grain, clock));
        Assert.NotNull((await host.EventStore.ReadStateAsync(address, default)).State.LocalRun?.Pending);
        Assert.NotNull(await ReadReminderAsync(host, grain));

        await lease.ReleaseAsync();
        await TickAsync(grain, clock);
        Assert.False(await descriptor.ExistsAsync());
        Assert.False(await Blob(host, address, $"{stem}/receipts/000000").ExistsAsync());
        var remaining = payload.GetParentBlobContainerClient().GetBlobsAsync(
            traits: BlobTraits.None, states: BlobStates.Uncommitted, prefix: payload.Name, cancellationToken: default);
        await foreach (var blob in remaining)
            Assert.Fail($"Uncommitted payload {blob.Name} remains after cleanup.");
        var local = (await host.EventStore.ReadStateAsync(address, default)).State.LocalRun!;
        Assert.Null(local.Pending);
        Assert.Empty(local.OpenSteps);
        Assert.Null(await ReadReminderAsync(host, grain));
        Assert.Equal(adoptedBytes, await host.Bodies.ReadContentAsync(address, adoptedRef, default));
        Assert.Contains(await ReadEventsAsync(grain), e => e.Artifact?.Content?.ContentId == adoptedRef.ContentId);
        using var runner = TestMembers.Client(host, caller: TestConversationReadAuth.Runner);
        var raw = await runner.GetAsync($"/conversations/{address.ConversationId:D}/contents/{adoptedRef.ContentId:D}");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, raw.StatusCode);
        Assert.Equal(5, (await grain.ReadAfterAsync(0)).EventJson.Length);
    }

    private static async Task<LocalRunFactReceipt> AppendFactAsync(IConversationGrain grain, ConversationAddress address,
        Guid runId, int ordinal, LocalRunFact fact)
    {
        var extracted = ExtractFact(address, runId, ordinal, fact);
        foreach (var chunk in Chunks(extracted))
        {
            var staged = await grain.StageLocalRunFactChunkAsync(chunk);
            Assert.True(staged.Outcome == LocalRunFactWriteOutcome.Accepted, staged.Reason);
            Assert.Null(staged.ReceiptJson);
        }
        return AcceptedReceipt(await grain.AppendLocalRunFactAsync(IngressJson(extracted.Command)));
    }

    private static async Task AssertStageRejectedAsync(IConversationGrain grain, ConversationAddress address, Guid runId,
        int ordinal, LocalRunFact fact, LocalRunFactWriteOutcome outcome)
    {
        var chunk = Assert.Single(Chunks(ExtractFact(address, runId, ordinal, fact)));
        Assert.Equal(outcome, (await grain.StageLocalRunFactChunkAsync(chunk)).Outcome);
    }

    private static async Task StageAndAppendAsync(IConversationGrain grain, LocalRunFactChunkInput chunk)
    {
        var staged = await grain.StageLocalRunFactChunkAsync(chunk);
        Assert.True(staged.Outcome == LocalRunFactWriteOutcome.Accepted, staged.Reason);
        AcceptedReceipt(await grain.AppendLocalRunFactAsync(chunk.IngressJson));
    }

    private static LocalRunFactReceipt AcceptedReceipt(LocalRunFactWriteResult result)
    {
        Assert.True(result.Outcome == LocalRunFactWriteOutcome.Accepted, result.Reason);
        Assert.NotNull(result.ReceiptJson);
        return Assert.IsType<LocalRunFactReceipt>(JsonSerializer.Deserialize(result.ReceiptJson, Json.LocalRunFactReceipt));
    }

    private static ConversationIngressExtraction<AppendLocalRunFactIngress> ExtractFact(ConversationAddress address,
        Guid runId, int ordinal, LocalRunFact fact) =>
        ConversationIngressBodies.AppendLocalRunFact(new(address.ConversationId, runId, ordinal, fact))!;

    private static IEnumerable<LocalRunFactChunkInput> Chunks(ConversationIngressExtraction<AppendLocalRunFactIngress> extracted) =>
        extracted.Bodies.SelectMany(ConversationBodies.Chunks)
            .Select(chunk => new LocalRunFactChunkInput(IngressJson(extracted.Command), chunk.Index, chunk.Count, chunk.Bytes.ToArray()));

    private static string IngressJson(AppendLocalRunFactIngress command) =>
        JsonSerializer.Serialize(command, ConversationContractsJsonContext.StrictLocalRun.AppendLocalRunFactIngress);

    private static AppendLocalRunFactIngress ReadIngress(LocalRunFactChunkInput chunk) =>
        JsonSerializer.Deserialize(chunk.IngressJson, ConversationContractsJsonContext.StrictLocalRun.AppendLocalRunFactIngress)!;

    private static (LocalRunFactChunkInput Chunk, MissionContentReference Reference) Output(ConversationAddress address,
        Guid runId, int ordinal, string name, byte[] bytes)
    {
        var stepHash = ConversationBodies.Sha256Hex(Encoding.UTF8.GetBytes(StepKey));
        var relative = $"outputs/{stepHash}/1/{name}";
        var content = new MissionContentReference(
            ConversationDeterministicIds.Body(runId, "mission-content/" + MissionProducedFiles.OutputPathSlot(relative)),
            bytes.Length, ConversationBodies.Sha256Hex(bytes), "application/octet-stream", MissionContentKind.Output);
        var header = new LocalRunFactHeader(LocalRunFactKind.Output, 1, RelativePath: relative, BodyDescriptor: new(Output: content));
        return (new(IngressJson(new(address.ConversationId, runId, ordinal, header)), 0,
            ConversationBodyLimits.ChunkCount(bytes.Length), bytes[..Math.Min(bytes.Length, ConversationBodyLimits.ChunkBytes)]), content);
    }

    private static BlockBlobClient Blob(ConversationHostInstance host, ConversationAddress address, string tail) =>
        host.Services.GetRequiredService<BlobServiceClient>().GetBlobContainerClient("forgeconversationartifacts")
            .GetBlockBlobClient($"{Uri.EscapeDataString(address.TenantId)}/{address.ConversationId:N}/{tail}");

    private static DurableMissionLaunch ExecLaunch() => TestLaunches.Launch(MissionHandsProfile.NoHands, expertMarkdown: """
        ---
        name: Researcher
        kind: exec
        command: echo
        inputKeys: [{task: string}]
        outputKeys: [{echoed: string}]
        input: task
        output: answer
        ---
        Echo the task.
        """);
}
