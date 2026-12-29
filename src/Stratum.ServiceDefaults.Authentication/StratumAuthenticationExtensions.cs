using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Stratum.ServiceDefaults;

/// <summary>"Auth" configuration section.</summary>
public sealed class StratumAuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>OIDC issuer, e.g. https://login.microsoftonline.com/{tenant}/v2.0 or your Keycloak realm.</summary>
    [Required, Url]
    public string Authority { get; init; } = string.Empty;

    [Required]
    public string Audience { get; init; } = string.Empty;

    /// <summary>
    /// Only https for the provider's metadata (default). False for a local provider over http, like the Keycloak of
    /// "stratum identity keycloak" in "aspire run" (the AppHost sets it).
    /// </summary>
    public bool RequireHttpsMetadata { get; init; } = true;

    /// <summary>
    /// The user's email counts although the token doesn't say it is verified (a provider without email_verified where nobody can
    /// register with somebody else's address). By default, only with email_verified: true.
    /// </summary>
    public bool TrustEmail { get; init; }
}

public static class StratumAuthenticationExtensions
{
    /// <summary>
    /// JWT bearer auth configured from the "Auth" section (validated at startup). Secure by default:
    /// every endpoint requires an authenticated user unless marked <c>AllowAnonymous()</c>
    /// (health checks already are). Remember <c>app.UseAuthentication(); app.UseAuthorization();</c>.
    /// </summary>
    public static TBuilder AddStratumAuthentication<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddValidatedOptions<StratumAuthOptions>(StratumAuthOptions.SectionName);

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<StratumAuthOptions>>((jwt, auth) =>
            {
                jwt.Authority = auth.Value.Authority;
                jwt.Audience = auth.Value.Audience;
                jwt.RequireHttpsMetadata = auth.Value.RequireHttpsMetadata;
                jwt.MapInboundClaims = false;
            });

        builder.Services.AddScoped<AccessScope>();   // what each request can see (Access.cs)
        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        return builder;
    }
}
