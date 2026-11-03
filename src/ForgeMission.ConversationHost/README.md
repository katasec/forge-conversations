---
type: software-component
title: Conversation Host
description: The durable conversation service that orders facts, owns conversation state, and projects typed HTTP/SSE access.
resource: src/ForgeMission.ConversationHost
tags: [host, conversations, orleans, durable]
---

# Conversation Host

## Purpose

Own the durable coordination boundary for conversation commands, ordered facts, replay, and run projections.

## Why this exists

One service must serialize conversation mutation and retain canonical state so reconnects and at-least-once delivery cannot create a competing history.

## Owns

- Orleans grains, sequence allocation, command/progress acceptance, Table/Blob persistence, Project Mission indexes, the rebuildable Project-keyed Mission Conversation directory, and hidden Evaluation projections.
- Generic mission-hands attachment liveness and request/result correlation on the canonical Conversation grain; `AwaitingHands` is an ordered durable fact, never a fallback.
- HTTP/SSE projections and Service Bus dispatch/consumption for the Conversation bounded context.
- The owner link: a conversation's tenant is the platform member that created it (`MemberId:N`), so every grain, Table partition, and blob path is scoped by `(MemberId, id)`.

## Does not own

- Mission reasoning or provider execution (forge-runner owns those).
- Platform identity/billing, Rooms data, Desktop/Application state, or Bob’s local capability authorization and execution.

## Change admission

A change belongs here only if it advances this component’s reason for existence.

For mission execution, caller identity, billing, or local tools, compose with forge-runner, the platform edge, or the Client Runtime owner instead.

## Use these pieces

- [Service composition and health entry point](Program.cs)
- [Transport-neutral handlers and HTTP/SSE query projection](Api/ConversationApiEndpoints.cs)
- [The 18 commands and their replies](Api/ConversationCommandMessages.cs)
- [`conversation-ingress` consumer and `conversation-reply` sender](Messaging/Ingress/ConversationIngressEntryPoint.cs)
- [Canonical conversation owner](Grains/ConversationGrain.cs), its [journaled state](Grains/ConversationState.cs) and [transitions](Grains/ConversationTransition.cs)
- Boundary coverage: [API routes](../../tests/ForgeMission.ConversationHost.Tests/ConversationApiTests.cs), [grain recovery](../../tests/ForgeMission.ConversationHost.Tests/ConversationGrainTests.cs), and [persistence](../../tests/ForgeMission.ConversationHost.Tests/ConversationPersistenceTests.cs)

## Communicates with

```mermaid
flowchart LR
  Edge[ForgeAPI edge] -->|conversation-ingress commands| Host
  Host -->|conversation-reply| Edge
  Edge -->|queries + SSE, X-Forge-Member-Id| Host
  Host -->|ordered events| Store[Conversation Table / Blob]
  Host -->|private-mission-command queue| Runner[forge-runner]
  Runner -->|private-conversation-progress queue| Host
```

## Important flows and constraints

- Named-input admission (Contracts 0.10.0): authenticated ForgeAPI stages raw binary chunks on
  the existing ingress queue. Host checks the shared envelope and conversation ownership before
  touching Blob. Stage alone creates no run or canonical state. `SubmitMissionTurn` validates
  declared names with published Core 0.1.8, verifies every artifact, then records its canonical
  body reference with the existing event/receipt/outbox transition. Blob staging can precede
  rejection; there is no cross-store ACID claim or second content registry.
- Canonical binary reads use the existing internal member-header boundary at
  `GET /conversations/{conversationId}/contents/{contentId}`. Membership comes from accepted
  turn receipts and their named-input bodies, including past turns; staging or Blob commit alone
  grants no read access. Responses contain exact verified bytes, Content-Type/Length, the SHA-256
  ETag and `X-Forge-Content-Id`/`X-Forge-Content-Sha256`. Foreign/unknown/unadopted content is 404;
  missing or corrupt canonical bytes are 503. No Blob address or credential leaves the Host.
- Text and named bags share this admission path. Text retains its original `Goal` and is
  normalized under the pinned root input name; an explicit bag uses its input body as `Goal`.
  Exact retries compare ingress references before adoption and preserve stored history. A retry
  turn copies the original references instead of re-owning artifacts. Workspace input is rejected.
