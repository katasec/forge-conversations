---
type: software-component
title: Durable Conversation Contracts
description: Versioned, transport-neutral messages for durable conversation commands, events, and projections.
resource: src/ForgeMission.Conversations.Contracts
tags: [contracts, conversations, durable]
---

# Durable Conversation Contracts

## Purpose

Provide the small shared vocabulary for the durable Conversation service and its callers.

## Why this exists

Durable conversation facts need stable identities and shapes without coupling every caller to HTTP, Orleans, Azure, or mission execution.

## Owns

- Versioned conversation commands, event/snapshot/projection records, JSON source generation, and deterministic IDs.
- Additive binary mission-content values (0.9.0): `MissionContentReference`, `MissionNamedInputs`,
  `StageMissionContentChunkRequest`, `GetMissionContentRequest`, and `MissionContentKind`.
  `MissionContentLimits` fixes 100 MiB per content/combined binary inputs, 32 inputs and a 32 KiB
  descriptor envelope. Chunk size remains `ConversationBodyLimits.ChunkBytes` (192 KiB), and later
  producers reuse `ConversationDeterministicIds.Body` for identity. Generated JSON uses camelCase,
  `input`/`output` kind names and base64 chunk bytes. These are inert descriptors: they grant no
  read authority and do not prove integrity. Host admission later owns ownership, hashes, bounds,
  name validation and adoption. Contracts 0.10.0 registers only `StageMissionContentChunk`;
  `GetMissionContent` remains inert and grants no read authority.
- Named Mission turns (0.10.0) carry exactly one `Text` or `MissionNamedInputs` bag. The original
  three-argument submit constructor is retained. `Workspace` has its final typed shape but is
  rejected until workspace authority is implemented. `StrictMissionInputs` rejects duplicate
  JSON properties only at the named-input boundary; other DTO paths retain their JSON policy.
  Ingress uses the existing body protocol for `mission-inputs`, and commands preserve trailing
  `NamedInputs`/`Workspace` body references. Binary chunks use raw broker bytes and exact shared
  `MissionContentChunkProperties` types: `long content_bytes`, `int chunk_index/chunk_count`, and
  string identities, slot, hash, media type and `content_kind=input`. Sends have fresh reply IDs;
  Host content receipts determine retries.
- Additive generic mission-hands launch, attachment, request, and typed-result records. They contain no Project root, credential, Bob handle, or forge-runner transcript.
- The additive immutable durable-package and generic Mission Hands vocabulary; package content has no provider or credential fields. Contracts 0.11.0 carries optional declared `Assets` (path, content type, bytes and SHA-256). Contracts 0.14.0 deletes the asset `Executable` flag: scripts run through their interpreter, so serialized assets carry no `executable` property and old JSON that still has one deserializes with it ignored. Missing/null/empty assets preserve existing packages, constructor and generated JSON. Core validates all asset paths, hashes and collisions at Host admission and Runner staging; the transport grants no new execution authority.
- The Phase 52.1 command-bus vocabulary: `ConversationMessageNames` (18 commands), `ConversationBusProperties`, `ConversationMemberHeader`, `ConversationReply`, and `ConversationCommand.MemberId` (the owner forge-runner settles to).
- `ConversationCommand.MissionInput` (Phase 53.3; format Phase 58, 0.8.0): the Host-composed **earlier turns** of a Mission Conversation as a `MissionHistory` body — `{"messages":[{"role":"user","text":"…"},{"role":"assistant","text":"…"}]}`, oldest first, roles alternating — written and read only through `MissionHistoryJson` (UTF-8 text, no `\uXXXX` escapes). It never holds the new message: `Goal` stays what the user typed. A continuation of the turn carries the start command's reference. Null means no history. There is no other format.
- `ConversationEventKind.ParticipantDelta` and `ReadConversationEventsRequest.IncludeDeltas` (Phase 53.8): a live-only piece of a reply, never stored, sent only to a reader that opts in. Its `Sequence` is the last durable sequence. A reader on Contracts 0.5.0 or older fails on the unknown kind, which is why the flag defaults to false.
- Claim-check bodies (Phase 54 Task 8, 0.7.0): `ConversationBodyReference`, `ConversationBodyLimits` (4 MiB per body, 192 KiB chunks), `ConversationBodyChunkProperties` (`message_kind=bodyChunk` on both queues), `ConversationBodyFields`, `ConversationBodies` (create, chunk, compare, the Host body route) and `ConversationDeterministicIds.Body`/`BodyChunk`. Every body field on `ConversationProgress` and `ConversationCommand` is a reference; `ConversationProgress.DeltaText` is the only inline text (deltas only). The nine body-bearing commands travel on ingress as `*Ingress` records produced by `ConversationIngressBodies` (a converter returns null for a missing required body field: the edge answers 400 `invalidRequest`); clients keep sending the unchanged request records to the edge. A chunk's `MessageId` is the producer's choice and never validated: the runner uses `ConversationDeterministicIds.BodyChunk`, the edge a fresh id per chunk. `ConversationEvent` and `ConversationSnapshot` keep their inline shape: the Host hydrates them.
- Command replies never carry bodies (B13): `ClaimMissionHandsWorkResponse` (status, reason, tool request id) and `StartEvaluationResponse` (ids and status). The data is read through `GetMissionHandsWork` and `GetEvaluation`.
- Additive Mission Conversation turn and hidden Evaluation messages. They carry immutable package values and IDs only; no Project path, attachment, capability authority, credential, or local root crosses this vocabulary.

