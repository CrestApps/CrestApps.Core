using System.Diagnostics;
using System.Text.Json;
using CrestApps.Core.AI.Mcp.Functions;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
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
    private readonly IMcpToolPinService _pinService;
    private readonly IAIToolAccessGate _accessGate;
    private readonly IUserAccessor _userAccessor;
    private readonly ILogger<McpToolRegistryProvider> _logger;
    private readonly AIToolOfferNotes _offerNotes;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpToolRegistryProvider"/> class.
    /// </summary>
    /// <param name="metadataProvider">The metadata provider.</param>
    /// <param name="store">The store.</param>
    /// <param name="pinService">The pins of the tools administrators accepted; only those tools are offered.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="accessGate">
    /// The access gate, which decides whether the caller may use a connection before its server is asked for its tools,
    /// or <see langword="null"/> when none is registered: then no connection's tools are listed.
    /// </param>
    /// <param name="userAccessor">The accessor of the caller, or <see langword="null"/> when there is none: then the caller is a visitor.</param>
    public McpToolRegistryProvider(
        IMcpServerMetadataCacheProvider metadataProvider,
        ISourceCatalog<McpConnection> store,
        IMcpToolPinService pinService,
        ILogger<McpToolRegistryProvider> logger,
        IAIToolAccessGate accessGate = null,
        IUserAccessor userAccessor = null,
        AIToolOfferNotes offerNotes = null)
    {
        _offerNotes = offerNotes;
        _metadataProvider = metadataProvider;
        _store = store;
        _pinService = pinService;
        _logger = logger;
        _accessGate = accessGate;
        _userAccessor = userAccessor;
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
        var caller = AIToolCaller.From(_userAccessor);

        foreach (var connection in connections)
        {
            // A profile's connections reach here without the selection filter an interaction's go through. A caller who
            // may use none of a connection's tools must not make the application call its server with the connection's
            // stored credentials: the connection is skipped before its server is asked. A caller offered one tool through
            // a per-tool rule keeps the connection, and then only that tool is offered: each tool is still offered only
            // when the gate offers it.
            if (!await McpConnectionAccess.CanUseAsync(_accessGate, connection, caller, cancellationToken))
            {
                // Recorded with the tools the request did not offer, under the connection's name.
                _offerNotes?.NoteRefused(connection.DisplayText ?? connection.ItemId, AIToolOfferNotes.ConnectionAccess);

                continue;
            }

            try
            {
                var capabilities = await _metadataProvider.GetCapabilitiesAsync(connection);

                if (capabilities?.Tools is null || capabilities.Tools.Count == 0)
                {
                    continue;
                }

                var connectionId = connection.ItemId;

                // Only the tools an administrator accepted, exactly as they were accepted, are offered.
                var acceptedTools = await _pinService.GetAcceptedToolsAsync(connection, capabilities, cancellationToken);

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

                foreach (var tool in acceptedTools)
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

                    // A name the schema defines, an enum or const value, or a pattern is sent to the model as the server
                    // wrote it, because cleaning it would change what the tool accepts. Hidden characters there would
                    // reach the model unseen, so the tool is not offered at all.
                    if (tool.InputSchema is JsonElement contractSchema &&
                        RemoteToolText.HasHiddenContractText(contractSchema, out var hiddenIn))
                    {
                        skipped++;
                        _logger.LogWarning(
                            "The tool '{ToolName}' of MCP connection '{ConnectionId}' is not offered because {HiddenIn} of its input schema has characters a person cannot see.",
                            RemoteToolText.LimitName(toolName),
                            connectionId,
                            hiddenIn);

                        continue;
                    }

                    // The remote server wrote the description: it is cut to a length so it cannot crowd out the prompt.
                    var toolDescription = RemoteToolText.Limit(tool.Description) ?? toolName;
                    // The descriptions and titles inside the input schema reach the model too: they are cleaned the same way.
                    var toolSchema = tool.InputSchema is JsonElement inputSchema
                        ? RemoteToolText.SanitizeSchema(inputSchema)
                        : _emptySchema;
                    var subject = connection.CreateToolAccessSubject(toolName);

                    entries.Add(new ToolRegistryEntry
                    {
                        Id = $"mcp:{connectionId}:{toolName}",
                        Name = toolName,
                        Description = toolDescription,
                        Source = ToolRegistryEntrySource.McpServer,
                        SourceId = connectionId,
                        Kind = subject.Kind,
                        RequiresApproval = subject.RequiresApproval,

                        // An administrator's "always ask" on the connection or the tool is a floor no approval policy lowers.
                        ApprovalFloor = subject.ApprovalFloor,
                        AccessSubject = subject,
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
