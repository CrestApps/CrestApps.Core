using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using McpServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Refuses an MCP request a browser sends from another origin, which stops a web page from reaching an MCP server on
/// the visitor's machine or network (DNS rebinding). The MCP SDK has no check of its own.
/// </summary>
public static class McpOriginCheck
{
    /// <summary>
    /// Determines whether a request may reach the MCP server: it has no <c>Origin</c> header (a client that is not a
    /// browser), or its origin is the server's own, or the settings list it.
    /// </summary>
    /// <param name="request">The HTTP request.</param>
    /// <param name="allowedOrigins">The origins the settings list.</param>
    /// <returns><see langword="true"/> when the request may reach the server.</returns>
    public static bool IsAllowed(HttpRequest request, IEnumerable<string> allowedOrigins)
    {
        ArgumentNullException.ThrowIfNull(request);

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

        if (request.Host.HasValue &&
            string.Equals(normalized, $"{request.Scheme}://{request.Host.Value}", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var allowed in allowedOrigins ?? [])
        {
            if (!string.IsNullOrWhiteSpace(allowed) &&
                Uri.TryCreate(allowed.Trim(), UriKind.Absolute, out var allowedUri) &&
                string.Equals(normalized, allowedUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Throws when the HTTP request behind an MCP request comes from an origin the server does not allow.
    /// </summary>
    /// <param name="services">The services of the MCP request.</param>
    /// <exception cref="McpException">The request comes from an origin that is not allowed.</exception>
    public static void EnsureAllowed(IServiceProvider services)
    {
        var httpRequest = services?.GetService<IHttpContextAccessor>()?.HttpContext?.Request;

        if (httpRequest is null)
        {
            return;
        }

        var options = services.GetService<IOptionsMonitor<McpServerOptions>>()?.CurrentValue;

        if (IsAllowed(httpRequest, options?.AllowedOrigins))
        {
            return;
        }

        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(McpServerBuilderExtensions.LoggerCategory);

        logger?.LogWarning("An MCP request from an origin the server does not allow was refused.");

        throw new McpException("The request's origin is not allowed.");
    }
}
