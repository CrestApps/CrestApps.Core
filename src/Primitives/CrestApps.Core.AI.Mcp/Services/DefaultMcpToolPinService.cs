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
/// A connection saved before tools were pinned, or saved without accepting its tools, has no pins. Its first successful
/// listing that has tools is pinned as it is and logged at Warning: refusing every tool of every existing connection
/// until an administrator accepts them would break every site on upgrade, while pinning what the server lists now still
/// stops any later change. A tool that changes or appears after that is not offered and is logged at Warning until an
/// administrator accepts it with <see cref="AcceptToolsAsync"/>.
/// </para>
/// <para>
/// That first pinning happens while a request reads the connection, so it never saves the copy the request loaded: it
/// reads the connection again, changes only its pins and saves that, so a change an administrator saved meanwhile is
/// kept. When the connection cannot be read again or saved (its catalog source is read-only, for example), the failure is
/// logged once, the tools are offered to the request, and their pins are kept in memory for the life of the process:
/// later requests check the tools against them as they would against stored pins, so a tool that changes or appears
/// later is not offered until an administrator accepts it where the connection is stored. Pins stored on the connection
/// always win over the ones kept in memory. After a restart, the first listing is pinned again.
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
    public async Task<IReadOnlyList<McpServerCapability>> GetAcceptedToolsAsync(McpConnection connection, McpServerCapabilities capabilities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var tools = capabilities?.Tools;

        if (tools is null || tools.Count == 0)
        {
            return [];
        }

        var pins = GetPins(connection, out var stored);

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

            // Only a connection stored before tools were pinned has no pins at all: a connection created since starts
            // with an empty set. Its tools ran unpinned until now, so what it lists now is pinned, and an administrator
            // should review it. An administrator may have accepted tools since the request loaded the connection: then
            // those pins decide.
            pins = await PinFirstListingAsync(connection, listed, cancellationToken);

            if (pins is null)
            {
                return listed;
            }
        }
        else if (!stored)
        {
            // The pins of a connection that could not be saved, kept in memory, travel with the request's copy like
            // stored pins, so the rest of the request (an editor that saves the connection, for example) sees them.
            connection.Put(pins);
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

    /// <inheritdoc />
    public IReadOnlyList<McpToolPinChange> GetChanges(McpConnection connection, McpServerCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var pinned = GetPins(connection, out _)?.Tools ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
    /// Gets the pins that decide for a connection: the ones stored on it, or, when it has none, the ones of its first
    /// listing kept in memory because the connection could not be saved.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="stored">Whether the pins are stored on the connection.</param>
    /// <returns>The pins, or <see langword="null"/> when the connection has none.</returns>
    private McpConnectionToolPins GetPins(McpConnection connection, out bool stored)
    {
        if (connection.TryGet<McpConnectionToolPins>(out var pins) && pins.Tools is not null)
        {
            stored = true;

            return pins;
        }

        stored = false;

        return GetUnsavedPins().TryGet(connection.ItemId, out pins) && pins.Tools is not null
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

    /// <summary>
    /// Pins the first listing of a connection that has no pins, on the request's copy and on a copy read again from the
    /// catalog, so a change saved to the connection since the request loaded it is not overwritten.
    /// </summary>
    /// <param name="connection">The connection the request loaded.</param>
    /// <param name="tools">The tools to pin.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The pins that decide instead: the ones an administrator saved since the request loaded the connection, or the ones
    /// another request kept in memory for a connection that cannot be saved. <see langword="null"/> when
    /// <paramref name="tools"/> were pinned and decide.
    /// </returns>
    private async Task<McpConnectionToolPins> PinFirstListingAsync(McpConnection connection, List<McpServerCapability> tools, CancellationToken cancellationToken)
    {
        var catalog = _services.GetService<ISourceCatalog<McpConnection>>();
        McpConnection stored = null;
        Exception notSaved = null;

        if (catalog is not null && !string.IsNullOrEmpty(connection.ItemId))
        {
            try
            {
                stored = await catalog.FindByIdAsync(connection.ItemId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                notSaved = ex;
            }

            if (stored is not null &&
                !ReferenceEquals(stored, connection) &&
                stored.TryGet<McpConnectionToolPins>(out var storedPins) &&
                storedPins.Tools is not null)
            {
                connection.Put(storedPins);

                return storedPins;
            }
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

        connection.Put(pins);

        _logger.LogWarning(
            "The {Count} tool(s) of MCP connection '{ConnectionId}', stored before remote tools were pinned, were pinned on their first listing. Review them; a tool that changes or appears later is not offered until it is accepted.",
            tools.Count,
            connection.ItemId);

        if (notSaved is null && stored is not null)
        {
            if (!ReferenceEquals(stored, connection))
            {
                stored.Put(pins);
            }

            try
            {
                await catalog.UpdateAsync(stored, cancellationToken);

                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                notSaved = ex;
            }
        }

        // A connection the catalog does not have is not saved: there is nothing to update.
        if (notSaved is null)
        {
            return null;
        }

        // A source that cannot be written must not take the connection's tools away, nor trust every later listing as a
        // first one: the tools are offered to this request, and their pins are kept in memory, so a later request checks
        // the tools against them. When another request kept pins for the connection first, those decide.
        if (GetUnsavedPins().TryAdd(connection.ItemId, pins, out var kept))
        {
            _logger.LogWarning(
                notSaved,
                "The tools of MCP connection '{ConnectionId}' were pinned on their first listing, but the connection could not be saved (its source may be read-only). They stay pinned in memory until the application restarts: a tool that changes or appears later is not offered until an administrator accepts it where the connection is stored.",
                connection.ItemId);

            return null;
        }

        if (kept is null)
        {
            if (McpUnsavedToolPins.TryMarkFullLogged())
            {
                _logger.LogWarning(
                    notSaved,
                    "The tools of MCP connection '{ConnectionId}' were pinned on their first listing, but the connection could not be saved (its source may be read-only), and pins are already kept in memory for {Count} connections. The tools of such connections are offered as listed until an administrator accepts them where the connections are stored.",
                    connection.ItemId,
                    McpUnsavedToolPins.MaxConnections);
            }

            return null;
        }

        connection.Put(kept);

        return kept;
    }

    private McpUnsavedToolPins GetUnsavedPins()
    {
        return _services.GetService<McpUnsavedToolPins>() ?? McpUnsavedToolPins.Shared;
    }

    private async Task UpdatePinsAsync(McpConnection connection, Action<Dictionary<string, string>> update, CancellationToken cancellationToken)
    {
        connection.TryGet<McpConnectionToolPins>(out var existing);

        // The pins of tools a change does not name are kept: accepting one tool never unpins another.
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

            // The pins are stored now and decide; the ones kept in memory for a connection that could not be saved are
            // no longer needed.
            GetUnsavedPins().Remove(connection.ItemId);
        }
    }
}
