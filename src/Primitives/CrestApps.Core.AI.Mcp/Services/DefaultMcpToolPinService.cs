using System.Collections.Concurrent;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// The default <see cref="IMcpToolPinService"/>. Pins are stored on the connection (<see cref="McpConnectionToolPins"/>).
/// </summary>
/// <remarks>
/// <para>
/// A connection offers no tools until an administrator accepts them (<see cref="AcceptToolsAsync"/> or
/// <see cref="AcceptChangesAsync"/>), which stores only the tools the administrator accepted. That holds for a connection
/// created since tools were pinned and for one stored before (it has no pins at all): neither is trusted on its first
/// listing. Such a connection is logged at Warning once per connection and process, and <see cref="GetChanges"/> shows
/// every tool it lists as <see cref="McpToolPinState.New"/>. A tool that changes or appears after it was accepted is not
/// offered either, and is logged, until it is accepted. A server listing with more than <see cref="MaxToolsPerListing"/>
/// tools offers none of them.
/// </para>
/// <para>
/// A request never writes the connection: what it writes may never be committed (a minimal endpoint has no unit of work),
/// and the copy it loaded may be the one a document store tracks, so saving it could overwrite a change an administrator
/// saved meanwhile.
/// </para>
/// <para>
/// Remote tool names are matched the way the tool registry matches names: ignoring case. When a server lists two tools
/// whose names differ only by case, only the first in ordinal order is offered and the other is logged.
/// </para>
/// </remarks>
public sealed class DefaultMcpToolPinService : IMcpToolPinService
{
    /// <summary>
    /// The most tools one listing of a remote server may have. A listing with more offers none of its tools, with a
    /// warning in the log: a server that lists that many tools would crowd the model's tool list, and no administrator
    /// reviews that many tools.
    /// </summary>
    public const int MaxToolsPerListing = 1000;

    // The connections already logged as waiting for review, so a connection is logged once rather than on every request.
    // Bounded: past it, nothing more is remembered and such connections are logged on every request.
    private const int MaxReviewWarnings = 4096;

