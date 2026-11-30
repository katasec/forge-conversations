# forge-conversations

`forge-conversations` holds the durable record of every `forge run`. It has two parts:

- **[Conversation Host](src/ForgeMission.ConversationHost/README.md)**: the hosted service. Each run
  is one Mission Conversation: the Host accepts its turns, orders every fact into one event log,
  coordinates Hands (the client that runs tools in the project folder), dispatches mission
  commands to [forge-runner](https://github.com/katasec/forge-runner) and records its progress. The
  event log is what the run telemetry viewer reads.
- **[Contracts](src/ForgeMission.Conversations.Contracts/README.md)** (`Katasec.Forge.Conversations.Contracts`):
  the versioned messages shared by the Host, ForgeAPI (forge-platform), forge-client and
  forge-runner.

ForgeAPI authenticates CLI platform keys and forwards commands on the `conversation-ingress`
queue. ForgeAPI and ForgeUI read the Host over its private HTTP endpoint. ForgeAPI, ForgeUI, and
forge-runner authenticate their HTTP reads with managed identity. forge-runner consumes
`private-mission-command` and publishes `private-conversation-progress`.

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

The Host image is built from `Dockerfile.conversationhost` and deployed through forge-infra
(`525-conversation-app`); see the
[deploy runbook](https://github.com/katasec/mission-control-language/blob/main/docs/design/deploy.md).
