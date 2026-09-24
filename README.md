# forge-conversations

`forge-conversations` owns durable conversation admission, canonical state, dispatch, the versioned conversation contract, and shared activity presentation.

It deliberately does not own Application or Project state, Desktop supervision, runtime orchestration, Rooms, or ForgeUI. Those products consume its stable packages and deployed Host/Worker services.