- Rollout requires the interim Runner guard before the new ForgeAPI producer: explicit bags
  fail before Core with `Named mission inputs are not executable on this runner version.`
  Normal text continues to execute. The next Runner materialization increment removes this guard.
- Local development uses non-Docker managed checks. The normal Ubuntu PR workflow runs focused
  `MissionInputAdmissionTests` against its existing Azurite fixture before the unfiltered suite.
  Published-package provenance and deployed default authenticated staging/submission remain
  acceptance gates. Host publication uses the existing clean-main `Dockerfile.conversationhost`
  build/push and forge-infra `525-conversation-app` pin/what-if/deploy route; it is not a local test.

- The Host is the sole Conversation-store writer and grain caller; other bounded contexts do not query its stores directly.
- Queue delivery is at least once; stable IDs and grain acceptance make recovery idempotent.
- Host forwards declared package assets from Contracts 0.11.0 to the existing Core validator, including decoded bytes, canonical path and hash (Contracts 0.14.0 carries no executable bit); invalid assets never reach dispatch.
- Host independently validates a generic immutable package before queueing it and again at the grain boundary; malformed or inconsistent content cannot reach forge-runner/provider execution. Its temporary compatibility check permits at most one provider profile, `default` or `anthropic`, matching the current deployed Runner. Remove this check with the later Runner profile/materialization upgrade; Core's broader package validation alone does not prove current Runner compatibility.
- Mission Conversation turn/attempt IDs, retry/cancel order, evaluation trace origins, and directory repair are Host-owned durable facts. The directory is metadata over canonical conversation state, not a Project store or transcript copy.
- An evaluation records its declared profile only as provenance, then dispatches an immutable `NoHands` launch with no attachment or local capability declaration.
- A forge-runner hands pause becomes one canonical `MissionHandsRequested` fact. After the exact correlated result is committed, Host dispatches its one deterministic generic continuation. The runner's saved continuation arrives on the internal progress fact and is kept only in the Host conversation state; it never appears in a client-facing event, snapshot, or hands work item, and leaves only on the internal resume command.
- Output continuation admission (Contracts 0.13.0) verifies the bounded produced-file manifest
  through existing body intake, then compares its complete set with this run's canonical binary
  Artifact paths, descriptors and producing attempts. Correlation and exact outstanding-request
  replay checks precede manifest reads. A valid pause atomically retains only its manifest and
  opaque-continuation references; the correlated result copies both into the existing deterministic
  outbox command and clears both with the outstanding request. Changed replay references reject.
  Invalid intake or canonical membership on a current correlated new pause returns
  `InvalidMissionPause`; the progress adapter records the existing Error + Failed pair. Stale,
  duplicate or wrong-correlated pauses do not fail the active run. Storage outages propagate for
  broker redelivery. Managed/package tests prove this producer boundary; default cloud acceptance
  still requires the published Runner consumer, API projection and normal deployment.
