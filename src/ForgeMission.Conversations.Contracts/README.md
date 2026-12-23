---
type: software-component
title: Durable Conversation Contracts
description: Versioned, transport-neutral messages for forge run conversations, Hands, mission inputs, and the Host ↔ runner queues.
resource: src/ForgeMission.Conversations.Contracts
tags: [contracts, conversations, durable]
---

# Durable Conversation Contracts

## Purpose

The shared vocabulary of the Conversation Host and its callers: ForgeAPI (forge-platform),
forge-client and forge-runner. Package `Katasec.Forge.Conversations.Contracts`.

## Why this exists

Durable conversation facts need stable identities and shapes without coupling every caller to
HTTP, Orleans, Azure or mission execution. Every type here is AOT-safe and has no Host, Orleans,
Azure or provider dependency.

## Owns

- Mission Conversation messages: `CreateMissionConversation`, `RenameMissionProject`, `SubmitMissionTurn` (exactly one
  `Text` or `MissionNamedInputs` bag; `Workspace` is typed but rejected), `CancelMissionTurn`, and
  the run list (`ListMissionConversations`).
- Hands messages: attach, detach, claim, work poll, result, cancel and in-flight recovery, with
  `MissionHandsStatus` and `MissionToolOutcome`.
- The event log: `ConversationEvent`, `ConversationEventKind` (each member names the feature that
  writes it), `ConversationSnapshot`, `ConversationPurpose` and `ConversationRunStatus` (stored as
  numbers by the Host; each member's number is fixed) and `ReadConversationEventsRequest`.
- The immutable mission package and launch (`DurableMissionLaunch`, `DurableMissionPackage`,
  declared assets and the optional `MissionModelSelection`). The selection carries only provider
  and model. Hosted services own provider credentials and endpoints.
- The Host ↔ runner queue bodies: `ConversationCommand` (`StartMission`, `ContinueAfterTool`),
  `ConversationProgress`, `MissionHistory` (turn memory) and the produced-file manifest.
- Claim-check bodies: `ConversationBodyReference`, `ConversationBodyLimits` (4 MiB per body,
  192 KiB chunks), `ConversationBodyChunkProperties`, `ConversationBodyFields`, `ConversationBodies`
  and the `*Ingress` records that `ConversationIngressBodies` makes from client requests.
- Local run history facts, lease and receipts. `StrictLocalRun` supplies JSON metadata for
  local start, append, renewal and ingress. A local fact ingress header holds body references,
  and its chunk envelope carries raw bytes.
- Binary mission content: `MissionContentReference`, `MissionNamedInputs`,
  `StageMissionContentChunkRequest`, `GetMissionContentRequest`, `MissionContentKind` and
  `MissionContentLimits` (100 MiB per content and for all binary inputs together, 32 inputs,
  32 KiB descriptor). These are inert descriptors: the Host checks ownership, hashes and bounds.
- The edge vocabulary: `ConversationMessageNames` (commands on `conversation-ingress`),
  `ConversationQueryNames` (direct reads), `ConversationBusProperties`, `ConversationMemberHeader`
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

- Event sequence numbers are assigned by the Host, never by forge-runner.
- Never renumber `ConversationPurpose` or `ConversationRunStatus`: the Host's `s-state` row stores
  them as numbers. `ConversationEventKind` is stored by name in the event rows and
  `MissionHandsStatus` travels by name in Hands replies; both keep fixed numbers too, because
  consumers built on an older Contracts have those numbers compiled in.
- `ConversationEvent` and `ConversationSnapshot` keep their inline text shape; the Host hydrates
  bodies before serving them. Command replies never carry bodies.
- `ConversationCommand` (`Capabilities`, `ProjectGoal`) and `ConversationProgress` (`Approval`,
  `ToolRequest`, `ToolResult`) still carry fields from deleted features; they are always empty and
  go when forge-runner drops them.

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
