using System.Text.Json;
using System.Text.Json.Nodes;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Support;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// What the sample hosts' MCP connection editors share. They save an edited connection by passing the posted form to the
/// catalog manager, so the framework's own handler applies it: a stored credential and the accepted tools hold only for
/// the server they were entered or accepted for.
/// </summary>
public static class McpConnectionForm
{
    /// <summary>
    /// Turns a posted form into the data the catalog manager updates a connection from. The form's fields have the names
    /// of the connection's settings.
    /// </summary>
    /// <param name="model">The host's view model, already validated.</param>
    /// <returns>The data to pass to the catalog manager.</returns>
    public static JsonObject CreateData(object model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var data = JsonSerializer.SerializeToNode(model, model.GetType()).AsObject();

        // The form holds the arguments as text, and the handler reads a list. They are checked for a local process only:
        // what was typed before another transport was chosen may not be JSON, and is not used.
        var isStdio = string.Equals(data[nameof(McpConnection.Source)].GetStringValue(), McpConstants.TransportTypes.StdIo, StringComparison.OrdinalIgnoreCase);
        var arguments = isStdio ? data[nameof(StdioMcpConnectionMetadata.Arguments)].GetStringValue() : null;
        data[nameof(StdioMcpConnectionMetadata.Arguments)] = string.IsNullOrWhiteSpace(arguments) ? null : JsonNode.Parse(arguments);

        return data;
    }

    /// <summary>
    /// Determines whether a credential left blank keeps the stored one. It does not when the connection, or the token
    /// endpoint its credential is sent to, moves to another server: the credential has to be entered again.
    /// </summary>
    /// <param name="stored">The stored settings of the connection.</param>
    /// <param name="endpoint">The posted endpoint.</param>
    /// <param name="authenticationType">The posted authentication type.</param>
    /// <param name="tokenEndpoint">The posted OAuth 2.0 token endpoint.</param>
    /// <returns><see langword="true"/> when the stored credentials may be kept.</returns>
    public static bool KeepsCredentials(SseMcpConnectionMetadata stored, string endpoint, ClientAuthenticationType authenticationType, string tokenEndpoint)
    {
        ArgumentNullException.ThrowIfNull(stored);

        if (!McpServerAddress.IsSameServer(stored.Endpoint?.ToString(), endpoint))
        {
            return false;
        }

        return authenticationType switch
        {
            ClientAuthenticationType.OAuth2ClientCredentials or
            ClientAuthenticationType.OAuth2PrivateKeyJwt or
            ClientAuthenticationType.OAuth2Mtls => McpServerAddress.IsSameServer(stored.OAuth2TokenEndpoint, tokenEndpoint),
            _ => true,
        };
    }
}