- Current routes are an adapter projection, not the semantic definition of the shared messages.
- Identity (Phase 52.1): every HTTP (query) route requires `X-Forge-Member-Id`, and every ingress message requires `member_id`; only the trusted edge sets either, and the Host has internal ingress only. A missing or malformed member is rejected before any grain call. Another member's id reads as not found, never forbidden. Pre-52.1 `dev`-tenant data is unreachable.
- Commands vs queries: the 17 commands arrive on `conversation-ingress` (edge-facing namespace, `ConversationIngress:FullyQualifiedNamespace`, managed identity) and are answered on the session-enabled `conversation-reply` queue (`SessionId` = the request's `ReplyToSessionId`, `CorrelationId` = its `MessageId`) with a `ConversationReply` wrapping the unchanged response DTO. That setting is required: ingress is the only command path, so the Host fails startup without it. Poison (no member, unknown name, bad body) is dead-lettered after a 400 reply; a storage/Orleans failure is abandoned for broker retry, and grain idempotency makes the redelivery repeat the same acceptance. There are no HTTP command routes (Phase 52.1 Task 7 removed them); ForgeAPI is the only sender. Queries (conversation, events, run history, command receipt, directory, evaluation, hands work poll) stay direct HTTP.
- Run outcome (Incident 2026-09-30): the runner owns it. `ConversationGrain` is the only grain and makes no grain calls, so a Host restart mid-turn neither declares an interruption nor can deadlock; the runner's own Completed/Interrupted/Failed progress is the truth. A run whose runner never reports stays active until the turn is cancelled.
- One atomic commit (Phase 54): `ConversationGrain` is a `JournaledGrain` on the CustomStorage provider. Each mutating call decides one `ConversationTransition` (events with their sequences and ids, plus internal facts) and raises it as a conditional event; the event store commits the `s-state` row (ETag-checked), the `0-{seq}` event rows and their `1-{eventId}` receipts in one entity-group transaction. A conditional event that loses to another writer is re-decided once against fresh state, where the receipt row decides "already accepted". Activation is one `s-state` read.
- Outbox and live publish: an owed mission command is committed in state before it is sent, a reminder registered before the commit retries it, and the send (`MessageId` = `CommandId`) is recorded after Service Bus accepts it. A send failure propagates for broker redelivery. Only a confirmed transition's events are published to live observers (below). Event JSON (bodies excluded) is capped at 30 KiB so it fits a Table string property.
- Bodies (Phase 54 Task 8, claim-check): every string a user, model or tool sizes (message text, runner error reasons, tool/hands arguments and results, goals, inputs, the saved continuation, composed memory) is stored once in Blob at `{escaped-tenant}/{conversationId:N}/bodies/{bodyId:N}` through [`IConversationBodyStore`](Persistence/IConversationBodyStore.cs), the Host's one Blob seam. Producers send each body as chunks (`message_kind=bodyChunk`, at most 192 KiB) before the fact or command that references it: on the progress session, and on ingress with a 202 reply per chunk. Each chunk is a Put Block (its `MessageId` is the producer's and never checked); [intake](Api/ConversationBodyIntake.cs) commits the block list create-only and verifies size and SHA-256 before any grain call, and checks every reference is owned by its message and at most 4 MiB. Missing chunks fail a run's progress fact (Error + Failed) and answer an ingress command 400 `bodyIncomplete`; a different body under a reused id is a rejection / 409. The grain holds only references and compares them by id and hash; its commit does no Blob I/O. Event and receipt rows carry a `Bodies` column. [`ConversationBodyHydrator`](Persistence/ConversationBodyHydrator.cs) fills the text back in at every serving point (events, SSE replay and live, snapshots and the evaluation projection, Project run history, the hands work query), so client-facing events are unchanged. Forge-authored fixed text is not a body and stays inline.
- Binary mission content: the same `IConversationBodyStore` adds internal `StageContentAsync`, `CommitContentAsync` and `ReadContentAsync` primitives. Fixed keys are `{escaped-tenant}/{conversationId:N}/contents/{contentId:N}/{descriptor|receipts/000000|payload}`. Generated Contracts0.9.0 descriptors and 64-byte chunk SHA-256 receipts are create-only before block staging; conflicting retries cannot replace bytes. Commit checks deterministic owner/slot identity, all receipts/blocks, exact length and SHA-256; a bad new candidate is deleted only with its own ETag. Reads stream within the declared bound and require both descriptor and payload integrity. Empty content still requires its empty-chunk receipt. Stage `Committed` means a durable chunk, commit `Committed` means verified complete storage. Canonical named-input admission adopts these references before the content query can serve them; no expiry worker or second content registry is introduced.
- Command replies never carry bodies (B13): `ClaimMissionHandsWork` answers status, reason and the claimed request id; `StartEvaluation` answers ids and status. The work item and the projection are read by query.
- Body route (B10): `GET /conversations/{id}/bodies/{bodyId}` returns a committed body's bytes to its member (forge-runner reads command bodies here). Another member's, an unknown, or a staged-only body is 404.
- Progress settlement: the progress consumer runs up to 8 sessions (conversations) at once, one message at a time per session, so one wedged conversation cannot stall the others. A handler failure is abandoned, so the broker counts it and dead-letters it at the queue's max delivery count; the dead-letter handler records Error then Failed, and gives up (logged, completed) if even that fails.
- Live-only reply deltas (Phase 53.8): a runner `ParticipantDelta` progress message goes to `ConversationGrain.PublishDeltaAsync`, which checks the conversation and its active run and publishes it to the grain's observers at the last confirmed sequence. No event row, no state commit, no effect on memory. The progress handler never throws on a delta (a failed publish is Rejected and completed). The dead-letter handler ignores a delta, and `RecordProgressAsync` rejects one, so a delta can never be stored. The events route takes `deltas=true`: the SSE writer then writes a delta only when its sequence equals the reader's cursor, with no `id:` line, and never moves the cursor. A redelivered delta (same `EventId`) is written once per connection (the last 128 ids, Phase 54 F4).
- SSE gap rule (Phase 54): the SSE writer writes a live event only at the reader's cursor + 1. One at or below the cursor is skipped; one further ahead (a missed publish) first replays the missing range from the Table in order. If the Table still lacks it, the writer logs a warning and ends the stream, so the client reconnects from its last `id:`.
- Live fan-out (Phase 54 F1/F2): one path — grain observers → the Host's [`ConversationEventHub`](Api/ConversationEventHub.cs) → SSE. The first SSE reader of a conversation on a Host creates one `IConversationEventObserver` and subscribes it on the grain; the last reader leaving unsubscribes and deletes it. The grain holds observers in memory only (Orleans `ObserverManager`, 2-minute lease) and notifies them one-way after each confirmed commit, so a dead or slow Host never blocks a commit. Every 30 s each Host resubscribes its observers (restoring a list lost when the grain reactivates on another silo) and tells its readers to catch up from the Table from their cursor (the SSE gap rule's replay). Correct on any number of silos; the Host runs one replica.
- Grain concurrency and timeouts (Phase 54): `PublishDeltaAsync`, `SubscribeAsync` and `UnsubscribeAsync` are `[AlwaysInterleave]` (F3): synchronous, reading only confirmed state or the in-memory observer set, so a delta never waits behind a commit held in storage. `GetMissionHandsWorkAsync`, `GetSnapshotAsync`, `ReadAfterAsync` and `ReadProjectCommandAsync` are `[ReadOnly]`: they may overlap each other on one activation, never a mutating call. `ReadProjectRun*` stay exclusive because they advance the ETag-guarded run index. `RecordProgressAsync` has a 2-minute response timeout so a storage stall does not burn progress redeliveries (under the 5-minute lock renewal); every other call keeps Orleans' 30 s default.
- Mission Conversation memory (Phase 53.3, bodies Phase 54 B14, format Phase 58): a new turn's command references a `MissionInput` body composed by `ConversationGrain` from its own events' bodies — the **earlier** turns only (the new message stays in `Goal`), latest attempt only, as a Contracts `MissionHistory` (`MissionHistoryJson`). Each turn is a user message then an assistant message: the answer when it completed, or a placeholder reply — `(no reply: run failed)`, `(no reply: rejected)`, `(no reply: run interrupted)`, or `(no reply)` for a completion without an answer — so roles always alternate. Oldest whole turns are dropped first until goal bytes plus history JSON bytes fit a fixed 32 KiB budget. A turn larger than the budget is left out; a new message that leaves under 1 KiB of budget sends no memory. The composed text is written to Blob from committed state just before the command is sent. `Goal` stays the user's text; a hands or tool continuation carries the start command's `MissionInput` reference (the same body, not re-composed or re-written).
- Every `private-mission-command` message carries `MemberId`, stamped from the owner at dispatch, so forge-runner settles each run segment to the member.

## Related documentation

- [Durable conversations](https://github.com/katasec/mission-control-language/blob/main/docs/design/durable-conversations.md)
- [Security architecture](https://github.com/katasec/mission-control-language/blob/main/docs/design/security-architecture.md)
- [Phase 43.23 completed ownership evidence](https://github.com/katasec/mission-control-language/blob/main/docs/phases/phase-43.23-domain-ownership_completed.md)

- Generic exec output chunks reuse the existing progress queue and binary content store. The Host checks the active producing run and deterministic output slot, verifies all bytes before accepting the Artifact fact, and exposes accepted descriptors through the existing canonical content-read route. Missing/corrupt content and cumulative 32-file/100 MiB limits fail the run; storage outages retain broker retry.
