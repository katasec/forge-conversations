using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Tests;

/// <summary>The platform members HTTP tests run as. <see cref="Owner"/> creates everything by
/// default; <see cref="Other"/> is the second member the owner-scoping tests use.</summary>
public static class TestMembers
{
    public static readonly Guid Owner = Guid.Parse("0f6d2d4e-8c41-4f8a-9a55-2b1a7c9e0001");
    public static readonly Guid Other = Guid.Parse("0f6d2d4e-8c41-4f8a-9a55-2b1a7c9e0002");

    /// <summary>The owner's tenant string (<c>MemberId:N</c>).</summary>
    public static string Tenant => ConversationAddress.MemberTenant(Owner);

    /// <summary>The owner's address for <paramref name="conversationId"/>.</summary>
    public static ConversationAddress Address(Guid conversationId) => ConversationAddress.ForMember(Owner, conversationId);

    /// <summary>An HTTP client with a test service token and member header. The service defaults
    /// to ForgeAPI and the member defaults to <see cref="Owner"/>.</summary>
    public static HttpClient Client(ConversationHostInstance host, Guid? member = null, Guid? caller = null)
    {
        var client = new HttpClient { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.Add(ConversationMemberHeader.Name, (member ?? Owner).ToString());
        TestConversationReadAuth.Authorize(client, TestConversationReadAuth.Token(caller ?? TestConversationReadAuth.Api));
        return client;
    }
}
