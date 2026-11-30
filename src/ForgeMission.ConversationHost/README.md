---
type: software-component
title: Conversation Host
description: The durable service that holds every forge run as one ordered conversation, coordinates Hands, and dispatches mission commands to forge-runner.
resource: src/ForgeMission.ConversationHost
tags: [host, conversations, orleans, durable]
---

# Conversation Host

## Purpose

Hold every `forge run` as one Mission Conversation: accept its turns, order every fact into one
durable event log, coordinate Hands on the client, dispatch mission commands to forge-runner, and
serve the log for replay, live streaming and the run telemetry viewer.

## Why this exists

One service must serialize each conversation's changes and keep its canonical state, so reconnects
and at-least-once delivery can never create a competing history.

## Owns

- The Orleans `ConversationGrain`, sequence allocation, command and progress acceptance, Table and
  Blob persistence, and the Project-keyed Mission Conversation directory (the run list).
- Hands attachment, request/result correlation, cancellation and crash recovery on the grain.
  `AwaitingHands` is an ordered durable fact, never a fallback.
- Named mission inputs: binary input staging, admission and the canonical content read route.
- HTTP/SSE reads and the Service Bus queues of the Conversation context.
- The owner link: a conversation's tenant is the platform member that created it (`MemberId:N`), so
  every grain, Table partition and blob path is scoped by `(MemberId, id)`.

## Does not own

- Mission reasoning or provider execution (forge-runner).
- Platform identity, platform keys or billing (forge-platform), or Hands' local tool execution
  (forge-client).

## Change admission

A change belongs here only if it advances this component's reason for existence. For mission
execution, caller identity, billing or local tools, compose with forge-runner, ForgeAPI or
forge-client instead.

## Use these pieces

- [Service composition and health entry point](Program.cs)
- [Transport-neutral handlers and HTTP/SSE reads](Api/ConversationApiEndpoints.cs)
- [The commands and their replies](Api/ConversationCommandMessages.cs)
- [`conversation-ingress` consumer and `conversation-reply` sender](Messaging/Ingress/ConversationIngressEntryPoint.cs)
- [Canonical conversation owner](Grains/ConversationGrain.cs), its [journaled state](Grains/ConversationState.cs) and [transitions](Grains/ConversationTransition.cs)
- Boundary coverage: [API routes](../../tests/ForgeMission.ConversationHost.Tests/ConversationApiTests.cs), [grain recovery](../../tests/ForgeMission.ConversationHost.Tests/ConversationGrainTests.cs), and [persistence](../../tests/ForgeMission.ConversationHost.Tests/ConversationPersistenceTests.cs)

## Communicates with

```mermaid
flowchart LR
  Edge[ForgeAPI edge] -->|conversation-ingress commands| Host
  Host -->|conversation-reply| Edge
  Edge -->|queries + SSE, managed identity and member| Host
  Viewer[ForgeUI] -->|project and run reads, managed identity and member| Host
  Host -->|ordered events| Store[Conversation Table / Blob]
  Host -->|private-mission-command queue| Runner[forge-runner]
  Runner -->|private-conversation-progress queue| Host
  Runner -->|bodies + input content, managed identity and member| Host
```

## Commands and reads

