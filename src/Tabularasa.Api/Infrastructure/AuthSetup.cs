using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Tabularasa.Api.Infrastructure;

public static class AuthPolicies
{
    /// <summary>Who may delete. Every area uses it on its delete; one that needs more gets a policy of its own.</summary>
    public const string Delete = "Delete";
}

public static class AuthRoles
{
    /// <summary>With Windows sign-in this is the name of a Windows group: put the real one here.</summary>
    public const string Administrator = "Administrator";
}

internal static class AuthSetup
{
    public static IServiceCollection AddApiAuth(this IServiceCollection services, IHostEnvironment environment)
    {
        AddAuthentication(services, environment);

        // Nothing answers without a sign-in unless it says so with [AllowAnonymous].
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(AuthPolicies.Delete, static policy => policy.RequireRole(AuthRoles.Administrator));

        return services;
    }

    private static void AddAuthentication(IServiceCollection services, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
        {
            services.AddAuthentication(DevelopmentAuthentication.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, DevelopmentAuthentication>(
                    DevelopmentAuthentication.SchemeName, configureOptions: null);
            return;
        }

        services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();

        // Pin Negotiate after configuration binding so Authentication:DefaultScheme cannot switch to another scheme.
        services.PostConfigure<AuthenticationOptions>(static options =>
        {
            options.DefaultScheme = NegotiateDefaults.AuthenticationScheme;
            options.DefaultAuthenticateScheme = NegotiateDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = NegotiateDefaults.AuthenticationScheme;
            options.DefaultForbidScheme = NegotiateDefaults.AuthenticationScheme;
        });
    }
}

/// <summary>Signs everybody in as "developer". Registered in the Development environment only.</summary>
internal sealed class DevelopmentAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Development";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.Name, "developer"),
            new Claim(ClaimTypes.Role, AuthRoles.Administrator),
        };
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
