using System.Text.Json.Serialization;
using ForgeMission.ConversationHost.Grains;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>Source-generated JSON for the <c>s-state</c> row's <see cref="ConversationState"/> payload
/// and the Host-internal body slots (Phase 54 Task 8).</summary>
[JsonSerializable(typeof(ConversationState))]
[JsonSerializable(typeof(ConversationEventBodies))]
[JsonSerializable(typeof(StoredLocalRunFactReceipt))]
internal sealed partial class ConversationStateJsonContext : JsonSerializerContext;

internal sealed record StoredLocalRunFactReceipt(string Fingerprint, string ReceiptJson);
