# forge-conversations

`forge-conversations` owns durable conversation admission, canonical state, dispatch, the versioned conversation contract, and shared activity presentation.

It deliberately does not own Application or Project state, Desktop supervision, runtime orchestration, Rooms, or ForgeUI. Those products consume its stable packages and deployed Host service. Mission execution for queued conversation commands is owned by [forge-runner](https://github.com/katasec/forge-runner), whose durable queue entry point consumes `private-mission-command` and publishes `private-conversation-progress`.
