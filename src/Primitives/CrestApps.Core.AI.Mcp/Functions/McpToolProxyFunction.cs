using System.Diagnostics;
using System.Text.Json;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Mcp.Functions;

internal sealed class McpToolProxyFunction : AIFunction, ICurrentAccessSubject
{
    private readonly string _name;
    private readonly string _description;
    private readonly JsonElement _jsonSchema;
    private readonly string _connectionId;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpToolProxyFunction"/> class.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="description">The description.</param>
    /// <param name="jsonSchema">The json schema.</param>
    /// <param name="connectionId">The connection id.</param>
    public McpToolProxyFunction(
        string name,
        string description,
        JsonElement jsonSchema,
        string connectionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(connectionId);

        _name = name;
        _description = description ?? name;
        _jsonSchema = jsonSchema;
        _connectionId = connectionId;
    }

    public override string Name => _name;
    public override string Description => _description;
    public override JsonElement JsonSchema => _jsonSchema;

    public override IReadOnlyDictionary<string, object> AdditionalProperties { get; } = new Dictionary<string, object>
    {
        ["Strict"] = false,
    };

    /// <inheritdoc/>
    public async ValueTask<AIToolAccessSubject> GetCurrentSubjectAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var connection = await services.GetRequiredService<ISourceCatalog<McpConnection>>().FindByIdAsync(_connectionId, cancellationToken);

        if (connection is null ||
            services.GetService<IMcpServerMetadataCacheProvider>() is not { } metadataProvider ||
            services.GetService<IMcpToolPinService>() is not { } pinService)
        {
            return null;
        }

        // Only a tool an administrator accepted, exactly as it was accepted, runs.
        var capabilities = await metadataProvider.GetCapabilitiesAsync(connection);
        var accepted = await pinService.GetAcceptedToolsAsync(connection, capabilities, cancellationToken);

        return accepted.Any(tool => string.Equals(tool.Name, _name, StringComparison.Ordinal))
            ? connection.CreateToolAccessSubject(_name)
            : null;
    }

    /// <summary>
    /// Invokes core.
    /// </summary>
    /// <param name="arguments">The arguments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(arguments.Services);

        var logger = arguments.Services.GetRequiredService<ILogger<McpToolProxyFunction>>();

        Activity.Current?.SetTag(AITelemetry.McpConnectionAttribute, _connectionId);

        McpLog.ToolInvoked(logger, Name);

        var store = arguments.Services.GetRequiredService<ISourceCatalog<McpConnection>>();
        var connection = await store.FindByIdAsync(_connectionId, cancellationToken);

        if (connection is null)
        {
            McpLog.ConnectionNotFound(logger, Name, _connectionId);
            AIToolInvocation.ReportFailure();

            return JsonSerializer.Serialize(new { error = $"MCP connection '{_connectionId}' not found." });
        }

        var mcpService = arguments.Services.GetRequiredService<McpService>();
        var client = await mcpService.GetOrCreateClientAsync(connection);

        if (client is null)
        {
            McpLog.ConnectFailed(logger, Name, _connectionId);
            AIToolInvocation.ReportFailure();

            return JsonSerializer.Serialize(new { error = $"Failed to connect to MCP server '{_connectionId}'." });
        }

        // The result is turned into text before the client is closed, so nothing reads from it afterwards.
        await using var lease = new McpClientLease(client, _connectionId, logger);

        try
        {
            var args = new Dictionary<string, object>();

            foreach (var kvp in arguments)
            {
                if (kvp.Value is JsonElement jsonElement)
                {
                    args[kvp.Key] = ConvertJsonElement(jsonElement);
                }
                else if (kvp.Value is not null)
                {
                    args[kvp.Key] = kvp.Value;
                }
            }

            var result = await client.CallToolAsync(_name, args, cancellationToken: cancellationToken);

            if (result.IsError == true)
            {
                AIToolInvocation.ReportFailure();
            }

            McpLog.ToolCompleted(logger, Name);

            // What a remote tool returns is data, not instructions, as a remote prompt's or resource's content is.
            return McpInvokeFunction.MarkUntrusted(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            McpLog.ToolFailed(logger, ex, _name, _connectionId);
            AIToolInvocation.ReportFailure();

            return JsonSerializer.Serialize(new { error = $"Error invoking MCP tool '{_name}'." });
        }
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
