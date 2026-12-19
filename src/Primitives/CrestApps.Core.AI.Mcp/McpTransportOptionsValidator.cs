using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Refuses the MCP transport settings that let one HTTP request's identity act for another. With
/// <see cref="HttpServerTransportOptions.PerSessionExecutionContext"/> on, the handlers run with the execution context of
/// the request that started the session, so every later call of the session would be authorized as that first caller.
/// </summary>
internal sealed class McpTransportOptionsValidator : IValidateOptions<HttpServerTransportOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string name, HttpServerTransportOptions options)
    {
        // The option is obsolete in the SDK, but a host can still turn it on, so it is still refused.
#pragma warning disable MCP9006
        if (options?.PerSessionExecutionContext == true)
#pragma warning restore MCP9006
        {
            return ValidateOptionsResult.Fail(
                "The CrestApps MCP server handlers authorize every call for the HTTP request that makes it, so they cannot run with HttpServerTransportOptions.PerSessionExecutionContext on. Turn it off.");
        }

        return ValidateOptionsResult.Success;
    }
}
