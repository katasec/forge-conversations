using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Grain-level integration tests against real Azurite (Phase 43.16 Task 4). Each test uses a
/// fresh, unique tenant/conversation/run ID and starts a second Host/Silo against the same
/// Azurite endpoint to prove reactivation/replay rather than reading in-memory state.
/// </summary>
[Collection("Azurite")]
public class ConversationGrainTests(AzuriteFixture fixture)
{
    private static ConversationAddress NewAddress() => new("dev", Guid.NewGuid());

    private static string SerializeCommand(ConversationCommand command)
        => JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand);

    private static string SerializeProgress(ConversationProgress progress)
        => JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress);

    private static List<ConversationEvent> DeserializeEvents(ConversationEventBatch batch)
        => [.. batch.EventJson.Select(json =>
            JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)!)];

    private static ConversationSnapshot DeserializeSnapshot(ConversationSnapshotResult result)
        => JsonSerializer.Deserialize(result.SnapshotJson, ConversationContractsJsonContext.Default.ConversationSnapshot)!;

    private static async Task<ConversationCommandAcceptance> AcceptStartCommandAsync(
        IConversationGrain grain, ConversationAddress address, Guid runId, string goal = "goal")
    {
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", goal, [], null);
        var result = await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));
        Assert.Equal(ConversationCommandOutcome.Accepted, result.Outcome);
        return result.Acceptance!;
    }

    private static DurableMissionLaunch DurableLaunch(MissionHandsProfile profile) =>
        DurableLaunch(profile, Guid.NewGuid(), "experts/Researcher/expert.md");

    /// <summary>Builds a launch whose identity and package content are both caller-controlled, so
    /// a test can produce two launches that differ ONLY deep inside the frozen package while both
    /// stay admissible. <paramref name="lockPath"/> is validated for shape only but is hashed into
    /// the package, so varying it yields a valid launch that is not the same immutable value.</summary>
    private static DurableMissionLaunch DurableLaunch(MissionHandsProfile profile, Guid missionVersionId, string lockPath)
    {
        const string source = "mission Durable(task) = {\n    Researcher\n}\n";
        const string expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\nrole: agent\n---\n{{task}}";
        var resolved = new DurableResolvedExpert("Researcher", "inline", lockPath, Hash(expert), expert);
        var packageInput = new DurableMissionPackageInput(1, "", source, "Durable", "task", [
            new DurableResolvedExpertInput(resolved.Name, resolved.LockSource, resolved.LockPath, resolved.LockHash, resolved.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(packageInput), source,
            "Durable", "task", [resolved]);
        const string definition = "mission Example";
        return new DurableMissionLaunch(missionVersionId, 1, Hash(definition), definition, profile, package);
    }

    private static MissionHandsJsonInput AttachInput(AttachMissionHandsRequest request) =>
        new(JsonSerializer.Serialize(request, ConversationContractsJsonContext.Default.AttachMissionHandsRequest));

    // ── Pinned-launch comparison: the whole immutable value, not a field subset ─────────────
    // These three cover the Host's comparison call sites through their real grain paths. Every
    // pinned launch is stored serialized, so each comparison is a fresh instance against a
    // deserialized one — the case a generated record comparer gets wrong, because
    // DurableMissionPackage.ResolvedExperts is an array compared by reference.

    [Fact]
    public async Task GenericHands_AttachmentRejectsALaunchThatDiffersOnlyInsideTheFrozenPackage()
    {
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        var runId = Guid.NewGuid();
        var launch = DurableLaunch(MissionHandsProfile.ProjectWorkspace);
        // Same version identity, definition, hash and profile — the only difference is package
        // content, which is exactly what a field-subset comparison would wave through.
        var repackaged = DurableLaunch(MissionHandsProfile.ProjectWorkspace, launch.MissionVersionId, "experts/Researcher/other.md");
        Assert.Equal(launch.MissionVersionId, repackaged.MissionVersionId);
        Assert.Equal(launch.DefinitionHash, repackaged.DefinitionHash);
        Assert.Equal(launch.Profile, repackaged.Profile);
        Assert.NotEqual(launch.Package!.PackageHash, repackaged.Package!.PackageHash);

        var genericStart = new ConversationCommand(Guid.NewGuid(), address.ConversationId, runId,
            ConversationCommandKind.StartMission, "Durable", "goal", [], null, Launch: launch);
        Assert.Equal(ConversationCommandOutcome.Accepted,
            (await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(genericStart)))).Outcome);

        var pinning = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.True((await grain.AttachMissionHandsAsync(AttachInput(pinning))).Accepted);

        // Admissible on its own, but not the pinned value.
        var mismatched = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), repackaged);
        Assert.False((await grain.AttachMissionHandsAsync(AttachInput(mismatched))).Accepted);

        // An independently constructed, value-equal launch still re-attaches: comparison is
        // structural, so a distinct ResolvedExperts array instance is still the same launch.
        var equalInstance = DurableLaunch(MissionHandsProfile.ProjectWorkspace, launch.MissionVersionId, "experts/Researcher/expert.md");
        Assert.NotSame(launch.Package.ResolvedExperts, equalInstance.Package!.ResolvedExperts);
        var reattach = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), equalInstance);
        Assert.True((await grain.AttachMissionHandsAsync(AttachInput(reattach))).Accepted);
    }

    [Fact]
    public async Task GenericHands_ProgressPauseIsRejected_WhenThePinnedHandsLaunchIsNotTheDispatchedLaunch()
    {
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        var runId = Guid.NewGuid();
        var dispatched = DurableLaunch(MissionHandsProfile.ProjectWorkspace);
        var repackaged = DurableLaunch(MissionHandsProfile.ProjectWorkspace, dispatched.MissionVersionId, "experts/Researcher/other.md");
        var genericStart = new ConversationCommand(Guid.NewGuid(), address.ConversationId, runId,
            ConversationCommandKind.StartMission, "Durable", "goal", [], null, Launch: dispatched);
        Assert.Equal(ConversationCommandOutcome.Accepted,
            (await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(genericStart)))).Outcome);

        // Nothing is pinned for hands yet, so this first attachment sets the pinned hands launch
        // to a value that is not the dispatched command's launch.
        var attachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), repackaged);
        Assert.True((await grain.AttachMissionHandsAsync(AttachInput(attachment))).Accepted);

        var turnAttemptId = genericStart.CommandId;
        var request = new MissionToolRequest(ConversationDeterministicIds.MissionHandsRequest(address.ConversationId, turnAttemptId, 0),
            address.ConversationId, turnAttemptId, "root", "agent", "call", "read", JsonDocument.Parse("{}").RootElement.Clone());
        var pause = new ConversationProgress(request.ToolRequestId, address.ConversationId, runId,
            ConversationEventKind.MissionHandsRequested, ConversationParticipant.Forge, 1, null, null, null,
            null, null, null, null, DateTimeOffset.UtcNow, request, "opaque-continuation");
        // Correctly correlated by attempt ID, and refused purely on the launch comparison.
        Assert.Equal(ConversationProgressOutcome.Rejected,
            (await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(pause)))).Outcome);
    }

    [Fact]
    public async Task GenericHands_NullPackageLaunchIsOnlyEverTheSameAsAnotherNullPackageLaunch()
    {
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        var runId = Guid.NewGuid();
        var packaged = DurableLaunch(MissionHandsProfile.ProjectWorkspace);
        // Schema-4 shape: attachable for historic read/reconnect, but carries no frozen package.
        var schemaFour = packaged with { Package = null };
        var genericStart = new ConversationCommand(Guid.NewGuid(), address.ConversationId, runId,
            ConversationCommandKind.StartMission, "Durable", "goal", [], null, Launch: packaged);
        Assert.Equal(ConversationCommandOutcome.Accepted,
            (await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(genericStart)))).Outcome);

        var pinning = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), schemaFour);
        Assert.True((await grain.AttachMissionHandsAsync(AttachInput(pinning))).Accepted);

        // Null package versus null package is the same launch.
        var sameShape = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(),
            packaged with { Package = null });
        Assert.True((await grain.AttachMissionHandsAsync(AttachInput(sameShape))).Accepted);

        // A package-bearing launch is never the same value as the pinned schema-4 one, even
        // though every other field matches.
        var nowPackaged = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), packaged);
        Assert.False((await grain.AttachMissionHandsAsync(AttachInput(nowPackaged))).Accepted);
    }

    [Fact]
    public async Task GenericHands_UsesCanonicalConversationSequence_AndAcceptsOneCorrelatedResult()
    {
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        var runId = Guid.NewGuid();
        var launch = DurableLaunch(MissionHandsProfile.ProjectWorkspace);
        var genericStart = new ConversationCommand(Guid.NewGuid(), address.ConversationId, runId,
            ConversationCommandKind.StartMission, "Durable", "goal", [], null, Launch: launch);
        Assert.Equal(ConversationCommandOutcome.Accepted,
            (await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(genericStart)))).Outcome);
        var invalidLaunch = launch with { DefinitionHash = "sha256:deadbeef" };
        var invalidAttachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), invalidLaunch);
        Assert.False((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            invalidAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
        var firstAttachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            firstAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
        Assert.True((await grain.DetachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new DetachMissionHandsRequest(address.ConversationId, firstAttachment.AttachmentId),
            ConversationContractsJsonContext.Default.DetachMissionHandsRequest)))).Accepted);

        var turnAttemptId = genericStart.CommandId;
        var request = new MissionToolRequest(ConversationDeterministicIds.MissionHandsRequest(address.ConversationId, turnAttemptId, 0),
            address.ConversationId, turnAttemptId, "root", "agent", "call", "read", JsonDocument.Parse("{}").RootElement.Clone());
        var forgedRequest = request with { ToolRequestId = Guid.NewGuid(), TurnAttemptId = Guid.NewGuid() };
        var forgedPause = new ConversationProgress(forgedRequest.ToolRequestId, address.ConversationId, runId,
            ConversationEventKind.MissionHandsRequested, ConversationParticipant.Forge, 1, null, null, null,
            null, null, null, null, DateTimeOffset.UtcNow, forgedRequest, "opaque-continuation");
        Assert.Equal(ConversationProgressOutcome.Rejected,
            (await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(forgedPause)))).Outcome);
        // This is the Worker queue fact, not a direct Host-private request. Host accepts it only
        // because its attempt ID is the generic start command it dispatched.
        var workerPause = new ConversationProgress(request.ToolRequestId, address.ConversationId, runId,
            ConversationEventKind.MissionHandsRequested, ConversationParticipant.Forge, 1, null, null, null,
            null, null, null, null, DateTimeOffset.UtcNow, request, "opaque-continuation");
        var awaiting = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(workerPause)));
        Assert.Equal(ConversationProgressOutcome.Appended, awaiting.Outcome);
        Assert.Equal(4, awaiting.Sequence);

        var freshAttachment = firstAttachment with { AttachmentId = Guid.NewGuid(), ApplicationSessionId = Guid.NewGuid() };
        Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            freshAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
        var work = await grain.GetMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new GetMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest)));
        var workItem = JsonSerializer.Deserialize(work.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!;
        Assert.True(work.Accepted);
        Assert.NotNull(workItem.Request);
        Assert.Equal(request.ToolRequestId, workItem.Request!.ToolRequestId);
        Assert.Equal(request.TurnAttemptId, workItem.Request.TurnAttemptId);
        Assert.Equal(request.ToolName, workItem.Request.ToolName);
        Assert.True(JsonElement.DeepEquals(request.Arguments, workItem.Request.Arguments));
        var forgedWork = await grain.GetMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new GetMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, Guid.NewGuid()),
            ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest)));
        Assert.False(forgedWork.Accepted);
        var confirmation = await grain.BeginMissionHandsConfirmationAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new BeginMissionHandsConfirmationRequest(address.ConversationId, freshAttachment.AttachmentId, request.ToolRequestId),
            ConversationContractsJsonContext.Default.BeginMissionHandsConfirmationRequest)));
        Assert.True(confirmation.Accepted);
        var awaitingConfirmation = await grain.GetMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new GetMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest)));
        Assert.Equal(MissionHandsStatus.AwaitingToolConfirmation,
            JsonSerializer.Deserialize(awaitingConfirmation.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Status);
        var claimed = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        var duplicateClaim = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.Equal(request.ToolRequestId,
            JsonSerializer.Deserialize(claimed.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request!.ToolRequestId);
        var duplicateClaimItem = JsonSerializer.Deserialize(duplicateClaim.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!;
        Assert.Equal(MissionHandsStatus.InFlight, duplicateClaimItem.Status);
        Assert.Null(duplicateClaimItem.Request);
        var result = new SubmitMissionToolResultRequest(address.ConversationId, freshAttachment.AttachmentId,
            request.TurnAttemptId, Guid.NewGuid(), request.ToolRequestId, MissionToolOutcome.Succeeded, "done", null);
        var wrongAttachment = await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            result with { AttachmentId = Guid.NewGuid() }, ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        var wrongAttempt = await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            result with { TurnAttemptId = Guid.NewGuid() }, ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        Assert.False(wrongAttachment.Accepted);
        Assert.False(wrongAttempt.Accepted);
        var accepted = await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            result, ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        var replay = await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            result, ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        Assert.True(accepted.Accepted);
        Assert.True(replay.Accepted);
        Assert.Equal(7, JsonSerializer.Deserialize(accepted.ResultJson, ConversationContractsJsonContext.Default.MissionHandsResult)!.AcceptedSequence);
        Assert.Equal(7, JsonSerializer.Deserialize(replay.ResultJson, ConversationContractsJsonContext.Default.MissionHandsResult)!.AcceptedSequence);
        var mismatchedReplay = await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            result with { Outcome = MissionToolOutcome.Failed, Reason = "altered" },
            ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        Assert.False(mismatchedReplay.Accepted);

        // The Host appends one canonical result before it emits exactly one deterministic
        // generic continuation. A replay cannot enqueue a second provider resume.
        var continuation = Assert.Single(host.Dispatcher.Sent,
            sent => sent.Command.Kind == ConversationCommandKind.ContinueAfterTool).Command;
        Assert.Equal(ConversationDeterministicIds.MissionHandsContinuation(request.ToolRequestId), continuation.CommandId);
        Assert.Equal(runId, continuation.RunId);
        Assert.Equal(launch.Package!.PackageHash, continuation.Launch!.Package!.PackageHash);
        Assert.Equal("opaque-continuation", continuation.OpaqueContinuation);
        Assert.Equal(request.ProviderToolCallId, continuation.ProviderToolCallId);

        var events = DeserializeEvents(await grain.ReadAfterAsync(0));
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L, 7L], events.Select(@event => @event.Sequence));
        Assert.Equal(ConversationEventKind.MissionHandsRequested, events[2].Kind);
        Assert.Equal(ConversationEventKind.MissionHandsAwaiting, events[3].Kind);
        Assert.Equal(ConversationEventKind.MissionHandsAwaitingToolConfirmation, events[4].Kind);
        Assert.Equal(ConversationEventKind.MissionHandsInFlight, events[5].Kind);
        Assert.Equal(ConversationEventKind.MissionHandsResult, events[6].Kind);
    }

    // The Host half of the pause -> result -> continuation chain. The runner half (pause fact
    // emitted, continuation resumed to completion) is covered by forge-runner's durable command
    // processing tests; this hand-builds the exact MissionHandsRequested fact the runner publishes.
    [Fact]
    public async Task Runner_pause_fact_host_result_dispatches_one_continuation()
    {
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        var launch = DurableLaunch(MissionHandsProfile.ProjectWorkspace);
        var projectId = Guid.NewGuid();
        Assert.Equal(ConversationCommandOutcome.Accepted, (await grain.AcceptProjectMissionContainerCreateAsync(
            new ConversationProjectMissionCreateInput(ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), projectId, "goal"))).Outcome);
        var commandId = Guid.NewGuid();
        Assert.Equal(ConversationCommandOutcome.Accepted,
            (await grain.AcceptProjectMissionRunAsync(new ConversationProjectMissionRunInput(commandId, "Durable", "input",
                JsonSerializer.Serialize(launch, ConversationContractsJsonContext.Default.DurableMissionLaunch)))).Outcome);
        var start = Assert.Single(host.Dispatcher.Sent, item => item.Command.Kind == ConversationCommandKind.StartMission).Command;
        var attachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(attachment,
            ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);

        // Same shape as the runner's MissionCommandProcessor.PauseAsync: deterministic request ID
        // from (conversation, command, ordinal), the command as turn attempt, and the opaque
        // continuation carried on the internal progress fact, never on the request.
        var request = new MissionToolRequest(ConversationDeterministicIds.MissionHandsRequest(address.ConversationId, start.CommandId, 1),
            address.ConversationId, start.CommandId, "Durable", "Researcher", "call", "Read",
            JsonDocument.Parse("{}").RootElement.Clone());
        var pause = new ConversationProgress(request.ToolRequestId, address.ConversationId, start.RunId,
            ConversationEventKind.MissionHandsRequested, ConversationParticipant.Forge, 1, null, null, null,
            null, null, null, null, DateTimeOffset.UtcNow, request, "opaque-continuation");
        Assert.Equal(ConversationProgressOutcome.Appended, (await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(pause)))).Outcome);
        var claim = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId), ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.True(claim.Accepted);
        Assert.True((await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new SubmitMissionToolResultRequest(address.ConversationId, attachment.AttachmentId, request.TurnAttemptId, Guid.NewGuid(), request.ToolRequestId, MissionToolOutcome.Succeeded, "ok", null), ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)))).Accepted);

        var continuation = Assert.Single(host.Dispatcher.Sent, item => item.Command.Kind == ConversationCommandKind.ContinueAfterTool).Command;
        Assert.Equal(start.RunId, continuation.RunId);
        Assert.Equal("opaque-continuation", continuation.OpaqueContinuation);
        Assert.Equal("call", continuation.ProviderToolCallId);
        Assert.Equal("ok", continuation.ToolResult!.Content);
        Assert.False(continuation.ToolResult.IsError);
    }

    // Phase 52.1 (R2): the runner's saved continuation is Host-only state. It reaches the Host on
    // the internal progress fact and leaves only on the internal resume command — never in any
    // client-facing event, snapshot, or hands work item.
    [Fact]
    public async Task Saved_continuation_never_appears_in_client_facing_events_snapshot_or_work_items()
    {
        const string secret = "SECRET-CONTINUATION-7f3a";
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        var launch = DurableLaunch(MissionHandsProfile.ProjectWorkspace);
        var projectId = Guid.NewGuid();
        Assert.Equal(ConversationCommandOutcome.Accepted, (await grain.AcceptProjectMissionContainerCreateAsync(
            new ConversationProjectMissionCreateInput(ConversationDeterministicIds.ProjectMissionContainerCreate(projectId), projectId, "goal"))).Outcome);
        Assert.Equal(ConversationCommandOutcome.Accepted,
            (await grain.AcceptProjectMissionRunAsync(new ConversationProjectMissionRunInput(Guid.NewGuid(), "Durable", "input",
                JsonSerializer.Serialize(launch, ConversationContractsJsonContext.Default.DurableMissionLaunch)))).Outcome);
        var start = Assert.Single(host.Dispatcher.Sent, item => item.Command.Kind == ConversationCommandKind.StartMission).Command;
        var attachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(attachment,
            ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
        var request = new MissionToolRequest(ConversationDeterministicIds.MissionHandsRequest(address.ConversationId, start.CommandId, 1),
            address.ConversationId, start.CommandId, "Durable", "Researcher", "call", "Read",
            JsonDocument.Parse("{}").RootElement.Clone());
        var pause = new ConversationProgress(request.ToolRequestId, address.ConversationId, start.RunId,
            ConversationEventKind.MissionHandsRequested, ConversationParticipant.Forge, 1, null, null, null,
            null, null, null, null, DateTimeOffset.UtcNow, request, secret);

        // A pause fact without its continuation cannot be resumed, so it is refused outright.
        Assert.Equal(ConversationProgressOutcome.Rejected, (await grain.RecordProgressAsync(
            new ConversationProgressInput(SerializeProgress(pause with { OpaqueContinuation = null })))).Outcome);
        Assert.Equal(ConversationProgressOutcome.Appended, (await grain.RecordProgressAsync(
            new ConversationProgressInput(SerializeProgress(pause)))).Outcome);

        var workRequest = new GetMissionHandsWorkRequest(address.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId);
        var work = await grain.GetMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            workRequest, ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest)));
        var claim = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.True(work.Accepted);
        Assert.True(claim.Accepted);
        Assert.Contains("\"call\"", work.ResultJson, StringComparison.Ordinal); // the work item really carries the request
        var events = await grain.ReadAfterAsync(0);
        Assert.Contains(DeserializeEvents(events), @event => @event.Kind == ConversationEventKind.MissionHandsRequested);
        var runEvents = await grain.ReadProjectRunEventsAsync(start.RunId!.Value, 0, null);
        Assert.Null(runEvents.ErrorCode);
        Assert.Contains("MissionHandsRequested", runEvents.PayloadJson!, StringComparison.OrdinalIgnoreCase);
        var clientFacing = new[] { work.ResultJson, claim.ResultJson, (await grain.GetSnapshotAsync()).SnapshotJson, runEvents.PayloadJson! }
            .Concat(events.EventJson);
        Assert.All(clientFacing, json => Assert.DoesNotContain(secret, json, StringComparison.Ordinal));

        // It still reaches the runner, on the internal resume command only.
        Assert.True((await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new SubmitMissionToolResultRequest(address.ConversationId, attachment.AttachmentId, request.TurnAttemptId, Guid.NewGuid(),
                request.ToolRequestId, MissionToolOutcome.Succeeded, "ok", null),
            ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)))).Accepted);
        var resume = Assert.Single(host.Dispatcher.Sent, item => item.Command.Kind == ConversationCommandKind.ContinueAfterTool).Command;
        Assert.Equal(secret, resume.OpaqueContinuation);
        Assert.All((await grain.ReadAfterAsync(0)).EventJson, json => Assert.DoesNotContain(secret, json, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenericHands_CancellationTerminalizesTheHostRequest_AndRejectsLateResult()
    {
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, Guid.NewGuid());
        const string definition = "mission Cancel";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.ProjectWorkspace);
        var attachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            attachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
        var attempt = Guid.NewGuid();
        var request = new MissionToolRequest(Guid.NewGuid(), address.ConversationId, attempt, "mission", "agent", "call", "Read",
            JsonDocument.Parse("""{"file_path":"notes.md"}""").RootElement.Clone());
        Assert.True((await grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(JsonSerializer.Serialize(
            request, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);

        var cancelled = await grain.CancelMissionHandsAttemptAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new CancelMissionHandsAttemptRequest(address.ConversationId, attachment.AttachmentId, attempt, request.ToolRequestId, "operator cancelled"),
            ConversationContractsJsonContext.Default.CancelMissionHandsAttemptRequest)));
        Assert.True(cancelled.Accepted);
        Assert.Equal(MissionHandsStatus.Cancelled,
            JsonSerializer.Deserialize(cancelled.ResultJson, ConversationContractsJsonContext.Default.MissionHandsResult)!.Status);
        var late = await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new SubmitMissionToolResultRequest(address.ConversationId, attachment.AttachmentId, attempt, Guid.NewGuid(), request.ToolRequestId,
                MissionToolOutcome.Succeeded, "must not resume", null), ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        Assert.False(late.Accepted);
        var work = await grain.GetMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new GetMissionHandsWorkRequest(address.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest)));
        Assert.Equal(MissionHandsStatus.Cancelled,
            JsonSerializer.Deserialize(work.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Status);
        var nextRequest = request with { ToolRequestId = Guid.NewGuid(), TurnAttemptId = Guid.NewGuid(), ProviderToolCallId = "next" };
        Assert.True((await grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(JsonSerializer.Serialize(
            nextRequest, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);
        var nextClaim = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.Equal(nextRequest.ToolRequestId,
            JsonSerializer.Deserialize(nextClaim.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request!.ToolRequestId);
        var nextResult = await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new SubmitMissionToolResultRequest(address.ConversationId, attachment.AttachmentId, nextRequest.TurnAttemptId,
                Guid.NewGuid(), nextRequest.ToolRequestId, MissionToolOutcome.Succeeded, "next succeeds", null),
            ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        Assert.True(nextResult.Accepted);
        Assert.Equal(7, DeserializeEvents(await grain.ReadAfterAsync(0)).Count);
    }

    [Fact]
    public async Task GenericHands_ReactivationRedeliversOnlyTheExactOutstandingRequest()
    {
        var address = NewAddress();
        var attachmentId = Guid.NewGuid();
        var applicationSessionId = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var request = new MissionToolRequest(Guid.NewGuid(), address.ConversationId, attempt, "mission", "agent", "call", "Read",
            JsonDocument.Parse("""{"file_path":"notes.md"}""").RootElement.Clone());
        await using (var firstHost = await fixture.StartHostAsync())
        {
            var grain = firstHost.GetConversationGrain(address);
            await AcceptStartCommandAsync(grain, address, Guid.NewGuid());
            const string definition = "mission Recovery";
            var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.ProjectWorkspace);
            var attachment = new AttachMissionHandsRequest(address.ConversationId, attachmentId, applicationSessionId, launch);
            Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
                attachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
            Assert.True((await grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(JsonSerializer.Serialize(
            request, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);
        }

        await using var recoveredHost = await fixture.StartHostAsync();
        var recovered = recoveredHost.GetConversationGrain(address);
        var work = await recovered.GetMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new GetMissionHandsWorkRequest(address.ConversationId, attachmentId, applicationSessionId),
            ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest)));
        var item = JsonSerializer.Deserialize(work.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!;
        Assert.True(work.Accepted);
        Assert.Equal(request.ToolRequestId, item.Request!.ToolRequestId);
        Assert.Equal(request.TurnAttemptId, item.Request.TurnAttemptId);
    }

    [Fact]
    public async Task GenericHands_ConcurrentClaimsYieldOneWorkItemAndAppendOneCorrelatedResult()
    {
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, Guid.NewGuid());
        const string definition = "mission Claim";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.ProjectWorkspace);
        var attachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            attachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
        using var arguments = JsonDocument.Parse("""{"file_path":"effect.txt","content":"one"}""");
        var request = new MissionToolRequest(Guid.NewGuid(), address.ConversationId, Guid.NewGuid(), "mission", "agent", "call", "Write",
            arguments.RootElement.Clone());
        Assert.True((await grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(JsonSerializer.Serialize(
            request, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);

        var claimInput = new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, attachment.AttachmentId, attachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest));
        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => grain.ClaimMissionHandsWorkAsync(claimInput)));
        var claimed = claims.Select(claim => JsonSerializer.Deserialize(claim.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsWorkItem)!).Where(item => item.Request is not null).ToArray();
        Assert.Single(claimed);

        var accepted = await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new SubmitMissionToolResultRequest(address.ConversationId, attachment.AttachmentId, request.TurnAttemptId,
                ConversationDeterministicIds.ClientToolResult(request.ToolRequestId), request.ToolRequestId,
                MissionToolOutcome.Succeeded, "completed by attached client", null),
            ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        Assert.True(accepted.Accepted);
        Assert.Single(DeserializeEvents(await grain.ReadAfterAsync(0)), @event => @event.Kind == ConversationEventKind.MissionHandsResult);
    }

    [Fact]
    public async Task GenericHands_FreshAttachmentWaitsForOldClaimReleaseBeforeExactRedelivery()
    {
        await using var host = await fixture.StartHostAsync();
        var address = NewAddress();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, Guid.NewGuid());
        const string definition = "mission Handoff";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.ProjectWorkspace);
        var oldAttachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            oldAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
        using var args = JsonDocument.Parse("""{"file_path":"handoff.txt","content":"fresh only"}""");
        var request = new MissionToolRequest(Guid.NewGuid(), address.ConversationId, Guid.NewGuid(), "mission", "agent", "call", "Write",
            args.RootElement.Clone());
        Assert.True((await grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(JsonSerializer.Serialize(
            request, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);
        var oldClaim = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, oldAttachment.AttachmentId, oldAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.NotNull(JsonSerializer.Deserialize(oldClaim.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request);

        var freshAttachment = oldAttachment with { AttachmentId = Guid.NewGuid(), ApplicationSessionId = Guid.NewGuid() };
        var attached = await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            freshAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)));
        Assert.Equal(MissionHandsStatus.InFlight,
            JsonSerializer.Deserialize(attached.ResultJson, ConversationContractsJsonContext.Default.MissionHandsResult)!.Status);
        var held = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        var heldItem = JsonSerializer.Deserialize(held.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!;
        Assert.Equal(MissionHandsStatus.InFlight, heldItem.Status);
        Assert.Null(heldItem.Request);

        Assert.True((await grain.DetachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new DetachMissionHandsRequest(address.ConversationId, oldAttachment.AttachmentId),
            ConversationContractsJsonContext.Default.DetachMissionHandsRequest)))).Accepted);

        var redelivered = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.Equal(request.ToolRequestId,
            JsonSerializer.Deserialize(redelivered.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request!.ToolRequestId);
        Assert.True((await grain.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new SubmitMissionToolResultRequest(address.ConversationId, freshAttachment.AttachmentId, request.TurnAttemptId,
                ConversationDeterministicIds.ClientToolResult(request.ToolRequestId), request.ToolRequestId,
                MissionToolOutcome.Succeeded, "completed after claim handoff", null),
            ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)))).Accepted);
    }

    [Fact]
    public async Task GenericHands_ReactivationKeepsFreshAttachmentPayloadFreeUntilOldDetach()
    {
        var address = NewAddress();
        const string definition = "mission SafeHandoffRecovery";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.ProjectWorkspace);
        var oldAttachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        var freshAttachment = oldAttachment with { AttachmentId = Guid.NewGuid(), ApplicationSessionId = Guid.NewGuid() };
        var request = new MissionToolRequest(Guid.NewGuid(), address.ConversationId, Guid.NewGuid(), "mission", "agent", "call", "Read",
            JsonDocument.Parse("""{"file_path":"handoff.md"}""").RootElement.Clone());

        await using (var firstHost = await fixture.StartHostAsync())
        {
            var grain = firstHost.GetConversationGrain(address);
            await AcceptStartCommandAsync(grain, address, Guid.NewGuid());
            Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
                oldAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
            Assert.True((await grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(JsonSerializer.Serialize(
            request, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);
            var oldClaim = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
                new ClaimMissionHandsWorkRequest(address.ConversationId, oldAttachment.AttachmentId, oldAttachment.ApplicationSessionId),
                ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
            Assert.NotNull(JsonSerializer.Deserialize(oldClaim.ResultJson,
                ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request);
            Assert.Equal(MissionHandsStatus.InFlight, JsonSerializer.Deserialize((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
                freshAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).ResultJson,
                ConversationContractsJsonContext.Default.MissionHandsResult)!.Status);
        }

        await using var recoveredHost = await fixture.StartHostAsync();
        var recovered = recoveredHost.GetConversationGrain(address);
        var held = await recovered.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        var heldItem = JsonSerializer.Deserialize(held.ResultJson, ConversationContractsJsonContext.Default.MissionHandsWorkItem)!;
        Assert.Equal(MissionHandsStatus.InFlight, heldItem.Status);
        Assert.Null(heldItem.Request);

        Assert.True((await recovered.DetachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new DetachMissionHandsRequest(address.ConversationId, oldAttachment.AttachmentId),
            ConversationContractsJsonContext.Default.DetachMissionHandsRequest)))).Accepted);
        var redelivered = await recovered.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.Equal(request.ToolRequestId, JsonSerializer.Deserialize(redelivered.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request!.ToolRequestId);
    }

    [Fact]
    public async Task GenericHands_CrashRecoveryInterruptsUnknownClaimWithoutRedelivery()
    {
        var address = NewAddress();
        const string definition = "mission InterruptedHandoff";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.ProjectWorkspace);
        var oldAttachment = new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch);
        var freshAttachment = oldAttachment with { AttachmentId = Guid.NewGuid(), ApplicationSessionId = Guid.NewGuid() };
        var interruptedRequest = new MissionToolRequest(Guid.NewGuid(), address.ConversationId, Guid.NewGuid(), "mission", "agent", "call", "Write",
            JsonDocument.Parse("""{"file_path":"unknown.txt","content":"could have run"}""").RootElement.Clone());

        await using (var firstHost = await fixture.StartHostAsync())
        {
            var grain = firstHost.GetConversationGrain(address);
            await AcceptStartCommandAsync(grain, address, Guid.NewGuid());
            Assert.True((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
                oldAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).Accepted);
            Assert.True((await grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(JsonSerializer.Serialize(
            interruptedRequest, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);
            var oldClaim = await grain.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
                new ClaimMissionHandsWorkRequest(address.ConversationId, oldAttachment.AttachmentId, oldAttachment.ApplicationSessionId),
                ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
            Assert.NotNull(JsonSerializer.Deserialize(oldClaim.ResultJson,
                ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request);
            Assert.Equal(MissionHandsStatus.InFlight, JsonSerializer.Deserialize((await grain.AttachMissionHandsAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
                freshAttachment, ConversationContractsJsonContext.Default.AttachMissionHandsRequest)))).ResultJson,
                ConversationContractsJsonContext.Default.MissionHandsResult)!.Status);
        }

        await using var recoveredHost = await fixture.StartHostAsync();
        var recovered = recoveredHost.GetConversationGrain(address);
        var recovery = new RecoverMissionHandsInFlightRequest(address.ConversationId, freshAttachment.AttachmentId,
            freshAttachment.ApplicationSessionId);
        var interrupted = await recovered.RecoverMissionHandsInFlightAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            recovery, ConversationContractsJsonContext.Default.RecoverMissionHandsInFlightRequest)));
        var interruptedResult = JsonSerializer.Deserialize(interrupted.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsResult)!;
        Assert.True(interrupted.Accepted);
        Assert.Equal(MissionHandsStatus.Interrupted, interruptedResult.Status);

        var status = await recovered.GetMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new GetMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.GetMissionHandsWorkRequest)));
        var interruptedWork = JsonSerializer.Deserialize(status.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsWorkItem)!;
        Assert.Equal(MissionHandsStatus.Interrupted, interruptedWork.Status);
        Assert.Null(interruptedWork.Request);
        Assert.Contains("interrupted", interruptedWork.Reason, StringComparison.Ordinal);

        var noRedelivery = await recovered.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.Null(JsonSerializer.Deserialize(noRedelivery.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request);
        var late = await recovered.AcceptMissionHandsResultAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new SubmitMissionToolResultRequest(address.ConversationId, oldAttachment.AttachmentId, interruptedRequest.TurnAttemptId,
                ConversationDeterministicIds.ClientToolResult(interruptedRequest.ToolRequestId), interruptedRequest.ToolRequestId,
                MissionToolOutcome.Succeeded, "too late", null), ConversationContractsJsonContext.Default.SubmitMissionToolResultRequest)));
        Assert.False(late.Accepted);
        var duplicateRecovery = await recovered.RecoverMissionHandsInFlightAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            recovery, ConversationContractsJsonContext.Default.RecoverMissionHandsInFlightRequest)));
        Assert.Equal(interruptedResult.AcceptedSequence, JsonSerializer.Deserialize(duplicateRecovery.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsResult)!.AcceptedSequence);
        Assert.Single(DeserializeEvents(await recovered.ReadAfterAsync(0)), @event => @event.Kind == ConversationEventKind.MissionHandsInterrupted);

        var retry = interruptedRequest with { ToolRequestId = Guid.NewGuid(), TurnAttemptId = Guid.NewGuid(), ProviderToolCallId = "retry" };
        Assert.True((await recovered.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(JsonSerializer.Serialize(
            retry, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);
        var retryClaim = await recovered.ClaimMissionHandsWorkAsync(new MissionHandsJsonInput(JsonSerializer.Serialize(
            new ClaimMissionHandsWorkRequest(address.ConversationId, freshAttachment.AttachmentId, freshAttachment.ApplicationSessionId),
            ConversationContractsJsonContext.Default.ClaimMissionHandsWorkRequest)));
        Assert.Equal(retry.ToolRequestId, JsonSerializer.Deserialize(retryClaim.ResultJson,
            ConversationContractsJsonContext.Default.MissionHandsWorkItem)!.Request!.ToolRequestId);
    }

    private static string Hash(string definition) => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition))).ToLowerInvariant();

    // ── 1. Ordered events, fresh-Host replay ────────────────────────────────────

    [Fact]
    public async Task Command_CreatesOrderedEvents_FreshHostReactivatesAndReplaysInOrder()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        Guid commandId;
        ConversationCommandAcceptance acceptance;

        await using (var host1 = await fixture.StartHostAsync())
        {
            var grain = host1.GetConversationGrain(address);
            commandId = Guid.NewGuid();
            var command = new ConversationCommand(
                commandId, address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", "goal text", [], null);
            var result = await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));
            Assert.Equal(ConversationCommandOutcome.Accepted, result.Outcome);
            acceptance = result.Acceptance!;
        }

        Assert.Equal(2, acceptance.AcceptedSequence);
        Assert.Equal(ConversationRunStatus.Queued, acceptance.Status);

        await using var host2 = await fixture.StartHostAsync();
        var grain2 = host2.GetConversationGrain(address);
        var events = DeserializeEvents(await grain2.ReadAfterAsync(0));

        Assert.Equal(2, events.Count);
        Assert.Equal(commandId, events[0].EventId); // UserMessage's EventId is the CommandId.
        Assert.Equal(1, events[0].Sequence);
        Assert.Equal(ConversationEventKind.UserMessage, events[0].Kind);
        Assert.Equal(2, events[1].Sequence);
        Assert.Equal(ConversationEventKind.RunStatus, events[1].Kind);
        Assert.Equal(ConversationRunStatus.Queued, events[1].RunStatus);
    }

    // ── 2. Duplicate command/event IDs ───────────────────────────────────────────

    [Fact]
    public async Task RepeatingCommandId_ReturnsPriorAcceptance_NoNewEventOrSequence()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", "goal", [], null);
        var commandJson = SerializeCommand(command);

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);

        var first = await grain.AcceptCommandAsync(new ConversationCommandInput(commandJson));
        var second = await grain.AcceptCommandAsync(new ConversationCommandInput(commandJson));

        Assert.Equal(ConversationCommandOutcome.Accepted, first.Outcome);
        Assert.Equal(ConversationCommandOutcome.Accepted, second.Outcome);
        Assert.Equal(first.Acceptance!.AcceptedSequence, second.Acceptance!.AcceptedSequence);
        Assert.Equal(first.Acceptance.Status, second.Acceptance.Status);
        Assert.Equal(2, (await grain.ReadAfterAsync(0)).EventJson.Length);
    }

    [Fact]
    public async Task RepeatingCommandId_WithChangedMissionRef_IsTypedConflict()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        var original = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", "goal", [], null);

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(original)));

        // Same CommandId, but MissionRef differs — not reflected in the UserMessage event's own
        // fields at all, so this specifically proves the associated-command-JSON comparison, not
        // just the event-text check.
        var changed = original with { MissionRef = "DifferentMission" };

        var result = await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(changed)));

        Assert.Equal(ConversationCommandOutcome.Conflict, result.Outcome);
        Assert.Null(result.Acceptance);
        Assert.NotNull(result.Reason);
        Assert.Equal(2, (await grain.ReadAfterAsync(0)).EventJson.Length); // no new event appended
    }

    [Fact]
    public async Task RepeatingCommandId_WithChangedGoal_IsTypedConflict()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        var original = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", "original goal", [], null);

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(original)));

        var changed = original with { Goal = "different goal" };

        var result = await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(changed)));

        Assert.Equal(ConversationCommandOutcome.Conflict, result.Outcome);
        Assert.Null(result.Acceptance);
        Assert.NotNull(result.Reason);
        Assert.Equal(2, (await grain.ReadAfterAsync(0)).EventJson.Length); // no new event appended
    }

    [Fact]
    public async Task RepeatingProgressEventId_ReturnsAlreadyRecorded_NoNewEvent()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, runId);

        var progress = new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, runId, ConversationEventKind.ParticipantStarted,
            ConversationParticipant.Proposer, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
        var progressJson = SerializeProgress(progress);

        var first = await grain.RecordProgressAsync(new ConversationProgressInput(progressJson));
        var second = await grain.RecordProgressAsync(new ConversationProgressInput(progressJson));

        Assert.Equal(ConversationProgressOutcome.Appended, first.Outcome);
        Assert.Equal(ConversationProgressOutcome.AlreadyRecorded, second.Outcome);
        Assert.Equal(first.Sequence, second.Sequence);
        Assert.Equal(3, (await grain.ReadAfterAsync(0)).EventJson.Length); // UserMessage + Queued + this one, no duplicate
    }

    [Fact]
    public async Task ProgressEventId_SameIdDifferentPayload_FailsLoudlyAsRejected()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, runId);

        var eventId = Guid.NewGuid();
        var progress1 = new ConversationProgress(
            eventId, address.ConversationId, runId, ConversationEventKind.ParticipantStarted,
            ConversationParticipant.Proposer, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
        var progress2 = progress1 with { Attempt = 2 }; // same EventId, different content

        var accepted = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(progress1)));
        var rejected = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(progress2)));

        Assert.Equal(ConversationProgressOutcome.Appended, accepted.Outcome);
        Assert.Equal(ConversationProgressOutcome.Rejected, rejected.Outcome);
        Assert.NotNull(rejected.RejectionReason);
    }

    // ── 3. One atomic commit: conflicts, ambiguous commits, and the grain-boundary guards ─────
    // Phase 54: the state row, the events and their receipts commit in one transaction; a
    // conditional event that loses is re-decided once against fresh state (the receipt row
    // decides "already accepted"); anything Orleans would retry forever is rejected before storage.

    [Fact]
    public async Task StaleVersionCommit_FromASecondActivation_IsRevalidated_NotDoubleApplied()
    {
        var address = NewAddress();
        await using var hostA = await fixture.StartHostAsync();
        var grainA = hostA.GetConversationGrain(address);
        var firstRun = Guid.NewGuid();
        await AcceptStartCommandAsync(grainA, address, firstRun);
        await grainA.RecordProgressAsync(RunProgress(address, firstRun, ConversationEventKind.RunStatus, ConversationRunStatus.Completed));

        // A second cluster over the same storage: its own activation of the same grain, the shape
        // of a rolling deployment's overlap. It reads the state now and keeps that view.
        CommitSeamEventStore? seamB = null;
        await using var hostB = await fixture.StartHostAsync(
            store => seamB = new CommitSeamEventStore(store), clusterId: $"stale-{Guid.NewGuid():N}");
        var grainB = hostB.GetConversationGrain(address);
        Assert.Null(DeserializeSnapshot(await grainB.GetSnapshotAsync()).ActiveRunId);

        var winner = await grainA.AcceptFollowupCommandAsync(new ConversationFollowupCommandInput(Guid.NewGuid(), "winner"));
        var loserCommandId = Guid.NewGuid();
        var loser = await grainB.AcceptFollowupCommandAsync(new ConversationFollowupCommandInput(loserCommandId, "loser"));

        Assert.Equal(ConversationCommandOutcome.Accepted, winner.Outcome);
        Assert.Equal(ConversationCommandOutcome.Conflict, loser.Outcome);
        Assert.Equal(1, seamB!.Conflicts); // B's commit lost on the stale ETag; the re-decide saw A's run.
        Assert.Equal(winner.Acceptance!.RunId, DeserializeSnapshot(await grainB.GetSnapshotAsync()).ActiveRunId);
        var events = DeserializeEvents(await grainA.ReadAfterAsync(0));
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Sequence));
        Assert.DoesNotContain(events, e => e.EventId == loserCommandId);
        Assert.Single(events, e => e.Kind == ConversationEventKind.UserMessage && e.Text == "winner");
        Assert.Empty(hostB.Dispatcher.Sent);
    }

    [Fact]
    public async Task AmbiguousCommit_WriteLandsThenCallThrows_YieldsOneEventPairAndOneSend()
    {
        var address = NewAddress();
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, Guid.NewGuid(), ConversationCommandKind.StartMission, "Janus", "goal", [], null);
        CommitSeamEventStore? seam = null;
        await using var host = await fixture.StartHostAsync(store => seam = new CommitSeamEventStore(store, throwAfterCommitNumber: 1));
        await using var subscription = host.Notifier.Subscribe(address);
        var grain = host.GetConversationGrain(address);

        var result = await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));

        Assert.Equal(1, seam!.ThrownAfterCommit);
        Assert.Equal(ConversationCommandOutcome.Accepted, result.Outcome);
        Assert.Equal(2, result.Acceptance!.AcceptedSequence);
        var events = DeserializeEvents(await grain.ReadAfterAsync(0));
        Assert.Equal([ConversationEventKind.UserMessage, ConversationEventKind.RunStatus], events.Select(e => e.Kind));
        Assert.Equal(command.CommandId, Assert.Single(host.Dispatcher.Sent).Command.CommandId);
        Assert.Empty((await host.EventStore.ReadStateAsync(address, default)).State.OwedDispatches);
        // The ambiguous transition was never confirmed by this call, so it published nothing;
        // a subscriber catches up from the Table.
        Assert.False(subscription.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ProgressOverThe32KCharTableLimit_IsRejectedAtTheGrainBoundary_BeforeStorage()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();
        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, runId);
        var before = await host.EventStore.ReadStateAsync(address, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => grain.RecordProgressAsync(
            RunProgress(address, runId, ConversationEventKind.ParticipantMessage, text: new string('x', 33_000))));

        Assert.Equal(2, DeserializeEvents(await grain.ReadAfterAsync(0)).Count);
        Assert.Equal(before.Token, (await host.EventStore.ReadStateAsync(address, default)).Token);
        var next = await grain.RecordProgressAsync(RunProgress(address, runId, ConversationEventKind.ParticipantMessage, text: "fits"));
        Assert.Equal(ConversationProgressOutcome.Appended, next.Outcome);
    }

    [Fact]
    public async Task ReusedEventId_IsRejectedAtTheGrainBoundary_AndTheGrainStaysUsable()
    {
        var address = NewAddress();
        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        var runId = Guid.NewGuid();
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", "goal", [], null);
        await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));
        const string definition = "mission Reuse";
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, Hash(definition), definition, MissionHandsProfile.ProjectWorkspace);
        Assert.True((await grain.AttachMissionHandsAsync(AttachInput(
            new AttachMissionHandsRequest(address.ConversationId, Guid.NewGuid(), Guid.NewGuid(), launch)))).Accepted);

        // A hands request whose id is an already-recorded event id: its receipt row exists, so the
        // commit could never succeed. It fails here, loudly, instead of reaching storage.
        var reused = new MissionToolRequest(command.CommandId, address.ConversationId, runId, "mission", "agent", "call", "Read",
            JsonDocument.Parse("""{"file_path":"notes.md"}""").RootElement.Clone());
        await Assert.ThrowsAsync<InvalidOperationException>(() => grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(
            JsonSerializer.Serialize(reused, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation")));

        var fresh = reused with { ToolRequestId = Guid.NewGuid() };
        Assert.True((await grain.RecordMissionHandsRequestAsync(new MissionHandsRequestInput(
            JsonSerializer.Serialize(fresh, ConversationContractsJsonContext.Default.MissionToolRequest), "continuation"))).Accepted);
        Assert.Equal(3, DeserializeEvents(await grain.ReadAfterAsync(0)).Count);
    }

    /// <summary>Table fault seam over the real store: counts commits that lost on a stale state
    /// (<see cref="Conflicts"/>), and makes the <paramref name="throwAfterCommitNumber"/>th commit
    /// reach the real Table and then throw — the write landed, but the caller cannot know it.</summary>
    private sealed class CommitSeamEventStore(IConversationEventStore inner, int throwAfterCommitNumber = 0) : IConversationEventStore
    {
        private int _commits;
        private int _conflicts;
        private int _thrown;

        public int Conflicts => Volatile.Read(ref _conflicts);
        public int ThrownAfterCommit => Volatile.Read(ref _thrown);

        public Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct)
            => inner.FindByEventIdAsync(address, eventId, ct);

        public Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct)
            => inner.ReadStateAsync(address, ct);

        public async Task<StoredStateToken?> CommitAsync(
            ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
            IReadOnlyList<ConversationTransition> updates, CancellationToken ct)
        {
            var token = await inner.CommitAsync(address, expected, confirmed, updates, ct);
            if (token is null)
                Interlocked.Increment(ref _conflicts);
            if (Interlocked.Increment(ref _commits) != throwAfterCommitNumber)
                return token;
            Interlocked.Increment(ref _thrown);
            throw new TimeoutException("Simulated ambiguous commit: the transaction landed, the response was lost.");
        }

        public IAsyncEnumerable<ConversationEvent> ReadAfterAsync(ConversationAddress address, long sequence, CancellationToken ct)
            => inner.ReadAfterAsync(address, sequence, ct);

        public Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct)
            => inner.ReadLatestForRunAsync(address, runId, ct);
    }

    // ── 4. Silo restart mid-turn: the runner owns the run outcome ─────────
    // Incident 2026-09-30: a Host restart mid-turn once deadlocked the conversation against a
    // second grain until Orleans' 30 s response timeout, on every retry. ConversationGrain is now
    // the only grain; the test bounds its calls well below that timeout, so a regression fails
    // fast.

    private static readonly TimeSpan NoDeadlockBound = TimeSpan.FromSeconds(10);

    private static ConversationProgressInput RunProgress(
        ConversationAddress address, Guid runId, ConversationEventKind kind,
        ConversationRunStatus? runStatus = null, string? text = null) =>
        new(SerializeProgress(new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, runId, kind, ConversationParticipant.Proposer, 1, text,
            null, null, null, null, null, runStatus, DateTimeOffset.UtcNow)));

    [Fact]
    public async Task ExecutingProvider_SiloRestart_NextProgressThroughConversationGrain_Completes()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using (var host1 = await fixture.StartHostAsync())
        {
            var grain = host1.GetConversationGrain(address);
            await AcceptStartCommandAsync(grain, address, runId);
            var started = await grain.RecordProgressAsync(RunProgress(address, runId, ConversationEventKind.ParticipantStarted));
            Assert.Equal(ConversationProgressOutcome.Appended, started.Outcome);
        }

        // Fresh Silo: the conversation reactivates from its s-state row mid-turn.
        await using var host2 = await fixture.StartHostAsync();
        var grain2 = host2.GetConversationGrain(address);

        var message = await grain2.RecordProgressAsync(
            RunProgress(address, runId, ConversationEventKind.ParticipantMessage, text: "answer")).WaitAsync(NoDeadlockBound);
        var completed = await grain2.RecordProgressAsync(
            RunProgress(address, runId, ConversationEventKind.RunStatus, ConversationRunStatus.Completed)).WaitAsync(NoDeadlockBound);

        Assert.Equal(ConversationProgressOutcome.Appended, message.Outcome);
        Assert.Equal(ConversationProgressOutcome.Appended, completed.Outcome);
        await AssertCompletedByRunnerAsync(host2, address, runId);
    }

    /// <summary>The runner's Completed fact is the outcome: the conversation closes the run and no
    /// synthetic Interrupted fact exists.</summary>
    private static async Task AssertCompletedByRunnerAsync(ConversationHostInstance host, ConversationAddress address, Guid runId)
    {
        var grain = host.GetConversationGrain(address);
        var snapshot = DeserializeSnapshot(await grain.GetSnapshotAsync());
        Assert.Equal(ConversationRunStatus.Completed, snapshot.Status);
        Assert.Null(snapshot.ActiveRunId);

        var events = DeserializeEvents(await grain.ReadAfterAsync(0));
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Sequence));
        Assert.Contains(events, e => e.Kind == ConversationEventKind.ParticipantMessage);
        Assert.DoesNotContain(events, e => e.RunStatus == ConversationRunStatus.Interrupted);
    }

    // ── ConversationState snapshot reflects WaitingForTool (review fix) ────

    [Fact]
    public async Task ToolRequestedProgress_UpdatesSnapshotStatusToWaitingForTool_AndSurvivesReactivation()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        using var argumentsDoc = JsonDocument.Parse("""{"path":"mission/notes.md"}""");
        var toolRequest = new ConversationToolRequest(Guid.NewGuid(), "read_file", argumentsDoc.RootElement);

        await using (var host1 = await fixture.StartHostAsync())
        {
            var grain = host1.GetConversationGrain(address);
            await AcceptStartCommandAsync(grain, address, runId);

            var progress = new ConversationProgress(
                Guid.NewGuid(), address.ConversationId, runId, ConversationEventKind.ToolRequested,
                ConversationParticipant.Implementer, 1, null, null, null, toolRequest, null, null, null,
                DateTimeOffset.UtcNow);
            await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(progress)));

            var snapshot = DeserializeSnapshot(await grain.GetSnapshotAsync());
            Assert.Equal(ConversationRunStatus.WaitingForTool, snapshot.Status);
            Assert.Equal(toolRequest.RequestId, snapshot.ExpectedToolRequestId);
        }

        await using var host2 = await fixture.StartHostAsync();
        var grain2 = host2.GetConversationGrain(address);
        var snapshot2 = DeserializeSnapshot(await grain2.GetSnapshotAsync());

        Assert.Equal(ConversationRunStatus.WaitingForTool, snapshot2.Status);
        Assert.Equal(toolRequest.RequestId, snapshot2.ExpectedToolRequestId);
    }

    // ── 6. Tool-shaped JsonElement across a real grain call ──────────────────────

    [Fact]
    public async Task ToolShapedJsonElementPayload_CrossesGrainCall_SurvivesReactivation()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        using var argumentsDoc = JsonDocument.Parse("""{"path":"mission/notes.md","recursive":true}""");
        var toolRequest = new ConversationToolRequest(Guid.NewGuid(), "read_file", argumentsDoc.RootElement);

        await using (var host1 = await fixture.StartHostAsync())
        {
            var grain = host1.GetConversationGrain(address);
            await AcceptStartCommandAsync(grain, address, runId);

            var progress = new ConversationProgress(
                Guid.NewGuid(), address.ConversationId, runId, ConversationEventKind.ToolRequested,
                ConversationParticipant.Implementer, 1, null, null, null, toolRequest, null, null, null,
                DateTimeOffset.UtcNow);

            var acceptance = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(progress)));
            Assert.Equal(ConversationProgressOutcome.Appended, acceptance.Outcome);
        }

        await using var host2 = await fixture.StartHostAsync();
        var grain2 = host2.GetConversationGrain(address);
        var events = DeserializeEvents(await grain2.ReadAfterAsync(0));

        var toolRequested = Assert.Single(events, e => e.Kind == ConversationEventKind.ToolRequested);
        Assert.Equal("mission/notes.md", toolRequested.ToolRequest!.Arguments.GetProperty("path").GetString());
        Assert.True(toolRequested.ToolRequest.Arguments.GetProperty("recursive").GetBoolean());
    }

    // ── 7. Follow-up commands (Task 6) ───────────────────────────────────────────

    [Fact]
    public async Task Followup_UsesPinnedCapabilities_NotClientSupplied()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        using var schemaDoc = JsonDocument.Parse("""{"type":"object"}""");
        var capabilities = new[] { new ConversationCapabilityDeclaration("read_file", "Reads a file", schemaDoc.RootElement) };

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);

        var startCommand = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", "goal", capabilities, null);
        var startResult = await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(startCommand)));
        Assert.Equal(ConversationCommandOutcome.Accepted, startResult.Outcome);

        // Terminate the first run so a follow-up is allowed.
        var completed = new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, runId, ConversationEventKind.RunStatus,
            ConversationParticipant.Forge, null, null, null, null, null, null, null,
            ConversationRunStatus.Completed, DateTimeOffset.UtcNow);
        var completeAcceptance = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(completed)));
        Assert.Equal(ConversationProgressOutcome.Appended, completeAcceptance.Outcome);

        var followupResult = await grain.AcceptFollowupCommandAsync(
            new ConversationFollowupCommandInput(Guid.NewGuid(), "follow-up text"));
        Assert.Equal(ConversationCommandOutcome.Accepted, followupResult.Outcome);
        Assert.NotEqual(runId, followupResult.Acceptance!.RunId); // a genuinely new run

        var followupDispatch = Assert.Single(
            host.Dispatcher.Sent, s => s.Command.Kind == ConversationCommandKind.StartMission && s.Command.Goal == "follow-up text");

        Assert.Equal(capabilities.Length, followupDispatch.Command.Capabilities.Length);
        Assert.Equal(capabilities[0].Name, followupDispatch.Command.Capabilities[0].Name);
        Assert.Equal(capabilities[0].Description, followupDispatch.Command.Capabilities[0].Description);
    }

    [Fact]
    public async Task AcceptCommand_ReusingEventIdFromDifferentKind_IsTypedConflict()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, runId);

        var collidingId = Guid.NewGuid();
        var participantStarted = new ConversationProgress(
            collidingId, address.ConversationId, runId, ConversationEventKind.ParticipantStarted,
            ConversationParticipant.Proposer, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
        var progressAcceptance = await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(participantStarted)));
        Assert.Equal(ConversationProgressOutcome.Appended, progressAcceptance.Outcome);

        var reusedIdCommand = new ConversationCommand(
            collidingId, address.ConversationId, Guid.NewGuid(), ConversationCommandKind.StartMission, "Janus", "goal", [], null);
        var result = await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(reusedIdCommand)));

        Assert.Equal(ConversationCommandOutcome.Conflict, result.Outcome);
        Assert.Null(result.Acceptance);
        Assert.NotNull(result.Reason);
    }

    [Fact]
    public async Task AcceptFollowup_ReusingEventIdFromDifferentKind_IsTypedConflict()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, runId);

        var collidingId = Guid.NewGuid();
        var participantStarted = new ConversationProgress(
            collidingId, address.ConversationId, runId, ConversationEventKind.ParticipantStarted,
            ConversationParticipant.Proposer, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(participantStarted)));

        var completed = new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, runId, ConversationEventKind.RunStatus,
            ConversationParticipant.Forge, null, null, null, null, null, null, null,
            ConversationRunStatus.Completed, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(completed)));

        var result = await grain.AcceptFollowupCommandAsync(new ConversationFollowupCommandInput(collidingId, "some text"));

        Assert.Equal(ConversationCommandOutcome.Conflict, result.Outcome);
        Assert.Null(result.Acceptance);
        Assert.NotNull(result.Reason);
    }

    // ── 8. Tool results (Task 6) ─────────────────────────────────────────────────

    [Fact]
    public async Task DuplicateToolResult_ReturnsOriginalAcceptance_NoNewEventOrDispatch()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, runId);

        var toolRequestId = Guid.NewGuid();
        using var argsDoc = JsonDocument.Parse("""{"path":"mission/notes.md"}""");
        var toolRequestedProgress = new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, runId, ConversationEventKind.ToolRequested,
            ConversationParticipant.Implementer, 1, null, null, null,
            new ConversationToolRequest(toolRequestId, "read_file", argsDoc.RootElement), null, null, null, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(toolRequestedProgress)));

        var input = new ConversationToolResultInput(Guid.NewGuid(), toolRequestId, "file contents", false);

        var first = await grain.AcceptToolResultAsync(input);
        var second = await grain.AcceptToolResultAsync(input);

        Assert.Equal(ConversationCommandOutcome.Accepted, first.Outcome);
        Assert.Equal(ConversationCommandOutcome.Accepted, second.Outcome);
        Assert.Equal(first.Acceptance!.AcceptedSequence, second.Acceptance!.AcceptedSequence);
        Assert.Equal(ConversationRunStatus.WaitingForTool, first.Acceptance.Status);
        Assert.Equal(ConversationRunStatus.WaitingForTool, second.Acceptance.Status);

        var events = DeserializeEvents(await grain.ReadAfterAsync(0));
        Assert.Single(events, e => e.Kind == ConversationEventKind.ToolResult);
        Assert.Single(host.Dispatcher.Sent, s => s.Command.Kind == ConversationCommandKind.ContinueAfterTool);
    }

    // ── 9. Fixed payload bounds (Task 6 correction) ──────────────────────────────

    [Fact]
    public async Task AcceptCommand_OversizedGoal_ReturnsInvalid_NoStateAdvance()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);

        var oversizedGoal = new string('x', 40_000); // pushes serialized ConversationCommand JSON past 32 KiB
        var command = new ConversationCommand(
            Guid.NewGuid(), address.ConversationId, runId, ConversationCommandKind.StartMission, "Janus", oversizedGoal, [], null);
        var result = await grain.AcceptCommandAsync(new ConversationCommandInput(SerializeCommand(command)));

        Assert.Equal(ConversationCommandOutcome.Invalid, result.Outcome);
        Assert.Null(result.Acceptance);
        Assert.NotNull(result.Reason);
        Assert.Empty((await grain.ReadAfterAsync(0)).EventJson);
    }

    [Fact]
    public async Task AcceptToolResult_OversizedContent_ReturnsInvalid_NoStateAdvance()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, runId);

        var toolRequestId = Guid.NewGuid();
        using var argsDoc = JsonDocument.Parse("""{"path":"mission/notes.md"}""");
        var toolRequested = new ConversationProgress(
            Guid.NewGuid(), address.ConversationId, runId, ConversationEventKind.ToolRequested,
            ConversationParticipant.Implementer, 1, null, null, null,
            new ConversationToolRequest(toolRequestId, "read_file", argsDoc.RootElement), null, null, null, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(toolRequested)));

        var eventsBefore = await grain.ReadAfterAsync(0);
        var oversizedContent = new string('y', 60_000); // pushes the ToolResult event past the 30 KiB inline limit
        var result = await grain.AcceptToolResultAsync(new ConversationToolResultInput(Guid.NewGuid(), toolRequestId, oversizedContent, false));

        Assert.Equal(ConversationCommandOutcome.Invalid, result.Outcome);
        Assert.Null(result.Acceptance);
        Assert.NotNull(result.Reason);
        var eventsAfter = await grain.ReadAfterAsync(0);
        Assert.Equal(eventsBefore.EventJson.Length, eventsAfter.EventJson.Length);
    }

    [Fact]
    public async Task AcceptToolResult_ReusingEventIdFromDifferentKind_IsTypedConflict()
    {
        var address = NewAddress();
        var runId = Guid.NewGuid();

        await using var host = await fixture.StartHostAsync();
        var grain = host.GetConversationGrain(address);
        await AcceptStartCommandAsync(grain, address, runId);

        var collidingId = Guid.NewGuid();
        var participantStarted = new ConversationProgress(
            collidingId, address.ConversationId, runId, ConversationEventKind.ParticipantStarted,
            ConversationParticipant.Proposer, 1, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
        await grain.RecordProgressAsync(new ConversationProgressInput(SerializeProgress(participantStarted)));

        var result = await grain.AcceptToolResultAsync(new ConversationToolResultInput(collidingId, Guid.NewGuid(), "content", false));

        Assert.Equal(ConversationCommandOutcome.Conflict, result.Outcome);
        Assert.Null(result.Acceptance);
        Assert.NotNull(result.Reason);
    }
}
