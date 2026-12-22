using CrestApps.Core.AI.A2A.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// The authentication of the sample hosts' <c>/a2a</c> endpoint: one scheme that forwards to the scheme of the host's
/// configured mode, so a request is authenticated as one caller only.
/// </summary>
public static class A2AHostAuthentication
{
    /// <summary>
    /// The name of the scheme the <c>/a2a</c> policy authenticates with.
    /// </summary>
    public const string SchemeName = "A2AHost";

    /// <summary>
    /// Adds the A2A API key scheme and the scheme that picks, for each request, the scheme of the host's mode: the API
    /// key scheme in API key mode, and the sign-in cookie otherwise. A policy that names both schemes would merge their
    /// principals, so a request with a valid key and a sign-in cookie would run as the person, not as the key's client.
    /// </summary>
    /// <param name="builder">The authentication builder.</param>
    /// <returns>The builder.</returns>
    public static AuthenticationBuilder AddA2AHostSchemes(this AuthenticationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder
            .AddScheme<A2AApiKeyAuthenticationOptions, A2AApiKeyAuthenticationHandler>(A2AApiKeyAuthenticationDefaults.AuthenticationScheme, _ => { })
            .AddPolicyScheme(SchemeName, displayName: null, options => options.ForwardDefaultSelector = SelectScheme);
    }

    /// <summary>
    /// Selects the scheme a request to <c>/a2a</c> is authenticated with, from the host's authentication mode.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <returns>The scheme name.</returns>
    public static string SelectScheme(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var options = context.RequestServices.GetService<IOptionsMonitor<A2AHostOptions>>()?.CurrentValue;

        return options?.AuthenticationType == A2AHostAuthenticationType.ApiKey
            ? A2AApiKeyAuthenticationDefaults.AuthenticationScheme
            : CookieAuthenticationDefaults.AuthenticationScheme;
    }
}
