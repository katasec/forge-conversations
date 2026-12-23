---
type: software-component
title: Conversation Host
description: Durable admission, leases, and ordered history for forge run.
resource: src/ForgeMission.ConversationHost
tags: [host, conversations, orleans, durable]
---

# Conversation Host

## Purpose

Hold every `forge run` as one Mission Conversation. The Host admits the local turn, orders the
facts reported by Forge Client, and serves the durable history for live viewing and replay.

## Owns

- The Orleans `ConversationGrain`, sequence allocation, local run leases, Table and Blob
  persistence, and the project directory.
- Staging binary inputs and reported outputs, validating fact ordering, and publishing only
  confirmed events to viewers.
- The owner link. A conversation belongs to the platform member that created it (`MemberId:N`).
  Every grain, Table partition, and Blob path is scoped by member and conversation ID.

Forge Client executes the pipeline and calls its selected model. ForgeAPI authenticates platform
keys with Billing and applies the existing credit check when it starts a turn.

## Use these pieces

- [Service composition and health entry point](Program.cs)
- [Command handlers and replies](Api/ConversationCommandMessages.cs)
- [Ingress consumer and reply sender](Messaging/Ingress/ConversationIngressEntryPoint.cs)
- [HTTP reads](Api/ConversationApiEndpoints.cs) and [SSE](Api/ConversationSseWriter.cs)
- [Conversation grain](Grains/ConversationGrain.cs), [journaled state](Grains/ConversationState.cs), and [transitions](Grains/ConversationTransition.cs)
- [Local run and lease](Grains/ConversationGrain.LocalRun.cs) and [fact admission](Grains/ConversationGrain.LocalRunFacts.cs)

## Communicates with

```mermaid
flowchart LR
  Client[Forge Client] -->|authenticated commands and reads| Edge[ForgeAPI]
  Edge -->|conversation-ingress| Host
  Host -->|conversation-reply| Edge
  Edge -->|reads and SSE with workload identity and member| Host
  Viewer[ForgeUI] -->|project and run reads with workload identity and member| Host
  Host -->|ordered events and payloads| Store[Conversation Table and Blob]
```

## Commands and reads

- `conversation-ingress` accepts `CreateMissionConversation`, `RenameMissionProject`,
  `StartLocalMissionTurn`, `RenewLocalRun`, `AppendLocalRunFact`, `CancelMissionTurn`,
  `StageMissionContentChunk`, and `StageLocalRunFactChunk`. The Host answers in the request's
  session on `conversation-reply` and correlates the reply with the request's message ID.
  Poison messages are dead-lettered after a 400 reply. Storage and Orleans failures are abandoned
  for broker retry. The edge-facing `ConversationIngress:FullyQualifiedNamespace` is required.
- ForgeUI can read `GET /mission-projects`, `GET /mission-project-summaries`, and
  `GET /mission-projects/{projectId}/name`.
- ForgeUI and ForgeAPI can read `GET /mission-conversations/{projectId}`, `GET /conversations/{id}`,
  and `GET /conversations/{id}/events` (SSE).
- Private HTTP ingress validates the Entra workload token and authorizes the calling service before
  accepting `X-Forge-Member-Id`. `ConversationReadAuth` requires `TenantId`, `Audience`,
  `ViewerPrincipalId`, and `ApiPrincipalId`.

## Important flows and constraints

- The grain decides each mutation as one `ConversationTransition`. The event store commits the
  ETag-checked `s-state` row, `0-{seq}` event rows, and `1-{eventId}` receipt rows in one Table
  transaction. A conditional commit that loses to another writer is re-decided once against
  fresh state. The receipt gives an exact command replay its original outcome.
- A turn starts once per conversation. The Host validates the pinned launch and named inputs,
  commits `UserMessage` and `Running` together, and records a five-minute lease. Renewals advance
  the deadline without emitting an event. The durable reminder interrupts an expired run.
- Facts commit in ordinal order. The Host verifies staged text and output bytes before committing
  their facts. The terminal answer or error and its status commit together. Cancellation and lease
  expiry discard known unadopted pending payloads while preserving committed bodies and artifacts.
- Text bodies use Blob claim checks and 192 KiB chunks. Inline event JSON is capped at 30 KiB.
  Output content is limited to 32 files and 100 MiB per run. Staged inputs are scoped to the
  member's conversation and the start command.
- Legacy hosted events and checkpoints retain their stored shapes.
  [Body hydration](Persistence/ConversationBodyHydrator.cs) supplies text, reasons, and historical
  Hands arguments on replay. Project name updates and cancellation receipts remain idempotent.
- SSE replays from the requested cursor, subscribes via the
  [event hub](Api/ConversationEventHub.cs), and fills live gaps from the event store. Observer
  leases last two minutes and are renewed every 30 seconds.

## Verification

- [Ingress contracts](../../tests/ForgeMission.ConversationHost.Tests/ConversationIngressTests.cs)
- [Local run facts and cleanup](../../tests/ForgeMission.ConversationHost.Tests/ConversationLocalRunFactTests.cs)
- [Input admission](../../tests/ForgeMission.ConversationHost.Tests/MissionInputAdmissionTests.cs)
- [Historical body hydration](../../tests/ForgeMission.ConversationHost.Tests/ConversationBodyIntakeTests.cs)
- [Scoped HTTP reads](../../tests/ForgeMission.ConversationHost.Tests/ConversationReadAuthTests.cs)