## Does not own

- HTTP/SSE routes, grain sequencing, queues, Table/Blob state, or forge-runner reasoning.
- Caller authentication, platform keys, billing, Desktop state, or Bob’s local capability policy/execution.

## Change admission

A change belongs here only if it advances this component’s reason for existence.

For transport, storage, execution, or caller-policy behavior, compose with the Host, forge-runner, or caller-specific owner instead.

## Use these pieces

- [Conversation contracts and route messages](ConversationContracts.cs)
- [Edge message names: 18 bus commands, 10 direct queries, bus properties, member header, reply](ConversationMessages.cs)
- [JSON context](ConversationContractsJsonContext.cs) and [deterministic IDs](ConversationDeterministicIds.cs)
- [Binary mission content vocabulary and fixed limits](MissionContentContracts.cs)
- Boundary coverage: [serialization](../../tests/ForgeMission.ConversationHost.Tests/ConversationContractsRoundTripTests.cs) and [contract isolation](../../tests/ForgeMission.ConversationHost.Tests/ConversationContractsBoundaryTests.cs)

## Communicates with

```mermaid
flowchart LR
  Caller[Application / adapter] -->|typed command or query| Contracts
  Contracts -->|shared messages| Host[Conversation Host]
  Host -->|private-mission-command| Runner[forge-runner]
  Runner -->|private-conversation-progress| Host
```

## Important flows and constraints

- Event sequence numbers are assigned by the Host, never forge-runner.
- Preserve enum ordering and additive record evolution: the Host's persisted JournaledGrain state row (in `forgeconversationevents`) and wire clients rely on them.
- Project Mission messages deliberately contain no capability declaration; a direct caller cannot grant local-tool authority.

## Related documentation

- [How conversations work](https://github.com/katasec/mission-control-language/blob/main/docs/design/how-conversations-work.md)
- [Durable conversations (historical design)](https://github.com/katasec/mission-control-language/blob/main/docs/design/durable-conversations.md)
- [Phase 43.23 completed ownership evidence](https://github.com/katasec/mission-control-language/blob/main/docs/phases/phase-43.23-domain-ownership_completed.md)

- Contracts 0.12.0 adds optional `Content` and workspace-relative `RelativePath` to the existing Artifact reference, preserving its three-argument constructor and deconstruction. Output chunk messages use the existing binary envelope with a producing `run_id`; no public upload route or additional queue is introduced.
- Contracts 0.13.0 adds server-only optional `ProducedFiles` body references to progress and
  continuation commands. `MissionProducedFile[]` uses generated JSON and the fixed
  `mission-produced-files` body field. `MissionProducedFiles` validates the inert output grammar,
  producing step/attempt, run-derived identity and bounds: 32 KiB JSON, 32 files, 100 MiB total,
  256-byte UTF-8 paths/step keys and 128-byte filenames. Host alone checks canonical Artifact
  membership. No manifest reference enters public events, snapshots or Hands work items.
  `ConversationQueryNames.GetMissionContent` names the existing binary-read DTO for the later
  authenticated edge projection; naming the query grants no read authority.
