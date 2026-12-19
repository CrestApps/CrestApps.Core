using System.Security.Cryptography;
using System.Text;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// Authenticates the requests of the MCP server endpoints of the sample applications, as the server's settings say. It
/// is applied to the endpoints <c>MapMcp</c> maps, so every MCP path is covered, while the admin pages under an
/// <c>/mcp</c> segment keep using the normal sign-in.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>
/// <see cref="McpServerAuthenticationType.ApiKey"/>: the key is sent in the <c>Authorization</c> header in the
/// <c>Bearer</c> scheme (or the <c>ApiKey</c> scheme), compared in fixed time. The key lets the client in and grants no
/// tools: the client is a visitor unless the application maps the key to a service identity.
/// </description></item>
/// <item><description>
/// <see cref="McpServerAuthenticationType.OpenId"/>: the request must be signed in, and an administrator when
/// <see cref="McpServerOptions.RequireAccessPermission"/> is on.
/// </description></item>
/// <item><description><see cref="McpServerAuthenticationType.None"/>: every request goes on.</description></item>
/// </list>
/// </remarks>
public static class McpServerEndpointAuthentication
{
    private static readonly object _authenticatedItemKey = new();
    private static readonly string[] _keySchemes = ["Bearer ", "ApiKey "];

    /// <summary>
    /// Applies the authentication to every request of the MCP endpoints. Call it on what <c>MapMcp</c> returns.
    /// </summary>
    /// <typeparam name="TBuilder">The type of the endpoint convention builder.</typeparam>
    /// <param name="builder">The builder of the MCP endpoints.</param>
    /// <returns>The builder.</returns>
    public static TBuilder RequireMcpServerAuthentication<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Add(endpoint =>
        {
            if (endpoint.RequestDelegate is { } next)
            {
                endpoint.RequestDelegate = async httpContext =>
                {
                    if (await AuthenticateAsync(httpContext))
                    {
                        await next(httpContext);
                    }
                };
            }

            // An endpoint whose delegate is built after the conventions run (a route handler) is checked by a filter.
            endpoint.FilterFactories.Add((_, nextFilter) => async invocationContext =>
            {
                if (!await AuthenticateAsync(invocationContext.HttpContext))
                {
                    return Results.Empty;
                }

                return await nextFilter(invocationContext);
            });
        });

        return builder;
    }

    /// <summary>
    /// Authenticates one request of the MCP endpoints. A request that is refused is answered here.
    /// </summary>
    /// <param name="context">The HTTP context of the request.</param>
    /// <returns><see langword="true"/> when the request may go on.</returns>
    public static async Task<bool> AuthenticateAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Items.ContainsKey(_authenticatedItemKey))
        {
            return true;
        }

        var settings = context.RequestServices.GetRequiredService<IOptionsMonitor<McpServerOptions>>().CurrentValue;

        if (settings.AuthenticationType == McpServerAuthenticationType.ApiKey)
        {
            if (!IsConfiguredKey(ReadApiKey(context.Request), settings.ApiKey))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;

                return false;
            }

            // The key lets the client in; it grants no tools. The client is a visitor unless the application maps
            // the key to a service identity, and it is never a signed-in person.
            context.User = await context.RequestServices.GetKeyClientPrincipalAsync(
                new AIServiceIdentityContext(AIServiceIdentityKind.McpKey, context.RequestServices),
                context.RequestAborted);
        }
        else if (settings.AuthenticationType != McpServerAuthenticationType.None)
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                await context.ChallengeAsync();

                return false;
            }

            if (settings.RequireAccessPermission && !context.User.IsInRole("Administrator"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;

                return false;
            }
        }

        context.Items[_authenticatedItemKey] = true;

        return true;
    }

    /// <summary>
    /// Reads the API key of a request from its <c>Authorization</c> header, sent in the <c>Bearer</c> scheme, or in the
    /// <c>ApiKey</c> scheme the sample has always accepted. A header without a scheme is not read as a key.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <returns>The key, or <see langword="null"/> when the request sends none.</returns>
    private static string ReadApiKey(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();

        foreach (var scheme in _keySchemes)
        {
            if (authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                var key = authorization[scheme.Length..].Trim();

                return key.Length > 0 ? key : null;
            }
        }

        return null;
    }

    /// <summary>
    /// Compares a key with the configured one in a time that does not depend on how much of it matches.
    /// </summary>
    /// <param name="providedKey">The key the request sent, or <see langword="null"/>.</param>
    /// <param name="configuredKey">The configured key, or <see langword="null"/> when none is configured.</param>
    /// <returns><see langword="true"/> when both are set and equal.</returns>
    private static bool IsConfiguredKey(string providedKey, string configuredKey)
    {
        if (string.IsNullOrEmpty(providedKey) || string.IsNullOrEmpty(configuredKey))
        {
            return false;
        }

        // Hashing first makes both sides the same length, so the comparison does not reveal the key's length either.
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(providedKey)),
            SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey)));
    }
}