- Commands arrive only on `conversation-ingress` (`ConversationIngress:FullyQualifiedNamespace`,
  managed identity): `CreateMissionConversation`, `RenameMissionProject`, `SubmitMissionTurn`, `StageMissionContentChunk`,
  `CancelMissionTurn`, and the Hands commands `AttachMissionHands`, `DetachMissionHands`,
  `ClaimMissionHandsWork`, `SubmitMissionHandsResult`, `CancelMissionHandsAttempt`,
  `RecoverMissionHandsInFlight`. Each is answered on the session-enabled `conversation-reply` queue
  (`SessionId` = the request's `ReplyToSessionId`, `CorrelationId` = its `MessageId`) with a
  `ConversationReply` wrapping the response DTO. The Host fails startup without that setting.
  Poison (no member, unknown name, bad body) is dead-lettered after a 400 reply; a storage or
  Orleans failure is abandoned for broker retry, and grain idempotency makes the redelivery repeat
  the same acceptance.
- Reads are direct HTTP: `GET /mission-projects` (project IDs), `GET /mission-project-summaries`
  (project IDs and names), `GET /mission-projects/{projectId}/name` (one project name),
  `GET /conversations/{id}` (snapshot), `GET /conversations/{id}/events`
  (SSE), `GET /mission-conversations/{projectId}` (run list), `POST /mission-hands/work` (Hands
  poll), `GET /conversations/{id}/contents/{contentId}` (input and output content) and
  `GET /conversations/{id}/bodies/{bodyId}` (forge-runner reads command bodies here).
- On private HTTP ingress, the Host validates the Entra workload bearer and authorizes its caller
  policy before reading `X-Forge-Member-Id`. `ConversationReadAuth` requires the workforce
  `TenantId`, resource `Audience`, and managed identity object IDs `ViewerPrincipalId`,
  `ApiPrincipalId`, and `RunnerPrincipalId`. ForgeUI may read projects, run lists, snapshots and
  events. ForgeAPI may read run lists, snapshots, events and Hands work. The runner may read
  bodies and content. Every lookup is scoped to the relevant member. Ingress messages retain
  their `member_id` contract.

## Important flows and constraints

- The Host is the only writer of the Conversation store and the only grain caller; other services
  never read its stores directly. Queue delivery is at least once; stable ids and grain acceptance
  make recovery idempotent.
- Project names are scoped to the directory's member and project partition. A launch can seed the
  first name. An explicit rename writes the name and its command receipt atomically. Replaying the
  receipt returns its accepted name.
- One atomic commit (Phase 54): `ConversationGrain` is a `JournaledGrain` on the CustomStorage
  provider. Each mutating call decides one `ConversationTransition` (events with their sequences and
  ids, plus internal facts) and raises it as a conditional event; the event store commits the
  `s-state` row (ETag-checked), the `0-{seq}` event rows and their `1-{eventId}` receipts in one
  entity-group transaction. A conditional event that loses to another writer is re-decided once
  against fresh state, where the receipt row decides "already accepted". The `s-state` row stores
  `ConversationPurpose` and `ConversationRunStatus` as numbers; see those enums before changing them.
- Outbox and live publish: an owed mission command is committed in state before it is sent, a
  reminder registered before the commit retries it, and the send (`MessageId` = `CommandId`) is
  recorded after Service Bus accepts it. Only a confirmed transition's events are published to live
  observers. Event JSON (bodies excluded) is capped at 30 KiB so it fits a Table string property.
- Run outcome: the runner owns it. A Host restart mid-turn neither declares an interruption nor can
  deadlock; the runner's Completed/Interrupted/Failed progress is the truth. A run whose runner never
  reports stays active until the turn is cancelled.
- Package admission: the Host validates a mission's immutable package (with published Core) before
  queueing it and again at the grain, including declared assets (path, bytes, hash). Invalid content
  never reaches forge-runner. A temporary check allows at most one provider profile, `default` or
  `anthropic`, matching the deployed runner.
- Hands: a forge-runner pause becomes one `MissionHandsRequested` fact (`MissionHandsAwaiting` when
  no client is attached). One client claims it (`MissionHandsInFlight`) and submits the result
  (`MissionHandsResult`); the Host then owes one deterministic `ContinueAfterTool` command. A cancel
  records `MissionHandsCancelled`. A fresh attachment that cannot prove the old client stopped
  recovers with `RecoverMissionHandsInFlight`, which records `MissionHandsInterrupted` and never
  redelivers the request. The runner's saved continuation is kept only in Host state; it never
  appears in a client-facing event, snapshot or work item.
- Produced files (Contracts 0.13.0): a pause's produced-file manifest is checked against this run's
  canonical output Artifacts before it is kept, and the correlated result copies it into the
  continuation command. An invalid manifest on a current pause fails the run (Error + Failed).
  Output chunks reuse the progress queue and content store; missing or corrupt content and the
  32-file/100 MiB run limit fail the run.
- Named inputs (`forge run --input`): ForgeAPI stages binary input chunks on the ingress queue
  (`StageMissionContentChunk`); staging alone creates no run or state. `SubmitMissionTurn` carries
  either text or a named-input bag, validates the names against the mission with Core, verifies and
  adopts every staged artifact, then records the turn. `/contents/{contentId}` serves only content an
  accepted turn or output Artifact names, with exact bytes, Content-Type, a SHA-256 ETag and
  `X-Forge-Content-Id`/`X-Forge-Content-Sha256`; foreign or unadopted content is 404, missing or
  corrupt bytes 503. Workspace input is rejected.
- Bodies (Phase 54, claim-check): every user, model or tool sized string (turn text, runner error
  reasons, Hands arguments and results, inputs, the saved continuation, composed memory) is stored
  once in Blob at `{escaped-tenant}/{conversationId:N}/bodies/{bodyId:N}` through
  [`IConversationBodyStore`](Persistence/IConversationBodyStore.cs). Producers send each body as
  chunks (`message_kind=bodyChunk`, at most 192 KiB) before the fact or command that references it.
  [Intake](Api/ConversationBodyIntake.cs) commits the block list create-only and verifies size and
  SHA-256 before any grain call. Missing chunks fail a progress fact (Error + Failed) and answer a
  command 400 `bodyIncomplete`; a different body under a reused id is a rejection or 409.
  [`ConversationBodyHydrator`](Persistence/ConversationBodyHydrator.cs) fills text back in at every
  serving point (events, SSE, the Hands work query). Command replies never carry bodies.
- Binary content keys are `{escaped-tenant}/{conversationId:N}/contents/{contentId:N}/{descriptor|receipts/000000|payload}`;
  descriptors and chunk receipts are create-only, so a conflicting retry cannot replace bytes.
- Turn memory (Phase 58): a new turn's command references a `MissionInput` body composed from the
  conversation's earlier turns (latest attempt only) as a `MissionHistory`: user then assistant per
  turn, with a fixed placeholder when a turn has no answer. Oldest whole turns are dropped until goal
  plus history fit 32 KiB; a new message that leaves under 1 KiB sends no memory. A Hands continuation
  carries the start command's reference.
- Progress settlement: up to 8 conversations at once, one message at a time each. A handler failure
  is abandoned and dead-lettered at the queue's max delivery count; the dead-letter handler records
  Error then Failed.
- Live reply deltas (Phase 53.8): a runner `ParticipantDelta` is published to the grain's observers at
  the last confirmed sequence and never stored. The events route streams them only with
  `deltas=true`; a redelivered delta is written once per connection.
- SSE gap rule: a live event is written only at the reader's cursor + 1; a gap is first replayed from
  the Table, and a gap the Table cannot fill ends the stream so the client reconnects.
- Live fan-out (Phase 54): grain observers → the Host's [`ConversationEventHub`](Api/ConversationEventHub.cs)
  → SSE. Observers live in memory with a 2-minute lease and are renewed every 30 s, so a dead Host
  never blocks a commit.
- Grain concurrency: deltas and observer calls are `[AlwaysInterleave]`; snapshot, event, content and
  Hands-poll reads are `[ReadOnly]`. `RecordProgressAsync` has a 2-minute timeout; every other call
  keeps Orleans' 30 s default.
- Every `private-mission-command` message carries `MemberId`, stamped from the owner at dispatch, so
  forge-runner settles each run segment to that member.

## Related documentation

- [How conversations work](https://github.com/katasec/mission-control-language/blob/main/docs/design/how-conversations-work.md)
- [Security architecture](https://github.com/katasec/mission-control-language/blob/main/docs/design/security-architecture.md)
