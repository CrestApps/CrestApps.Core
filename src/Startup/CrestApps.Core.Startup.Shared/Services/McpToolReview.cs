using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// The review of an MCP connection's remote tools that the sample hosts show on a connection's tools page. A connection
/// offers the AI only the tools an administrator accepted there, exactly as they were accepted, so a host without such a
/// page (or pins carried by an import) has connections that offer no tools.
/// </summary>
public static class McpToolReview
{
    /// <summary>
    /// Lists what the connection's server lists now, compared with the accepted tools: the tools waiting for a review
    /// first, then the accepted ones, each group by name.
    /// </summary>
    /// <param name="metadata">The cache of what MCP servers list.</param>
    /// <param name="pinService">The pin service.</param>
    /// <param name="connection">The connection.</param>
    /// <returns>Each tool and how it compares with the accepted ones, removed tools included.</returns>
    public static async Task<IReadOnlyList<McpToolPinChange>> GetChangesAsync(
        IMcpServerMetadataCacheProvider metadata,
        IMcpToolPinService pinService,
        McpConnection connection)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(pinService);
        ArgumentNullException.ThrowIfNull(connection);

        // The administrator reviews what the server lists now, not what was cached before.
        await metadata.InvalidateAsync(connection.ItemId);

        var capabilities = await metadata.GetCapabilitiesAsync(connection);

        return pinService.GetChanges(connection, capabilities)
            .OrderBy(change => change.State == McpToolPinState.Accepted)
            .ThenBy(change => change.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Gets the value a review page posts for a tool: the hash the administrator was shown and the tool's name.
    /// </summary>
    /// <param name="change">The tool as the page shows it.</param>
    /// <returns>The value to post.</returns>
    public static string ToSelection(McpToolPinChange change)
    {
        ArgumentNullException.ThrowIfNull(change);

        return $"{change.Hash}|{change.Name}";
    }

    /// <summary>
    /// Accepts the selected tools as the page showed them, and saves the connection. A tool the server no longer lists
    /// as it was shown stays hidden, because the hash the administrator was shown no longer matches. A posted name the
    /// server does not list, and that is not pinned, is ignored.
    /// </summary>
    /// <param name="metadata">The cache of what MCP servers list.</param>
    /// <param name="pinService">The pin service.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="selections">The posted values (see <see cref="ToSelection"/>).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many tools were accepted.</returns>
    public static async Task<int> AcceptAsync(
        IMcpServerMetadataCacheProvider metadata,
        IMcpToolPinService pinService,
        McpConnection connection,
        IEnumerable<string> selections,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(pinService);
        ArgumentNullException.ThrowIfNull(connection);

        var current = pinService.GetChanges(connection, await metadata.GetCapabilitiesAsync(connection));
        var accepted = new List<McpToolPinChange>();

        foreach (var (hash, name) in Parse(selections))
        {
            // Names compare as the pins do, ignoring case.
            var change = current.FirstOrDefault(change => string.Equals(change.Name, name, StringComparison.OrdinalIgnoreCase));

            if (change is null)
            {
                continue;
            }

            if (change.State == McpToolPinState.Removed)
            {
                // Accepting a removed tool forgets it.
                accepted.Add(change);

                continue;
            }

            if (!string.IsNullOrEmpty(hash))
            {
                // The hash the administrator was shown, not the tool as it is now.
                accepted.Add(change with { Hash = hash });
            }
        }

        if (accepted.Count > 0)
        {
            await pinService.AcceptChangesAsync(connection, accepted, cancellationToken);
        }

        return accepted.Count;
    }

    /// <summary>
    /// Stops offering the selected tools until they are accepted again, and saves the connection. Only pinned tools are
    /// revoked.
    /// </summary>
    /// <param name="pinService">The pin service.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="selections">The posted values (see <see cref="ToSelection"/>).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many tools were revoked.</returns>
    public static async Task<int> RevokeAsync(
        IMcpToolPinService pinService,
        McpConnection connection,
        IEnumerable<string> selections,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pinService);
        ArgumentNullException.ThrowIfNull(connection);

        // Compared with no listing, every pinned tool shows as removed and every other one is absent.
        var pinned = pinService.GetChanges(connection, null)
            .Where(change => change.State != McpToolPinState.New)
            .Select(change => change.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var names = Parse(selections)
            .Select(selection => selection.Name)
            .Where(pinned.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count > 0)
        {
            await pinService.RevokeToolsAsync(connection, names, cancellationToken);
        }

        return names.Count;
    }

    private static IEnumerable<(string Hash, string Name)> Parse(IEnumerable<string> selections)
    {
        foreach (var selection in selections ?? [])
        {
            var separator = selection?.IndexOf('|') ?? -1;

            if (separator < 0 || separator == selection.Length - 1)
            {
                continue;
            }

            yield return (selection[..separator], selection[(separator + 1)..]);
        }
    }
}
