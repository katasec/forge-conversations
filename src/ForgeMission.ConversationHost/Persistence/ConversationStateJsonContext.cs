using System.Text.Json.Serialization;
using ForgeMission.ConversationHost.Grains;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>Source-generated JSON for the <c>s-state</c> row's <see cref="ConversationState"/> payload.</summary>
[JsonSerializable(typeof(ConversationState))]
internal sealed partial class ConversationStateJsonContext : JsonSerializerContext;
