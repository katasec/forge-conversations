---
type: software-component
title: Durable Conversation Contracts
description: Versioned local run commands, receipts, mission inputs, and conversation history.
resource: src/ForgeMission.Conversations.Contracts
tags: [contracts, conversations, durable]
---

# Durable Conversation Contracts

## Purpose

The shared vocabulary of the Conversation Host, ForgeAPI (forge-platform), and Forge Client.
Package `Katasec.Forge.Conversations.Contracts`.

## Why this exists

Durable conversation facts need stable identities and shapes without coupling every caller to
HTTP, Orleans, Azure or mission execution. Every type here is AOT-safe and has no Host, Orleans,
Azure or provider dependency.

## Owns

- Mission Conversation messages include `CreateMissionConversation`, `RenameMissionProject`,
  `StartLocalMissionTurn`, `CancelMissionTurn`, and the run list (`ListMissionConversations`). Start
  reuses `SubmitMissionTurnRequest` and `SubmitMissionTurnIngress` for text or named inputs.
- The event log: `ConversationEvent`, `ConversationEventKind` (each member names the feature that
  writes it), `ConversationSnapshot`, `ConversationPurpose` and `ConversationRunStatus` (stored as
  numbers by the Host; each member's number is fixed) and `ReadConversationEventsRequest`.
- The immutable mission package and launch (`DurableMissionLaunch`, `DurableMissionPackage`,
  declared assets and the optional `MissionModelSelection`). The selection carries only provider
  and model.
- Historical contract shapes include `ConversationCommand`, `ConversationProgress`, Hands
  records, `MissionHistory`, and the produced-file manifest. The Host still reads accepted
  command receipts and serves historical events.
- Claim-check bodies: `ConversationBodyReference`, `ConversationBodyLimits` (4 MiB per body,
  192 KiB chunks), `ConversationBodyChunkProperties`, `ConversationBodyFields`, `ConversationBodies`
  and the `*Ingress` records that `ConversationIngressBodies` makes from client requests.
- Local run history facts, lease and receipts. `StrictLocalRun` supplies JSON metadata for
  local start, append, renewal and ingress. A local fact ingress header holds body references,
  and its chunk envelope carries raw bytes.
- Binary mission content: `MissionContentReference`, `MissionNamedInputs`,
  `StageMissionContentChunkRequest`, `MissionContentKind` and
  `MissionContentLimits` (100 MiB per content and for all binary inputs together, 32 inputs,
  32 KiB descriptor). These are inert descriptors: the Host checks ownership, hashes and bounds.
- The live edge vocabulary is listed by `ConversationMessageNames.All` (ingress) and
  `ConversationQueryNames.All` (direct reads). `ConversationBusProperties`, `ConversationMemberHeader`
  and `ConversationReply`.
- Source-generated JSON (`ConversationContractsJsonContext`, camelCase, string enums) and
  deterministic ids (`ConversationDeterministicIds`).

## Does not own

- HTTP/SSE routes, grain sequencing, queues, Table/Blob state or mission execution.
- Caller authentication, platform keys, billing or Hands' local tool policy.

## Use these pieces

- [Conversation contracts](ConversationContracts.cs) and [message names](ConversationMessages.cs)
- [Hands and package contracts](MissionHandsContracts.cs), [ingress records](ConversationIngressMessages.cs)
- [Local run contracts](LocalRunContracts.cs)
- [JSON context](ConversationContractsJsonContext.cs) and [deterministic ids](ConversationDeterministicIds.cs)
- [Binary mission content](MissionContentContracts.cs) and [produced files](MissionProducedFiles.cs)
- Boundary coverage: [serialization](../../tests/ForgeMission.ConversationHost.Tests/ConversationContractsRoundTripTests.cs) and [contract isolation](../../tests/ForgeMission.ConversationHost.Tests/ConversationContractsBoundaryTests.cs)

## Important constraints

- The Host assigns event sequence numbers.
- Never renumber `ConversationPurpose` or `ConversationRunStatus`: the Host's `s-state` row stores
  them as numbers. `ConversationEventKind` is stored by name in the event rows and
  `MissionHandsStatus` travels by name in Hands replies; both keep fixed numbers too, because
  consumers built on an older Contracts have those numbers compiled in.
- `ConversationEvent` and `ConversationSnapshot` keep their inline text shape; the Host hydrates
  bodies before serving them. Command replies never carry bodies.

## Versions

- 0.19.0 accepts `gpt-6-luna` with the `openai` provider for hosted missions.
- 0.18.0 adds the optional provider/model selection and the shared supported-pair check.
- 0.17.0 (Phase 78.1): optional launch project name, project summaries, rename command and shared
  display name validation.
- 0.16.0 (Phase 79): deleted the unused `ConversationBodyFields.Input` and `ProjectGoal`; comments
  and docs now name each member's writer. Breaking.
- 0.15.0 (Phase 79): deleted the generic StartConversation/SubmitConversationCommand/SubmitToolResult
  path, the Project Mission and Evaluation families, RetryMissionTurn, BeginMissionHandsConfirmation,
  the approval/tool event kinds and payloads, and the unused purposes. Breaking.
- 0.14.0: removed the asset `Executable` flag. 0.13.0: produced-file manifests. 0.12.0: output
  content on Artifact references. 0.11.0: package assets. 0.10.0: named Mission turns.

## Related documentation

- [How conversations work](https://github.com/katasec/mission-control-language/blob/main/docs/design/how-conversations-work.md)
