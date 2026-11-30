using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace ForgeMission.ConversationHost.Api;

internal static class ConversationReadAuth
{
    internal const string Viewer = "ConversationReadViewer";
    internal const string ViewerOrApi = "ConversationReadViewerOrApi";
    internal const string Api = "ConversationReadApi";
    internal const string Runner = "ConversationReadRunner";

    internal static void AddConversationReadAuth(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("ConversationReadAuth");
        var tenant = RequiredId(section, "TenantId");
        var audience = RequiredId(section, "Audience");
        var viewer = RequiredId(section, "ViewerPrincipalId");
        var api = RequiredId(section, "ApiPrincipalId");
        var runner = RequiredId(section, "RunnerPrincipalId");
        if (viewer == api || viewer == runner || api == runner)
            throw new InvalidOperationException("ConversationReadAuth requires a distinct principal ID for each calling service.");

        var issuer = $"https://login.microsoftonline.com/{tenant:D}/v2.0";
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.Authority = issuer;
                options.Audience = audience.ToString("D");
                options.MapInboundClaims = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters.ValidIssuer = issuer;
                options.TokenValidationParameters.ValidateIssuerSigningKey = true;
                options.TokenValidationParameters.IgnoreTrailingSlashWhenValidatingAudience = false;
            });

        var authorization = services.AddAuthorizationBuilder();
        AddCallerPolicy(authorization, Viewer, viewer.ToString("D"));
        AddCallerPolicy(authorization, ViewerOrApi, viewer.ToString("D"), api.ToString("D"));
        AddCallerPolicy(authorization, Api, api.ToString("D"));
        AddCallerPolicy(authorization, Runner, runner.ToString("D"));
    }

    private static void AddCallerPolicy(AuthorizationBuilder authorization, string name, params string[] principals) =>
        authorization.AddPolicy(name, policy =>
            policy.RequireAuthenticatedUser().RequireClaim("idtyp", "app").RequireClaim("oid", principals));

    private static Guid RequiredId(IConfigurationSection section, string name) =>
        Guid.TryParse(section[name], out var id) && id != Guid.Empty
            ? id
            : throw new InvalidOperationException($"ConversationReadAuth:{name} must be a non-empty GUID.");
}
