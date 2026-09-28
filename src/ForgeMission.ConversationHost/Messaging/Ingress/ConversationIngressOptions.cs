namespace ForgeMission.ConversationHost.Messaging.Ingress;

/// <summary>
/// Bound from the "ConversationIngress" section (Phase 52.1). The ingress and reply queues live in
/// the edge-facing namespace, separate from the internal-work namespace in
/// <see cref="ConversationServiceBusOptions"/>. Managed identity only: there is no connection
/// string, because only the cloud edge sends commands. With no namespace the consumer is not
/// registered and the Host serves HTTP only.
/// </summary>
public sealed class ConversationIngressOptions
{
    public const string SectionName = "ConversationIngress";

    public string? FullyQualifiedNamespace { get; set; }
    public string IngressQueueName { get; set; } = "conversation-ingress";
    public string ReplyQueueName { get; set; } = "conversation-reply";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(FullyQualifiedNamespace);
}
