using System.Net.Http.Headers;
using System.Security.Cryptography;
using ForgeMission.ConversationHost.Api;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace ForgeMission.ConversationHost.Tests;

internal static class TestConversationReadAuth
{
    private static readonly Guid Tenant = Guid.NewGuid();
    internal static readonly Guid Audience = Guid.NewGuid();
    internal static readonly Guid Viewer = Guid.NewGuid();
    internal static readonly Guid Api = Guid.NewGuid();
    internal static readonly Guid Runner = Guid.NewGuid();
    private static readonly SecurityKey SigningKey = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
    private static string Issuer => $"https://login.microsoftonline.com/{Tenant:D}/v2.0";

    internal static void Configure(WebApplicationBuilder builder)
    {
        builder.Configuration.AddInMemoryCollection(Settings());
        builder.Services.AddConversationReadAuth(builder.Configuration);
        builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            // Keep the Host's token validation. Only replace Entra metadata with a local issuer key.
            var metadata = new OpenIdConnectConfiguration { Issuer = Issuer };
            metadata.SigningKeys.Add(SigningKey);
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
        });
    }

    internal static Dictionary<string, string?> Settings() => new()
    {
        ["ConversationReadAuth:TenantId"] = Tenant.ToString("D"),
        ["ConversationReadAuth:Audience"] = Audience.ToString("D"),
        ["ConversationReadAuth:ViewerPrincipalId"] = Viewer.ToString("D"),
        ["ConversationReadAuth:ApiPrincipalId"] = Api.ToString("D"),
        ["ConversationReadAuth:RunnerPrincipalId"] = Runner.ToString("D"),
    };

    internal static void Authorize(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, token);

    internal static string Token(Guid principal, string kind = "app", string? audience = null, string? issuer = null,
        DateTime? expires = null, SecurityKey? signingKey = null)
    {
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Issuer,
            Audience = audience ?? Audience.ToString("D"),
            IssuedAt = now.AddHours(-1),
            NotBefore = now.AddHours(-1),
            Expires = expires ?? now.AddMinutes(30),
            Claims = new Dictionary<string, object> { ["oid"] = principal.ToString("D"), ["idtyp"] = kind },
            SigningCredentials = new SigningCredentials(signingKey ?? SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }
}
