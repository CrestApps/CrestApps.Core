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
/// A connection saved before tools were pinned, or saved without accepting its tools, has no pins. Refusing every tool of
/// every such connection until an administrator accepts them would break every site on upgrade, so the first successful
/// listing that has tools seen by this process is kept in memory (never stored) and used as the connection's accepted
/// tools, with a warning in the log. A tool that changes or appears after that is not offered and is logged at Warning
/// until an administrator accepts the connection's tools (<see cref="AcceptToolsAsync"/> or
/// <see cref="AcceptChangesAsync"/>), which stores them. Pins stored on the connection always win over the ones kept in
/// memory. After a restart, the first listing is kept again.
/// </para>
/// <para>
/// A request never writes the connection: what it writes may never be committed (a minimal endpoint has no unit of work),
/// and the copy it loaded may be the one a document store tracks, so saving it could overwrite a change an administrator
/// saved meanwhile. The pins kept in memory are never put on the connection either, so an editor that saves the
/// connection cannot store pins nobody reviewed. Past 1,024 such connections in one container, a new connection without
/// pins is offered no tools, and that is logged once. A connection without an id is offered no tools
/// until its tools are accepted.
/// </para>
/// <para>
/// Remote tool names are matched the way the tool registry matches names: ignoring case. When a server lists two tools
/// whose names differ only by case, only the first in ordinal order is offered and the other is logged.
/// </para>
/// </remarks>
public sealed class DefaultMcpToolPinService : IMcpToolPinService
{
    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;
    private readonly McpUnsavedToolPins _unsavedPins;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMcpToolPinService"/> class.
    /// </summary>
    /// <param name="services">
    /// The services the connection catalog and the first listings kept in memory are read from. A container that does
    /// not register those listings (a host that builds this service itself) gets a cache of this instance's own, never one
    /// shared by the process.
    /// </param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    public DefaultMcpToolPinService(
        IServiceProvider services,
        TimeProvider timeProvider,
        ILogger<DefaultMcpToolPinService> logger)
    {
        _services = services;
        _timeProvider = timeProvider;
        _unsavedPins = services.GetService<McpUnsavedToolPins>() ?? new McpUnsavedToolPins();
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

        var pinned = GetPins(connection)?.Tools ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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

        // A copy: neither the stored pins nor the ones kept in memory are changed here, and the ones kept in memory are
        // never put on the connection.
        var pins = GetPins(connection);

        if (pins is null)
        {
            if (!capabilities.IsHealthy)
            {
                return [];
            }

            var listed = DistinctByName(tools, connection.ItemId, _logger);

            if (listed.Count == 0)
            {
                return [];
            }

            pins = KeepFirstListing(connection, listed);

            if (pins is null)
            {
                return [];
            }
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
    /// Keeps the first listing of a connection that has no pins in memory, so later listings are checked against it.
    /// Nothing is written to the connection or its catalog.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="tools">The tools listed, one of each name.</param>
    /// <returns>
    /// The pins that decide: the ones kept now, or the ones another request kept first. <see langword="null"/> when no
    /// tool may be offered: the connection has no id, or there is no room for another connection.
    /// </returns>
    private McpConnectionToolPins KeepFirstListing(McpConnection connection, List<McpServerCapability> tools)
    {
        if (string.IsNullOrEmpty(connection.ItemId))
        {
            _logger.LogWarning("The tools of an MCP connection without an id are not offered until they are accepted.");

            return null;
        }

        var pins = new McpConnectionToolPins
        {
            Tools = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            AcceptedUtc = _timeProvider.GetUtcNow().UtcDateTime,
        };

        foreach (var tool in tools)
        {
            pins.Tools[tool.Name] = McpToolPinning.ComputeHash(tool);
        }

        if (_unsavedPins.TryAdd(connection.ItemId, pins, out var kept))
        {
            _logger.LogWarning(
                "MCP connection '{ConnectionId}' has no accepted tools stored, so the {Count} tool(s) of its first listing are used as its accepted tools, kept in memory until the application restarts. Review and accept them on the connection's tools page; a tool that changes or appears later is not offered until it is accepted.",
                connection.ItemId,
                tools.Count);

            return kept;
        }

        if (kept is null)
        {
            if (_unsavedPins.TryMarkFullLogged())
            {
                _logger.LogWarning(
                    "The tools of MCP connection '{ConnectionId}' are not offered: it has no accepted tools stored, and there is no room to keep the first listing of more than {Count} such connections in memory. Accept the tools of such connections on their tools page.",
                    connection.ItemId,
                    _unsavedPins.Capacity);
            }

            return null;
        }

        return kept;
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
    /// Gets the pins that decide for a connection: the ones stored on it, or, when it has none, a copy of the ones of its
    /// first listing kept in memory. The ones kept in memory are returned to the caller only, never put on the connection.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The pins, or <see langword="null"/> when the connection has none.</returns>
    private McpConnectionToolPins GetPins(McpConnection connection)
    {
        if (connection.TryGet<McpConnectionToolPins>(out var pins) && pins.Tools is not null)
        {
            return pins;
        }

        return _unsavedPins.TryGet(connection.ItemId, out pins) && pins.Tools is not null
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
        // The pins of tools a change does not name are kept: accepting one tool never unpins another. A connection
        // without stored pins starts from its first listing kept in memory, which the review showed as accepted.
        var existing = GetPins(connection);

        var pins = new McpConnectionToolPins
        {
            Tools = CopyPins(existing?.Tools),
            AcceptedUtc = _timeProvider.GetUtcNow().UtcDateTime,
        };

        update(pins.Tools);

        connection.Put(pins);

        var catalog = _services.GetService<ISourceCatalog<McpConnection>>();

        if (catalog is not null)
        {
            await catalog.UpdateAsync(connection, cancellationToken);

            // The pins are stored now and decide; the first listing kept in memory is no longer needed.
            _unsavedPins.Remove(connection.ItemId);
        }
    }
}
