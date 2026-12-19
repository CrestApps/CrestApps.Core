using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using ModelContextProtocol;
using McpServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Refuses an MCP request that a web page could have sent through the visitor's browser, which stops a page from
/// reaching an MCP server on the visitor's machine or network, including through DNS rebinding. The MCP SDK has no
/// check of its own.
/// </summary>
/// <remarks>
/// <para>
/// Under DNS rebinding, a page on the attacker's name calls the server under that same name, so the request's
/// <c>Origin</c> and <c>Host</c> agree. Comparing them proves nothing: the check also requires the <c>Host</c> to be
/// one the server answers to. The server answers to loopback names (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>),
/// to the hosts in <see cref="McpServerOptions.AllowedHosts"/>, and to the hosts ASP.NET Core host filtering allows
/// (<c>AllowedHosts</c> in the configuration, unless it is <c>*</c>).
/// </para>
/// <para>
/// A request is let through when the <c>Host</c> is one the server answers to (always required once any host is
/// configured), and it either has no <c>Origin</c> (a client that is not a browser), names an origin in
/// <see cref="McpServerOptions.AllowedOrigins"/>, or names the server's own origin under a host it answers to.
/// Behind a proxy that ends TLS, the host must apply the forwarded headers (<c>UseForwardedHeaders</c>) so the scheme
/// and host the check reads are the ones the browser used.
/// </para>
/// </remarks>
public static class McpOriginCheck
{
    /// <summary>
    /// Determines whether a request may reach the MCP server.
    /// </summary>
    /// <param name="request">The HTTP request.</param>
    /// <param name="allowedOrigins">The origins the settings list.</param>
    /// <param name="allowedHosts">The host names the server answers to besides loopback names; patterns such as
    /// <c>*.example.com</c> are allowed. A <c>*</c> entry is ignored.</param>
    /// <returns><see langword="true"/> when the request may reach the server.</returns>
    public static bool IsAllowed(HttpRequest request, IEnumerable<string> allowedOrigins, IEnumerable<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(request);

        var hostPatterns = (allowedHosts ?? [])
            .Where(host => !string.IsNullOrWhiteSpace(host) && host.Trim() != "*")
            .Select(host => new StringSegment(host.Trim()))
            .ToList();

        var host = request.Host.HasValue ? request.Host.Host : null;
        var hostAllowed = !string.IsNullOrEmpty(host) &&
            (IsLoopback(host) || (hostPatterns.Count > 0 && HostString.MatchesAny(new StringSegment(host), hostPatterns)));

        // Once the server says which hosts it answers to, no request reaches it under another name.
        if (hostPatterns.Count > 0 && !hostAllowed)
        {
            return false;
        }

        var origin = request.Headers.Origin.ToString();

        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        var normalized = originUri.GetLeftPart(UriPartial.Authority);

        foreach (var allowed in allowedOrigins ?? [])
        {
            if (!string.IsNullOrWhiteSpace(allowed) &&
                Uri.TryCreate(allowed.Trim(), UriKind.Absolute, out var allowedUri) &&
                string.Equals(normalized, allowedUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // The page's own origin counts only under a host the server answers to: under DNS rebinding, origin and host
        // are both the attacker's name.
        return hostAllowed &&
            string.Equals(normalized, $"{request.Scheme}://{request.Host.Value}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether a request may reach the MCP server, with the settings and host filtering of the request's
    /// services.
    /// </summary>
    /// <param name="httpContext">The HTTP context.</param>
    /// <returns><see langword="true"/> when the request may reach the server.</returns>
    public static bool IsAllowed(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var services = httpContext.RequestServices;
        var options = services?.GetService<IOptionsMonitor<McpServerOptions>>()?.CurrentValue;
        var hostFiltering = services?.GetService<IOptions<HostFilteringOptions>>()?.Value;

        var hosts = (options?.AllowedHosts ?? []).Concat(hostFiltering?.AllowedHosts ?? []);

        return IsAllowed(httpContext.Request, options?.AllowedOrigins, hosts);
    }

    /// <summary>
    /// Throws when the HTTP request behind an MCP request comes from an origin or host the server does not allow.
    /// </summary>
    /// <param name="services">The services of the MCP request.</param>
    /// <exception cref="McpException">The request is not allowed.</exception>
    public static void EnsureAllowed(IServiceProvider services)
    {
        var httpContext = services?.GetService<IHttpContextAccessor>()?.HttpContext;

        if (httpContext is null || IsAllowed(httpContext))
        {
            return;
        }

        LogRefusal(services);

        throw new McpException("The request's origin is not allowed.");
    }

    /// <summary>
    /// Applies the check to every request of the MCP endpoints, including <c>initialize</c>, the <c>GET</c> event stream
    /// and <c>DELETE</c>, which the CrestApps handlers do not see. A refused request is answered <c>403</c>. Call it on
    /// what <c>MapMcp</c> returns: <c>app.MapMcp("mcp").RequireMcpOriginCheck();</c>.
    /// </summary>
    /// <typeparam name="TBuilder">The type of the endpoint convention builder.</typeparam>
    /// <param name="builder">The builder of the MCP endpoints.</param>
    /// <returns>The builder.</returns>
    public static TBuilder RequireMcpOriginCheck<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Add(endpoint =>
        {
            if (endpoint.RequestDelegate is { } next)
            {
                endpoint.RequestDelegate = async httpContext =>
                {
                    if (!IsAllowed(httpContext))
                    {
                        LogRefusal(httpContext.RequestServices);
                        httpContext.Response.StatusCode = StatusCodes.Status403Forbidden;

                        return;
                    }

                    await next(httpContext);
                };
            }

            // An endpoint whose delegate is built after the conventions run (a route handler) is checked by a filter.
            endpoint.FilterFactories.Add((_, nextFilter) => async invocationContext =>
            {
                if (!IsAllowed(invocationContext.HttpContext))
                {
                    LogRefusal(invocationContext.HttpContext.RequestServices);

                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                return await nextFilter(invocationContext);
            });
        });

        return builder;
    }

    private static bool IsLoopback(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var address = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;

        return IPAddress.TryParse(address, out var ip) && IPAddress.IsLoopback(ip);
    }

    private static void LogRefusal(IServiceProvider services)
    {
        var logger = services?.GetService<ILoggerFactory>()?.CreateLogger(McpServerBuilderExtensions.LoggerCategory);

        logger?.LogWarning("An MCP request from an origin or host the server does not allow was refused.");
    }
}
