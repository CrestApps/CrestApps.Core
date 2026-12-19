using System.Diagnostics;
using System.Text.Json;
using CrestApps.Core.AI.Mcp.Functions;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Mcp.Services;

internal sealed class McpToolRegistryProvider : IToolRegistryProvider
{
    private static readonly JsonElement _emptySchema = JsonSerializer.Deserialize<JsonElement>(
        """{"type": "object", "properties": {}, "additionalProperties": false}""");

    private readonly IMcpServerMetadataCacheProvider _metadataProvider;
    private readonly ISourceCatalog<McpConnection> _store;
    private readonly ILogger<McpToolRegistryProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpToolRegistryProvider"/> class.
    /// </summary>
    /// <param name="metadataProvider">The metadata provider.</param>
    /// <param name="store">The store.</param>
    /// <param name="logger">The logger.</param>
    public McpToolRegistryProvider(
        IMcpServerMetadataCacheProvider metadataProvider,
        ISourceCatalog<McpConnection> store,
        ILogger<McpToolRegistryProvider> logger)
    {
        _metadataProvider = metadataProvider;
        _store = store;
        _logger = logger;
    }

    /// <summary>
    /// Gets tools.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(
        AICompletionContext context,
        CancellationToken cancellationToken = default)
    {
        var mcpConnectionIds = context?.McpConnectionIds;

        if (mcpConnectionIds is null || mcpConnectionIds.Length == 0)
        {
            return [];
        }

        var connections = await _store.GetAsync(mcpConnectionIds, cancellationToken);

        if (connections.Count == 0)
        {
            return [];
        }

        var entries = new List<ToolRegistryEntry>();
        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = CrestAppsTelemetry.OutcomeOk;

        foreach (var connection in connections)
        {
            try
            {
                var capabilities = await _metadataProvider.GetCapabilitiesAsync(connection);

                if (capabilities?.Tools is null || capabilities.Tools.Count == 0)
                {
                    continue;
                }

                var connectionId = connection.ItemId;

                // A profile may take only some of a connection's tools. No entry for the connection means all of
                // them, which keeps every existing profile behaving exactly as it did.
                HashSet<string> allowedToolNames = null;

                if (context.McpToolNames is not null &&
                    context.McpToolNames.TryGetValue(connectionId, out var selectedToolNames) &&
                    selectedToolNames is not null)
                {
                    allowedToolNames = new HashSet<string>(selectedToolNames, StringComparer.Ordinal);
                }

                var skipped = 0;

                foreach (var tool in capabilities.Tools)
                {
                    if (string.IsNullOrWhiteSpace(tool.Name))
                    {
                        continue;
                    }

                    if (allowedToolNames is not null && !allowedToolNames.Contains(tool.Name))
                    {
                        skipped++;
                        continue;
                    }

                    var toolName = tool.Name;
                    var toolDescription = tool.Description ?? toolName;
                    var toolSchema = tool.InputSchema ?? _emptySchema;

                    entries.Add(new ToolRegistryEntry
                    {
                        Id = $"mcp:{connectionId}:{toolName}",
                        Name = toolName,
                        Description = toolDescription,
                        Source = ToolRegistryEntrySource.McpServer,
                        SourceId = connectionId,
                        AccessSubject = AIToolAccessSubject.ForMcpTool(connectionId, toolName),
                        CreateAsync = _ => ValueTask.FromResult<AITool>(
                            new McpToolProxyFunction(toolName, toolDescription, toolSchema, connectionId)),
                    });
                }

                if (allowedToolNames is not null && _logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "MCP connection '{ConnectionId}': {Selected} of {Total} tool(s) selected for this profile; {Skipped} not offered to the model.",
                        connectionId, capabilities.Tools.Count - skipped, capabilities.Tools.Count, skipped);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                outcome = CrestAppsTelemetry.OutcomeError;

                _logger.LogWarning(
                    ex,
                    "Failed to load MCP tool metadata from connection '{ConnectionId}'. Skipping.",
                    connection.ItemId);
            }
        }

        AITelemetry.McpToolResolutionDuration.Record(
            Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
            new KeyValuePair<string, object>(CrestAppsTelemetry.OperationTag, "registry"),
            new KeyValuePair<string, object>(CrestAppsTelemetry.OutcomeTag, outcome));

        return entries;
    }
}