    private static readonly ConcurrentDictionary<string, byte> _reviewWarned = new(StringComparer.Ordinal);

    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMcpToolPinService"/> class.
    /// </summary>
    /// <param name="services">The services the connection catalog is read from.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    public DefaultMcpToolPinService(
        IServiceProvider services,
        TimeProvider timeProvider,
        ILogger<DefaultMcpToolPinService> logger)
    {
        _services = services;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<McpServerCapability>> GetAcceptedToolsAsync(McpConnection connection, McpServerCapabilities capabilities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        return Task.FromResult<IReadOnlyList<McpServerCapability>>(GetAcceptedTools(connection, capabilities));
    }

    /// <inheritdoc />
    public IReadOnlyList<McpToolPinChange> GetChanges(McpConnection connection, McpServerCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // A connection without stored pins has accepted nothing, so every tool it lists is new.
        var pinned = GetStoredPins(connection)?.Tools ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changes = new List<McpToolPinChange>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A tool whose name differs from another's only by case is never offered, so it is not shown for review either.
        foreach (var tool in DistinctByName(capabilities?.Tools ?? [], connection.ItemId, logger: null))
        {
            seen.Add(tool.Name);

            var hash = McpToolPinning.ComputeHash(tool);
            var state = !TryGetPin(pinned, tool.Name, out var pinnedHash)
                ? McpToolPinState.New
                : string.Equals(pinnedHash, hash, StringComparison.Ordinal)
                    ? McpToolPinState.Accepted
                    : McpToolPinState.Changed;

            changes.Add(new McpToolPinChange(tool.Name, state, tool, hash));
        }

        foreach (var name in pinned.Keys)
        {
            if (seen.Add(name))
            {
                changes.Add(new McpToolPinChange(name, McpToolPinState.Removed, null, null));
            }
        }

        return changes;
    }

    /// <inheritdoc />
    public Task AcceptChangesAsync(McpConnection connection, IEnumerable<McpToolPinChange> changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(changes);

        return UpdatePinsAsync(connection, pins =>
        {
            foreach (var change in changes)
            {
                if (string.IsNullOrEmpty(change?.Name))
                {
                    continue;
                }

                pins.Remove(change.Name);

                if (change.State != McpToolPinState.Removed && !string.IsNullOrEmpty(change.Hash))
                {
                    // The hash the administrator was shown, not the tool as it is now: a tool that changed since the
                    // review stays hidden.
                    pins[change.Name] = change.Hash;
                }
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task AcceptToolsAsync(McpConnection connection, IEnumerable<McpServerCapability> tools, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tools);

        return UpdatePinsAsync(connection, pins =>
        {
            foreach (var tool in tools)
            {
                if (!string.IsNullOrEmpty(tool?.Name))
                {
                    pins.Remove(tool.Name);
                    pins[tool.Name] = McpToolPinning.ComputeHash(tool);
                }
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task RevokeToolsAsync(McpConnection connection, IEnumerable<string> toolNames, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(toolNames);

        return UpdatePinsAsync(connection, pins =>
        {
            foreach (var name in toolNames)
            {
                if (!string.IsNullOrEmpty(name))
                {
                    pins.Remove(name);
                }
            }
        }, cancellationToken);
    }

    private List<McpServerCapability> GetAcceptedTools(McpConnection connection, McpServerCapabilities capabilities)
    {
        var tools = capabilities?.Tools;

        if (tools is null || tools.Count == 0)
        {
            return [];
        }

        if (tools.Count > MaxToolsPerListing)
        {
            _logger.LogWarning(
                "The tools of MCP connection '{ConnectionId}' are not offered because its server lists {Count} tools, more than the {Max} one listing may have.",
                connection.ItemId,
                tools.Count,
                MaxToolsPerListing);

            return [];
        }

        var pins = GetStoredPins(connection);

        // A connection whose tools nobody accepted yet (one created since tools were pinned, or one stored before) offers
        // none: its first listing is not trusted.
        if (pins is null || pins.Tools.Count == 0)
        {
            WarnWaitingForReview(connection, tools.Count);

            return [];
        }

        var accepted = new List<McpServerCapability>(tools.Count);

        foreach (var tool in tools)
        {
            if (string.IsNullOrEmpty(tool?.Name))
            {
                continue;
            }

            if (!TryGetPin(pins.Tools, tool.Name, out var hash))
            {
                _logger.LogWarning(
                    "The tool '{ToolName}' of MCP connection '{ConnectionId}' is new and is not offered until it is accepted.",
                    tool.Name,
                    connection.ItemId);

                continue;
            }

            if (!string.Equals(hash, McpToolPinning.ComputeHash(tool), StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "The tool '{ToolName}' of MCP connection '{ConnectionId}' changed its description or input schema since it was accepted, so it is not offered until it is accepted again.",
                    tool.Name,
                    connection.ItemId);

                continue;
            }

            accepted.Add(tool);
        }

        return DistinctByName(accepted, connection.ItemId, _logger);
    }

    /// <summary>
    /// Logs, once per connection and process, that a connection offers no tools because none was accepted yet.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="count">How many tools its server lists.</param>
    private void WarnWaitingForReview(McpConnection connection, int count)
    {
        var key = connection.ItemId ?? string.Empty;

        if (_reviewWarned.ContainsKey(key) ||
            (_reviewWarned.Count < MaxReviewWarnings && !_reviewWarned.TryAdd(key, 0)))
        {
            return;
        }

        _logger.LogWarning(
            "MCP connection '{ConnectionId}' has no accepted tools, so none of the {Count} tool(s) its server lists is offered. An administrator reviews and accepts them on the connection's tools page.",
            connection.ItemId,
            count);
    }

    /// <summary>
    /// Keeps one tool of each name, comparing names the way the tool registry does (ignoring case): of tools whose names
    /// differ only by case, the first in ordinal order is kept, whatever order the server lists them in, and the others
    /// are logged. Tools without a name are left out. The order of the kept tools is the order they were listed in.
    /// </summary>
    /// <param name="tools">The tools.</param>
    /// <param name="connectionId">The connection, for the log.</param>
    /// <param name="logger">The logger, or <see langword="null"/> to log nothing.</param>
    /// <returns>The kept tools.</returns>
    internal static List<McpServerCapability> DistinctByName(IEnumerable<McpServerCapability> tools, string connectionId, ILogger logger)
    {
        var named = tools.Where(tool => !string.IsNullOrEmpty(tool?.Name)).ToList();
        var kept = new Dictionary<string, McpServerCapability>(named.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var tool in named.OrderBy(tool => tool.Name, StringComparer.Ordinal))
        {
            if (kept.TryGetValue(tool.Name, out var first))
            {
                if (!ReferenceEquals(first, tool) && !string.Equals(first.Name, tool.Name, StringComparison.Ordinal))
                {
                    logger?.LogWarning(
                        "The tool '{ToolName}' of MCP connection '{ConnectionId}' is not offered because its name differs from the name of the tool '{KeptToolName}' only by case.",
                        tool.Name,
                        connectionId,
                        first.Name);
                }

                continue;
            }

            kept.Add(tool.Name, tool);
        }

        return named.Where(tool => kept.TryGetValue(tool.Name, out var keptTool) && ReferenceEquals(keptTool, tool)).ToList();
    }

    /// <summary>
    /// Gets the pins stored on a connection.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The stored pins, or <see langword="null"/> when the connection has none.</returns>
    private static McpConnectionToolPins GetStoredPins(McpConnection connection)
    {
        return connection.TryGet<McpConnectionToolPins>(out var pins) && pins.Tools is not null
            ? pins
            : null;
    }

    private static bool TryGetPin(Dictionary<string, string> pins, string name, out string hash)
    {
        if (pins.TryGetValue(name, out hash))
        {
            return true;
        }

        // Pins stored before names were matched ignoring case are read back with an exact comparer.
        foreach (var (pinnedName, pinnedHash) in pins)
        {
            if (string.Equals(pinnedName, name, StringComparison.OrdinalIgnoreCase))
            {
                hash = pinnedHash;

                return true;
            }
        }

        hash = null;

        return false;
    }

    private static Dictionary<string, string> CopyPins(Dictionary<string, string> existing)
    {
        var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (existing is not null)
        {
            // Pins stored before names were matched ignoring case may hold two names that differ only by case: the
            // first in ordinal order is kept, as it is when the tools are offered.
            foreach (var (name, hash) in existing.OrderBy(pin => pin.Key, StringComparer.Ordinal))
            {
                if (!string.IsNullOrEmpty(name))
                {
                    pins.TryAdd(name, hash);
                }
            }
        }

        return pins;
    }

    private async Task UpdatePinsAsync(McpConnection connection, Action<Dictionary<string, string>> update, CancellationToken cancellationToken)
    {
        // The pins of tools a change does not name are kept: accepting one tool never unpins another. Accepting one tool
        // of a connection without stored pins stores that tool alone, and the others wait for review.
        var existing = GetStoredPins(connection);

        var pins = new McpConnectionToolPins
        {
            Tools = CopyPins(existing?.Tools),
            AcceptedUtc = _timeProvider.GetUtcNow().UtcDateTime,
        };

        update(pins.Tools);

        connection.Put(pins);

        // Should every pin be revoked later, the connection is logged again as waiting for review.
        _reviewWarned.TryRemove(connection.ItemId ?? string.Empty, out _);

        var catalog = _services.GetService<ISourceCatalog<McpConnection>>();

        if (catalog is not null)
        {
            await catalog.UpdateAsync(connection, cancellationToken);
        }
    }
}
