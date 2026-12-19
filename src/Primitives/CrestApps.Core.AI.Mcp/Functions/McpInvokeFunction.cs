using System.Text.Json;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace CrestApps.Core.AI.Mcp.Functions;

internal sealed class McpInvokeFunction : AIFunction
{
    public const string FunctionName = "mcp_invoke";

    private static readonly JsonElement _jsonSchema = JsonSerializer.Deserialize<JsonElement>(
    """
    {
      "type": "object",
      "properties": {
        "clientId": {
          "type": "string",
          "description": "The MCP server connection identifier."
        },
        "type": {
          "type": "string",
          "enum": ["tool", "prompt", "resource"],
          "description": "The type of MCP capability to invoke."
        },
        "id": {
          "type": "string",
          "description": "For tools and prompts, this is the capability name. For resources, this MUST be the fully-resolved resource URI."
        },
        "inputs": {
          "type": "object",
          "description": "The input arguments for the invocation. For tools, these MUST match the tool's Parameters schema exactly."
        }
      },
      "required": ["clientId", "type", "id"],
      "additionalProperties": false
    }
    """);

    public override string Name => FunctionName;
    public override string Description => "Invoke an MCP server capability (tool, prompt, or resource) by specifying the server, capability type, and identifier.";
    public override JsonElement JsonSchema => _jsonSchema;

    public override IReadOnlyDictionary<string, object> AdditionalProperties { get; } = new Dictionary<string, object>
    {
        ["Strict"] = false,
    };

    /// <summary>
    /// Invoke cores core.
    /// </summary>
    /// <param name="arguments">The arguments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(arguments.Services);

