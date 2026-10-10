# forge-conversations

`forge-conversations` owns durable conversation admission, canonical state, dispatch, the versioned conversation contract, and shared activity presentation.

It deliberately does not own Application or Project state, Desktop supervision, runtime orchestration, Rooms, or ForgeUI. Those products consume its stable packages and deployed Host service. Mission execution for queued conversation commands is owned by [forge-runner](https://github.com/katasec/forge-runner), whose durable queue entry point consumes `private-mission-command` and publishes `private-conversation-progress`.

The [package workflow](.github/workflows/publish-conversations-packages.yml) checks the published Contracts package before building and after publication using [one metadata guard](eng/verify-conversations-package-visibility.sh). Both checks use the existing `NUGET_AUTH_TOKEN` secret for metadata reads and require private visibility, this repository's association, and exactly one matching version. Missing credentials or failed predicates fail verification; immutable-version checks and package pushes continue to use `github.token`.
