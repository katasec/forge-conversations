# forge-conversations

`forge-conversations` holds the durable record of every `forge run`. It has two parts:

- **[Conversation Host](src/ForgeMission.ConversationHost/README.md)**: the hosted service. Each run
  is one Mission Conversation. The Host admits a local turn, tracks its lease, and commits the facts
  reported by Forge Client to one ordered event log. ForgeUI uses that log for live viewing and replay.
- **[Contracts](src/ForgeMission.Conversations.Contracts/README.md)** (`Katasec.Forge.Conversations.Contracts`):
  the versioned messages shared by the Host, ForgeAPI (forge-platform), and forge-client.

ForgeAPI authenticates CLI platform keys and forwards commands on the `conversation-ingress`
queue. The Host replies on `conversation-reply`. ForgeAPI and ForgeUI authenticate their reads over
the Host's private HTTP endpoint with managed identity. Previously recorded hosted runs remain readable.

## Build and test

```bash
dotnet build ForgeMission.Conversations.slnx -warnaserror
dotnet test ForgeMission.Conversations.slnx
```

The tests start an Azurite container (Testcontainers), so Docker must be running.

## Publish and deploy

The [package workflow](.github/workflows/publish-conversations-packages.yml) builds, tests and packs
Contracts on every pull request, and publishes it from the release tag. It checks the published
package before building and after publication using [one metadata guard](eng/verify-conversations-package-visibility.sh).
Both checks use the `NUGET_AUTH_TOKEN` secret for metadata reads and require private visibility,
this repository's association, and exactly one matching version. Immutable-version checks and
package pushes use `github.token`.

The Host image is built from `Dockerfile.conversationhost` and deployed through the
`conversation_host` image tag in forge-infra `dev/terraform/images.tf`.
[Deploy runbook](https://github.com/katasec/mission-control-language/blob/main/docs/design/deploy.md)
