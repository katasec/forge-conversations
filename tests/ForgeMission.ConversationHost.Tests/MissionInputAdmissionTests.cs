using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>Cloud Azurite admission proof through real ingress, Blob, grain receipts and outbox.
/// The dispatcher is the existing test seam; no test claims Runner execution.</summary>
[Collection("Azurite")]
public sealed class MissionInputAdmissionTests(AzuriteFixture fixture)
{
    private static ConversationContractsJsonContext Json => ConversationContractsJsonContext.StrictMissionInputs;

    [Theory]
    [InlineData(0)]
    [InlineData(2 * ConversationBodyLimits.ChunkBytes + 17)]
    public async Task BinaryAdmission_ExactRetryAndFreshHostPreserveCanonicalContent(int length)
    {
        var commandId = Guid.NewGuid();
        var bytes = Enumerable.Range(0, length).Select(index => (byte)(index % 256)).ToArray();
        var reference = Content(commandId, "task", bytes);
        Guid conversation;
        SubmitMissionTurnResponse accepted;
        await using (var host = await fixture.StartHostAsync())
        {
            conversation = await CreateAsync(host);
            await StageAllAsync(host, conversation, commandId, "task", reference, bytes);
            using var client = TestMembers.Client(host);
            var route = $"/conversations/{conversation:D}/contents/{reference.ContentId:D}";
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync(route)).StatusCode);
            Assert.Equal(BodyCommitOutcome.Committed, await host.Bodies.CommitContentAsync(TestMembers.Address(conversation),
                commandId, "input/task", reference, default));
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync(route)).StatusCode);
            var request = Turn(conversation, commandId, new([], new() { ["task"] = reference }));
            accepted = Accepted(await SubmitAsync(host, request));
            using var response = await client.GetAsync(route);
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(reference.ByteLength, response.Content.Headers.ContentLength);
            Assert.Equal(reference.ContentType, response.Content.Headers.ContentType!.ToString());
            Assert.Equal($"\"sha256:{reference.Sha256}\"", response.Headers.ETag!.Tag);
            Assert.Equal(reference.ContentId.ToString("D"), Assert.Single(response.Headers.GetValues("X-Forge-Content-Id")));
            Assert.Equal(reference.Sha256, Assert.Single(response.Headers.GetValues("X-Forge-Content-Sha256")));
            using var foreign = TestMembers.Client(host, TestMembers.Other);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await foreign.GetAsync(route)).StatusCode);
            using var anonymous = new HttpClient { BaseAddress = host.BaseAddress };
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await anonymous.GetAsync(route)).StatusCode);
            Assert.Equal(accepted, Accepted(await SubmitAsync(host, request)));
            var sent = Assert.Single(host.Dispatcher.Sent).Command;
            Assert.True(ConversationBodies.Same(sent.Goal, sent.NamedInputs));
            Assert.Null(sent.Workspace);
            var canonical = JsonSerializer.Deserialize(await host.Bodies.ReadAsync(TestMembers.Address(conversation),
                sent.NamedInputs!, default), Json.MissionNamedInputs)!;
            Assert.Equal(reference, canonical.Artifacts["task"]);
            var receipt = await host.EventStore.FindByEventIdAsync(TestMembers.Address(conversation), commandId, default);
            var stored = JsonSerializer.Deserialize(receipt!.AcceptedCommandJson!, Json.ConversationCommand)!;
            Assert.Equal(sent.NamedInputs, stored.NamedInputs);
            Assert.Equal(bytes, await fixture.BodyStore().ReadContentAsync(TestMembers.Address(conversation), reference, default));
            var completed = new ConversationProgress(Guid.NewGuid(), conversation, accepted.TurnAttemptId,
                ConversationEventKind.RunStatus, ConversationParticipant.Forge, null, null, null, null, null, null, null,
                ConversationRunStatus.Completed, DateTimeOffset.UtcNow);
            await host.GetConversationGrain(TestMembers.Address(conversation)).RecordProgressAsync(
                new(JsonSerializer.Serialize(completed, Json.ConversationProgress)));
            Assert.Equal(bytes, await client.GetByteArrayAsync(route));
        }
        await using var fresh = await fixture.StartHostAsync();
        Assert.Equal(accepted, Accepted(await SubmitAsync(fresh,
            Turn(conversation, commandId, new([], new() { ["task"] = reference })))));
        Assert.Empty(fresh.Dispatcher.Sent);
        using var freshClient = TestMembers.Client(fresh);
        Assert.Equal(bytes, await freshClient.GetByteArrayAsync($"/conversations/{conversation:D}/contents/{reference.ContentId:D}"));
        var blob = new Azure.Storage.Blobs.BlobServiceClient(fixture.ConnectionString)
            .GetBlobContainerClient("forgeconversationartifacts")
            .GetBlobClient($"{TestMembers.Tenant}/{conversation:N}/contents/{reference.ContentId:N}/payload");
        await blob.DeleteAsync();
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable,
            (await freshClient.GetAsync($"/conversations/{conversation:D}/contents/{reference.ContentId:D}")).StatusCode);
    }

    [Fact]
    public async Task StringOnlyEmptyValue_IsAdmittedAndTextRetainsItsOriginalGoal()
    {
        await using var host = await fixture.StartHostAsync();
        var namedConversation = await CreateAsync(host);
        Assert.Equal(202, (await SubmitAsync(host, Turn(namedConversation, Guid.NewGuid(),
            new(new() { ["task"] = "" }, [])))).Status);
        var textConversation = await CreateAsync(host);
        Assert.Equal(202, (await SubmitAsync(host, new(textConversation, Guid.NewGuid(), "ordinary text"))).Status);
        var text = host.Dispatcher.Sent.Single(item => item.Address.ConversationId == textConversation).Command;
        Assert.False(ConversationBodies.Same(text.NamedInputs, text.Goal));
        Assert.Equal("ordinary text", await host.Bodies.ReadAsync(TestMembers.Address(textConversation), text.Goal, default));
        var normalized = JsonSerializer.Deserialize(await host.Bodies.ReadAsync(TestMembers.Address(textConversation),
            text.NamedInputs!, default), Json.MissionNamedInputs)!;
        Assert.Equal("ordinary text", normalized.Strings["task"]);
    }

    [Fact]
    public async Task ForeignOrUnknownConversation_StagesNoBytes()
    {
        await using var host = await fixture.StartHostAsync();
        var conversation = await CreateAsync(host);
        var command = Guid.NewGuid();
        var reference = Content(command, "task", [255]);
        var foreign = await StageAsync(host, conversation, command, "input/task", reference, 0, 1, new byte[] { 255 }, Guid.NewGuid());
        Assert.Equal(404, foreign.Status);
        Assert.Equal(404, (await StageAsync(host, Guid.NewGuid(), command, "input/task", reference, 0, 1, new byte[] { 255 })).Status);
        Assert.Equal(BodyCommitOutcome.Incomplete, await fixture.BodyStore().CommitContentAsync(
            TestMembers.Address(conversation), command, "input/task", reference, default));
        Assert.Empty(host.Dispatcher.Sent);
    }

    [Theory]
    [InlineData("identity", 400)]
    [InlineData("slot", 400)]
    [InlineData("sequence", 400)]
    [InlineData("kind", 400)]
    [InlineData("hash", 400)]
    [InlineData("media", 400)]
    [InlineData("size", 413)]
    [InlineData("descriptor", 413)]
    public async Task InvalidStage_IsRejectedBeforeAdmission(string fault, int status)
    {
        await using var host = await fixture.StartHostAsync();
        var conversation = await CreateAsync(host);
        var command = Guid.NewGuid();
        var reference = Content(command, "task", [255]);
        reference = fault switch
        {
            "identity" => reference with { ContentId = Guid.NewGuid() },
            "kind" => reference with { Kind = MissionContentKind.Output },
            "hash" => reference with { Sha256 = "invalid" },
            "media" => reference with { ContentType = "invalid\r\nmedia" },
            "size" => reference with { ByteLength = MissionContentLimits.MaxContentBytes + 1L },
            "descriptor" => reference with { ContentType = new('x', MissionContentLimits.MaxDescriptorBytes) },
            _ => reference,
        };
        Assert.Equal(status, (await StageAsync(host, conversation, command, fault == "slot" ? "input/../task" : "input/task",
            reference, 0, fault == "sequence" ? 2 : 1, new byte[] { 255 })).Status);
        Assert.Empty(host.Dispatcher.Sent);
        Assert.Null(await host.EventStore.FindByEventIdAsync(TestMembers.Address(conversation), command, default));
    }

    [Fact]
    public async Task ChangedStageBytesOrDescriptor_ConflictAndLeaveOriginalContent()
    {
        await using var host = await fixture.StartHostAsync();
        var conversation = await CreateAsync(host);
        var command = Guid.NewGuid();
        var reference = Content(command, "task", [255]);
        await StageAllAsync(host, conversation, command, "task", reference, [255]);
        Assert.Equal(202, (await StageAsync(host, conversation, command, "input/task", reference, 0, 1, new byte[] { 255 })).Status);
        Assert.Equal(409, (await StageAsync(host, conversation, command, "input/task", reference, 0, 1, new byte[] { 254 })).Status);
        Assert.Equal(409, (await StageAsync(host, conversation, command, "input/task",
            reference with { ContentType = "image/png" }, 0, 1, new byte[] { 255 })).Status);
        Assert.Equal(202, (await SubmitAsync(host, Turn(conversation, command, new([], new() { ["task"] = reference })))).Status);
        Assert.Equal(new byte[] { 255 }, await fixture.BodyStore().ReadContentAsync(TestMembers.Address(conversation), reference, default));
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("foreignOwner")]
    [InlineData("descriptor")]
    [InlineData("undeclared")]
    [InlineData("reserved")]
    [InlineData("crossMap")]
    [InlineData("nullMaps")]
    [InlineData("nullValue")]
    [InlineData("count")]
    [InlineData("aggregate")]
    [InlineData("descriptorEnvelope")]
    [InlineData("jsonSize")]
    public async Task InvalidNamedInputs_CreateNoReceiptOrDispatch(string fault)
    {
        await using var host = await fixture.StartHostAsync();
        var conversation = await CreateAsync(host);
        var command = Guid.NewGuid();
        var reference = Content(command, "task", [255]);
        var inputs = new MissionNamedInputs(new() { ["task"] = "work" }, []);
        if (fault is "incomplete" or "foreignOwner" or "descriptor")
        {
            var owner = fault == "foreignOwner" ? Guid.NewGuid() : command;
            reference = Content(owner, "task", [255]);
            if (fault != "incomplete")
                await StageAllAsync(host, conversation, owner, "task", reference, [255]);
            inputs = new([], new() { ["task"] = fault == "descriptor" ? reference with { ContentType = "image/png" } : reference });
        }
        inputs = fault switch
        {
            "undeclared" => inputs with { Strings = new() { ["task"] = "work", ["undeclared"] = "x" } },
            "reserved" => inputs with { Strings = new() { ["task"] = "work", ["apiKey"] = "x" } },
            "crossMap" => inputs with { Artifacts = new() { ["task"] = reference } },
            "nullMaps" => new(null!, []),
            "nullValue" => new(new() { ["task"] = null! }, []),
            "count" => new(Enumerable.Range(0, 33).ToDictionary(index => "input" + index, _ => "x"), []),
            "aggregate" => inputs with { Artifacts = new() { ["source_file"] = reference with { ByteLength = MissionContentLimits.MaxInputBytes },
                ["alternate"] = reference with { ByteLength = 1 } } },
            "descriptorEnvelope" => inputs with { Artifacts = new() { ["source_file"] = reference with {
                ContentType = new('x', MissionContentLimits.MaxDescriptorBytes) } } },
            _ => inputs,
        };
        // The incoming text fits the body cap; its normalized named-input JSON does not.
        // An already oversized ingress body is rejected by the edge before chunk transport.
        var request = fault == "jsonSize"
            ? new SubmitMissionTurnRequest(conversation, command, new('x', ConversationBodyLimits.MaxBodyBytes))
            : Turn(conversation, command, inputs);
        var result = await SubmitAsync(host, request);
        Assert.Equal(400, result.Status);
        Assert.Equal("invalidRequest", result.Error!.Code);
        Assert.Empty(host.Dispatcher.Sent);
        Assert.Null(await host.EventStore.FindByEventIdAsync(TestMembers.Address(conversation), command, default));
    }

    [Theory]
    [InlineData("{\"strings\":{\"task\":\"first\",\"task\":\"second\"},\"artifacts\":{}}")]
    [InlineData("{\"strings\":{},\"strings\":{\"task\":\"x\"},\"artifacts\":{}}")]
    [InlineData("{malformed")]
    public async Task InvalidStoredJson_CreateNoReceiptOrDispatch(string json)
    {
        await using var host = await fixture.StartHostAsync();
        var conversation = await CreateAsync(host);
        var command = Guid.NewGuid();
        var body = ConversationBodies.Create(command, ConversationBodyFields.MissionInputs, json);
        await StageBodyAsync(host, conversation, body);
        var reply = await host.Commands.SubmitMissionTurnAsync(TestMembers.Owner,
            new(conversation, command, null, body.Reference));
        Assert.Equal(400, reply.Status);
        Assert.Empty(host.Dispatcher.Sent);
        Assert.Null(await host.EventStore.FindByEventIdAsync(TestMembers.Address(conversation), command, default));
    }

    [Fact]
    public async Task BothNeitherWorkspaceOrActiveTurn_CannotDispatchAnotherCommand()
    {
        await using var host = await fixture.StartHostAsync();
        var conversation = await CreateAsync(host);
        var command = Guid.NewGuid();
        var text = ConversationBodies.Create(command, ConversationBodyFields.Text, "work");
        foreach (var ingress in new SubmitMissionTurnIngress[]
        {
            new(conversation, command, null), new(conversation, command, text.Reference, text.Reference),
            new(conversation, command, text.Reference, Workspace: text.Reference),
        })
            Assert.Equal(400, (await host.Commands.SubmitMissionTurnAsync(TestMembers.Owner, ingress)).Status);
        Assert.Empty(host.Dispatcher.Sent);
        Assert.Equal(202, (await SubmitAsync(host, Turn(conversation, command, new(new() { ["task"] = "work" }, [])))).Status);
        Assert.Equal(409, (await SubmitAsync(host, Turn(conversation, Guid.NewGuid(), new(new() { ["task"] = "other" }, [])))).Status);
        Assert.Single(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task ChangedDuplicateAndCompetingCanonicalBody_ConflictBeforeTransition()
    {
        await using var host = await fixture.StartHostAsync();
        var conversation = await CreateAsync(host);
        var command = Guid.NewGuid();
        Assert.Equal(202, (await SubmitAsync(host, new(conversation, command, "original"))).Status);
        Assert.Equal(409, (await SubmitAsync(host, new(conversation, command, "changed"))).Status);
        var other = await CreateAsync(host);
        var competingId = Guid.NewGuid();
        var competing = ConversationBodies.Create(competingId, ConversationBodyFields.MissionInputs,
            JsonSerializer.Serialize(new MissionNamedInputs(new() { ["task"] = "different" }, []), Json.MissionNamedInputs));
        await StageBodyAsync(host, other, competing);
        Assert.Equal(BodyCommitOutcome.Committed, (await host.Bodies.CommitAsync(TestMembers.Address(other), competing.Reference, default)).Outcome);
        var rejected = await SubmitAsync(host, new(other, competingId, "ordinary text"));
        Assert.Equal(409, rejected.Status);
        Assert.Equal("commandConflict", rejected.Error!.Code);
        Assert.Null(await host.EventStore.FindByEventIdAsync(TestMembers.Address(other), competingId, default));
        Assert.Single(host.Dispatcher.Sent);
    }

    [Fact]
    public async Task RetryAndLostDispatch_PreserveOriginalArtifactOwnershipAndCommand()
    {
        await using var host = await fixture.StartHostAsync();
        var conversation = await CreateAsync(host);
        var command = Guid.NewGuid();
        var reference = Content(command, "task", [255]);
        await StageAllAsync(host, conversation, command, "task", reference, [255]);
        var request = Turn(conversation, command, new([], new() { ["task"] = reference }));
        host.Dispatcher.FailNextSend = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SubmitAsync(host, request));
        var address = TestMembers.Address(conversation);
        Assert.Single((await host.EventStore.ReadStateAsync(address, default)).State.OwedDispatches);
        var accepted = Accepted(await SubmitAsync(host, request));
        var original = Assert.Single(host.Dispatcher.Sent).Command;
        var grain = host.GetConversationGrain(address);
        var completed = new ConversationProgress(Guid.NewGuid(), conversation, accepted.TurnAttemptId,
            ConversationEventKind.RunStatus, ConversationParticipant.Forge, null, null, null, null, null, null, null,
            ConversationRunStatus.Failed, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new(JsonSerializer.Serialize(completed, Json.ConversationProgress)));
        // A new retry id cannot own the original deterministic artifact identity.
        var retry = await host.Commands.RetryMissionTurnAsync(TestMembers.Owner, new(conversation, accepted.TurnId, Guid.NewGuid()));
        Assert.Equal(202, retry.Status);
        var retried = host.Dispatcher.Sent[^1].Command;
        Assert.Equal(original.Goal, retried.Goal);
        Assert.Equal(original.NamedInputs, retried.NamedInputs);
        Assert.Equal(original.Workspace, retried.Workspace);
        Assert.NotEqual(original.CommandId, retried.CommandId);
        Assert.Equal(reference, JsonSerializer.Deserialize(await host.Bodies.ReadAsync(address, retried.NamedInputs!, default),
            Json.MissionNamedInputs)!.Artifacts["task"]);
        Assert.Empty((await host.EventStore.ReadStateAsync(address, default)).State.OwedDispatches);
    }

    private static async Task<Guid> CreateAsync(ConversationHostInstance host)
    {
        var launch = TestLaunches.Launch(MissionHandsProfile.NoHands);
        var expert = launch.Package!.ResolvedExperts.Single();
        var markdown = expert.ExpertMarkdown.Replace("input: task", "input: task\ninputs: [task, source_file, alternate]");
        var resolved = expert with { ExpertMarkdown = markdown, LockHash = TestLaunches.Hash(markdown) };
        var package = launch.Package with { ResolvedExperts = [resolved] };
        var core = new DurableMissionPackageInput(package.FormatVersion, "", package.MissionSource, package.RootMissionName,
            package.RootInputName, [new(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        launch = launch with { Package = package with { PackageHash = DurableMissionPackageValidator.ComputeHash(core) } };
        var reply = await host.Commands.CreateMissionConversationAsync(TestMembers.Owner, new(Guid.NewGuid(), Guid.NewGuid(), launch));
        Assert.Equal(201, reply.Status);
        return InMemoryIngress.Body(reply, Json.CreateMissionConversationResponse).ConversationId;
    }

    private static SubmitMissionTurnRequest Turn(Guid conversation, Guid command, MissionNamedInputs inputs) =>
        new(conversation, command, null, inputs, null);

    private static Task<ConversationReply> SubmitAsync(ConversationHostInstance host, SubmitMissionTurnRequest request) =>
        new InMemoryIngress(host).SendAsync(ConversationMessageNames.SubmitMissionTurn, request, Json.SubmitMissionTurnRequest);

    private static SubmitMissionTurnResponse Accepted(ConversationReply reply)
    {
        Assert.Equal(202, reply.Status);
        return InMemoryIngress.Body(reply, Json.SubmitMissionTurnResponse);
    }

    private static MissionContentReference Content(Guid owner, string name, byte[] bytes) =>
        new(ConversationDeterministicIds.Body(owner, "mission-content/input/" + name), bytes.Length,
            ConversationBodies.Sha256Hex(bytes), "application/octet-stream", MissionContentKind.Input);

    private static async Task StageAllAsync(ConversationHostInstance host, Guid conversation, Guid command,
        string name, MissionContentReference reference, byte[] bytes)
    {
        var count = ConversationBodyLimits.ChunkCount(bytes.Length);
        for (var index = count - 1; index >= 0; index--)
            Assert.Equal(202, (await StageAsync(host, conversation, command, "input/" + name, reference, index, count,
                bytes.AsMemory(index * ConversationBodyLimits.ChunkBytes, ConversationBodyLimits.ChunkLength(bytes.Length, index)))).Status);
    }

    private static async Task<ConversationReply> StageAsync(ConversationHostInstance host, Guid conversation, Guid owner,
        string slot, MissionContentReference reference, int index, int count, ReadOnlyMemory<byte> bytes, Guid? member = null)
    {
        var properties = new Dictionary<string, object>
        {
            [ConversationBusProperties.MemberId] = (member ?? TestMembers.Owner).ToString(),
            [MissionContentChunkProperties.MessageKind] = MissionContentChunkProperties.ContentChunk,
            [MissionContentChunkProperties.ConversationId] = conversation.ToString(),
            [MissionContentChunkProperties.OwnerCommandId] = owner.ToString(), [MissionContentChunkProperties.Slot] = slot,
            [MissionContentChunkProperties.ContentId] = reference.ContentId.ToString(),
            [MissionContentChunkProperties.ContentBytes] = reference.ByteLength,
            [MissionContentChunkProperties.ContentSha256] = reference.Sha256,
            [MissionContentChunkProperties.ContentType] = reference.ContentType,
            [MissionContentChunkProperties.ContentKind] = reference.Kind == MissionContentKind.Input ? "input" : "output",
            [MissionContentChunkProperties.ChunkIndex] = index, [MissionContentChunkProperties.ChunkCount] = count,
        };
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromBytes(bytes),
            messageId: Guid.NewGuid().ToString(), replyToSessionId: Guid.NewGuid().ToString(), properties: properties);
        return (await new InMemoryIngress(host).SendRawAsync(message)).Reply!;
    }

    private static async Task StageBodyAsync(ConversationHostInstance host, Guid conversation, ConversationBody body)
    {
        foreach (var chunk in ConversationBodies.Chunks(body))
            await host.Bodies.StageAsync(TestMembers.Address(conversation), body.Reference.BodyId, chunk.Index, chunk.Bytes, default);
    }
}