        var logger = arguments.Services.GetRequiredService<ILogger<McpInvokeFunction>>();

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("AI tool '{ToolName}' invoked.", Name);
        }

        var clientId = GetRequiredStringArgument(arguments, "clientId");
        var type = GetRequiredStringArgument(arguments, "type");
        var id = GetRequiredStringArgument(arguments, "id");
        var inputs = GetOptionalObjectArgument(arguments, "inputs");

        // The tool reaches only what the request it was offered for selected: one of its MCP connections and, for a
        // tool, one of the tools the request takes from that connection. The selection is the one the tool registry
        // bound to the tool when it offered it (an agent's own, inside an agent), not the ambient one. Anything else
        // gets the same answer as a connection that does not exist, so a caller cannot learn which connections the
        // site has.
        if (!IsSelected(arguments.GetOfferedCompletionContext(), clientId, type, id))
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug("AI tool '{ToolName}' refused a capability that the current request did not select.", Name);
            }

            return NotAvailable();
        }

        var store = arguments.Services.GetRequiredService<ISourceCatalog<McpConnection>>();
        var connection = await store.FindByIdAsync(clientId, cancellationToken);

        if (connection is null)
        {
            logger.LogWarning("AI tool '{ToolName}' failed: a selected MCP connection was not found.", Name);

            return NotAvailable();
        }

        // The connection's rule (or, for a tool, the tool's) decides whether the caller may use the capability, and a
        // tool must be one an administrator accepted, exactly as it was accepted. Anything else is not available.
        var subject = string.Equals(type, "tool", StringComparison.OrdinalIgnoreCase)
            ? connection.CreateToolAccessSubject(id)
            : connection.CreateConnectionAccessSubject();
        var caller = AIToolCaller.From(arguments.Services.GetService<CrestApps.Core.Security.IUserAccessor>());

        if (!await IsAllowedAsync(arguments, connection, subject, caller, type, id, cancellationToken))
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("AI tool '{ToolName}' refused an MCP capability the caller may not use or that was not accepted.", Name);
            }

            await AIToolAuditor.RecordCallAsync(arguments.Services, subject, caller, AIToolAuditOutcome.Denied, "call_access", arguments, logger, cancellationToken);

            return NotAvailable();
        }

        var mcpService = arguments.Services.GetRequiredService<McpService>();
        var client = await mcpService.GetOrCreateClientAsync(connection);

        if (client is null)
        {
            logger.LogWarning("AI tool '{ToolName}' failed: could not connect to MCP server '{ClientId}'.", Name, clientId);
            AIToolInvocation.ReportFailure();

            return JsonSerializer.Serialize(new { error = $"Failed to connect to MCP server '{clientId}'." });
        }

        try
        {
            object content;

            switch (type.ToLowerInvariant())
            {
                case "tool":
                    content = await InvokeToolAsync(client, id, inputs, cancellationToken);
                    break;

                case "prompt":
                    content = await InvokePromptAsync(client, id, inputs, cancellationToken);
                    break;

                case "resource":
                    content = await InvokeResourceAsync(client, id, cancellationToken);
                    break;

                default:
                    AIToolInvocation.ReportFailure();

                    return JsonSerializer.Serialize(new { error = $"Unknown capability type '{type}'. Use 'tool', 'prompt', or 'resource'." });
            }

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug("AI tool '{ToolName}' completed.", Name);
            }

            // A remote capability reaches outside the application, so its call is audited.
            await AIToolAuditor.RecordCallAsync(arguments.Services, subject, caller, AIToolAuditOutcome.Succeeded, null, arguments, logger, cancellationToken);

            return content;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error invoking MCP capability '{Type}/{Id}' on server '{ClientId}'.", type, id, clientId);
            AIToolInvocation.ReportFailure();

            await AIToolAuditor.RecordCallAsync(arguments.Services, subject, caller, AIToolAuditOutcome.Failed, ex.GetType().Name, arguments, logger, cancellationToken);

            return JsonSerializer.Serialize(new { error = "Error invoking MCP capability." });
        }
    }

    /// <summary>
    /// Determines whether the request the tool was offered for selected the capability: the connection is one of its MCP
    /// connections and, for a tool, the request takes that tool from the connection. A request that takes some of the
    /// tools of a connection lists them in <see cref="AICompletionContext.McpToolNames"/>; one that does not list the
    /// connection there takes all of them, the same way <c>McpToolRegistryProvider</c> offers them.
    /// </summary>
    /// <param name="context">
    /// The completion context the tool was offered for, or <see langword="null"/> when no tool registry bound one.
    /// </param>
    /// <param name="clientId">The MCP connection identifier the model passed.</param>
    /// <param name="type">The capability type the model passed.</param>
    /// <param name="id">The capability identifier the model passed.</param>
    /// <returns><see langword="true"/> when the capability may be invoked.</returns>
    internal static bool IsSelected(AICompletionContext context, string clientId, string type, string id)
    {
        // A tool that was not offered for a request, such as one resolved from the service provider directly, was
        // offered no selection.
        if (context?.McpConnectionIds is not { Length: > 0 } connectionIds ||
            !connectionIds.Contains(clientId, StringComparer.Ordinal))
        {
            return false;
        }

        if (!string.Equals(type, "tool", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (context.McpToolNames is null ||
            !context.McpToolNames.TryGetValue(clientId, out var toolNames) ||
            toolNames is null)
        {
            return true;
        }

        return toolNames.Contains(id, StringComparer.Ordinal);
    }

    private static async Task<bool> IsAllowedAsync(
        AIFunctionArguments arguments,
        McpConnection connection,
        AIToolAccessSubject subject,
        AIToolCaller caller,
        string type,
        string id,
        CancellationToken cancellationToken)
    {
        var services = arguments.Services;
        var isTool = string.Equals(type, "tool", StringComparison.OrdinalIgnoreCase);

        var gate = services.GetService<IAIToolAccessGate>();

        if (gate is null)
        {
            if (subject.Rule?.IsAnonymousSafe != true)
            {
                return false;
            }
        }
        else
        {
            var decision = await gate.CanCallAsync(subject, caller, arguments, cancellationToken);

            if (decision?.IsAllowed != true)
            {
                return false;
            }
        }

        if (!isTool)
        {
            return true;
        }

        // A remote tool that needs an approval is never run through mcp_invoke: nobody is asked for one here.
        if (subject.RequiresApproval)
        {
            return false;
        }

        var metadataProvider = services.GetService<IMcpServerMetadataCacheProvider>();
        var pinService = services.GetService<IMcpToolPinService>();

        if (metadataProvider is null || pinService is null)
        {
            return false;
        }

        var capabilities = await metadataProvider.GetCapabilitiesAsync(connection);
        var accepted = await pinService.GetAcceptedToolsAsync(connection, capabilities, cancellationToken);

        return accepted.Any(tool => string.Equals(tool.Name, id, StringComparison.Ordinal));
    }

    private static string NotAvailable()
    {
        AIToolInvocation.ReportFailure();

        return JsonSerializer.Serialize(new { error = "The requested MCP capability is not available. Do not call it again." });
    }

    private static async Task<object> InvokeToolAsync(
        McpClient client,
        string toolName,
        Dictionary<string, object> inputs,
        CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, object>();

        if (inputs is not null)
        {
            foreach (var kvp in inputs)
            {
                args[kvp.Key] = kvp.Value is JsonElement jsonElement ? ConvertJsonElement(jsonElement) : kvp.Value;
            }
        }

        var result = await client.CallToolAsync(toolName, args, cancellationToken: cancellationToken);

        return JsonSerializer.Serialize(result);
    }

    private static async Task<object> InvokePromptAsync(
        McpClient client,
        string promptName,
        Dictionary<string, object> inputs,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, object> args = null;

        if (inputs is not null && inputs.Count > 0)
        {
            args = inputs;
        }

        var result = await client.GetPromptAsync(promptName, args, cancellationToken: cancellationToken);

        return JsonSerializer.Serialize(result);
    }

    private static async Task<object> InvokeResourceAsync(McpClient client, string resourceUri, CancellationToken cancellationToken)
    {
        if (!resourceUri.Contains("://", StringComparison.Ordinal))
        {
            var resolvedUri = await TryResolveResourceUriByNameAsync(client, resourceUri, cancellationToken);

            if (resolvedUri is not null)
            {
                resourceUri = resolvedUri;
            }
        }

        var result = await client.ReadResourceAsync(resourceUri, cancellationToken: cancellationToken);

        return JsonSerializer.Serialize(result);
    }

    private static async Task<string> TryResolveResourceUriByNameAsync(McpClient client, string name, CancellationToken cancellationToken)
    {
        try
        {
            var resources = await client.ListResourcesAsync(cancellationToken: cancellationToken);
            var match = resources.FirstOrDefault(resource => string.Equals(resource.Name, name, StringComparison.OrdinalIgnoreCase));

            return match?.Uri;
        }
        catch
        {
            return null;
        }
    }

    private static string GetRequiredStringArgument(AIFunctionArguments arguments, string name)
    {
        if (arguments.TryGetValue(name, out var value) && value is not null)
        {
            var stringValue = value switch
            {
                string text => text,
                JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.String => jsonElement.GetString(),
                _ => value.ToString(),
            };

            if (!string.IsNullOrEmpty(stringValue))
            {
                return stringValue;
            }
        }

        throw new ArgumentException($"Required argument '{name}' is missing or empty.");
    }

    private static Dictionary<string, object> GetOptionalObjectArgument(AIFunctionArguments arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        if (value is Dictionary<string, object> dictionary)
        {
            return dictionary;
        }

        if (value is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.Object)
            {
                var result = new Dictionary<string, object>();

                foreach (var property in jsonElement.EnumerateObject())
                {
                    result[property.Name] = property.Value;
                }

                return result;
            }

            if (jsonElement.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var parsed = JsonDocument.Parse(jsonElement.GetString());

                    if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var result = new Dictionary<string, object>();

                        foreach (var property in parsed.RootElement.EnumerateObject())
                        {
                            result[property.Name] = property.Value;
                        }

                        return result;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (value is string text && text.TrimStart().StartsWith('{'))
        {
            try
            {
                using var parsed = JsonDocument.Parse(text);

                if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var result = new Dictionary<string, object>();

                    foreach (var property in parsed.RootElement.EnumerateObject())
                    {
                        result[property.Name] = property.Value;
                    }

                    return result;
                }
            }
            catch (JsonException)
            {
            }
        }

        return null;
    }

    private static object ConvertJsonElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number when element.TryGetInt64(out var integerValue) => integerValue,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Array => element.EnumerateArray().Select(ConvertJsonElement).ToList(),
            JsonValueKind.Object => element.EnumerateObject().ToDictionary(property => property.Name, property => ConvertJsonElement(property.Value)),
            _ => element.GetRawText(),
        };
    }
}
