using System.Text.Json;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// What a host's review page of an MCP connection's tools needs: the rows to show, and accepting or revoking the tools
/// an administrator selected, by the values <see cref="McpToolReviewSelection"/> wrote. A host that shows such a page
/// calls these instead of comparing names and hashes itself.
/// </summary>
public static class McpToolReviewExtensions
{
    /// <summary>
    /// Gets the rows of the review page: each tool the server lists now, or that was accepted before, against the
    /// accepted tools, with the tools that wait for a review first. When the server did not answer, the accepted tools
    /// are shown as <see cref="McpToolReviewItem.IsUnknown"/>, not as removed.
    /// </summary>
    /// <param name="pinService">The pin service.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="capabilities">What the server lists now: fetch it again (invalidate the cached listing first) so the
    /// administrator reviews the current tools.</param>
    /// <returns>The rows.</returns>
    public static McpToolReview GetReview(this IMcpToolPinService pinService, McpConnection connection, McpServerCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(pinService);
        ArgumentNullException.ThrowIfNull(connection);

        var isHealthy = capabilities?.IsHealthy ?? false;
        var tooManyTools = (capabilities?.Tools?.Count ?? 0) > DefaultMcpToolPinService.MaxToolsPerListing;

        var items = pinService.GetChanges(connection, capabilities)
            .Select(change => new McpToolReviewItem(
                change,
                IsUnknown: change.State == McpToolPinState.Removed && !isHealthy,
                NotOffered: GetNotOfferedReason(change, tooManyTools)))
            .OrderBy(item => !item.IsPending)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new McpToolReview
        {
            IsHealthy = isHealthy,
            TooManyTools = tooManyTools,
            Items = items,
        };
    }

    /// <summary>
    /// Accepts the tools an administrator selected on the review page, and saves the connection when anything changed.
    /// A tool posted with a hash is pinned by that hash, the version the page showed, so a tool the server changed since
    /// stays hidden; it is skipped when the server answered and no longer lists it. A tool posted as removed has its pin
    /// forgotten only when the server answered and no longer lists it: when the server did not answer, nothing is
    /// forgotten. A posted name the connection neither lists nor pinned is skipped, and so is every value past
    /// <see cref="McpToolReviewSelection.MaxSelected"/>. Names are compared exactly, as the page wrote them.
    /// </summary>
    /// <param name="pinService">The pin service.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="capabilities">What the server lists now. The cached listing will do.</param>
    /// <param name="selections">The values of the selected checkboxes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was accepted, forgotten and skipped.</returns>
    public static async Task<McpToolReviewOutcome> AcceptReviewedAsync(
        this IMcpToolPinService pinService,
        McpConnection connection,
        McpServerCapabilities capabilities,
        IEnumerable<string> selections,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pinService);
        ArgumentNullException.ThrowIfNull(connection);

        var isHealthy = capabilities?.IsHealthy ?? false;
        var current = ToDictionary(pinService.GetChanges(connection, capabilities));
        var accepted = new List<McpToolPinChange>();
        var acceptedCount = 0;
        var forgottenCount = 0;
        var parsed = McpToolReviewSelection.Parse(selections, out var skipped);

        foreach (var posted in parsed)
        {
            if (!current.TryGetValue(posted.Name, out var change))
            {
                skipped++;

                continue;
            }

            if (posted.State == McpToolPinState.Removed)
            {
                // Forgetting a pin needs the server's word that the tool is gone: a server that did not answer lists
                // nothing, so every accepted tool looks removed.
                if (isHealthy && change.State == McpToolPinState.Removed)
                {
                    accepted.Add(posted);
                    forgottenCount++;
                }
                else
                {
                    skipped++;
                }

                continue;
            }

            // A tool the server answered without is gone; one it did not answer for keeps the version the page showed.
            if (isHealthy && change.State == McpToolPinState.Removed)
            {
                skipped++;

                continue;
            }

            accepted.Add(posted);
            acceptedCount++;
        }

        if (accepted.Count > 0)
        {
            await pinService.AcceptChangesAsync(connection, accepted, cancellationToken);
        }

        return new McpToolReviewOutcome(acceptedCount, forgottenCount, skipped);
    }

    /// <summary>
    /// Revokes the tools an administrator selected on the review page, so they are not offered until they are accepted
    /// again, and saves the connection when anything changed. Only pinned tools are revoked, whether or not the server
    /// answers. Names are compared ignoring case, as the stored pins are: a pinned tool the server now lists with its
    /// name in another case shows under the listed name, and revoking that row removes the stored pin.
    /// </summary>
    /// <param name="pinService">The pin service.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="selections">The values of the selected checkboxes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many tools were revoked.</returns>
    public static async Task<int> RevokeReviewedAsync(
        this IMcpToolPinService pinService,
        McpConnection connection,
        IEnumerable<string> selections,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pinService);
        ArgumentNullException.ThrowIfNull(connection);

        // Compared with no listing, every pinned tool shows as removed, under its stored name, and nothing else shows.
        var pinned = ToDictionary(pinService.GetChanges(connection, null), StringComparer.OrdinalIgnoreCase);

        var names = McpToolReviewSelection.Parse(selections)
            .Select(change => pinned.TryGetValue(change.Name, out var pin) ? pin.Name : null)
            .Where(name => name is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count > 0)
        {
            await pinService.RevokeToolsAsync(connection, names, cancellationToken);
        }

        return names.Count;
    }

    private static McpToolNotOfferedReason GetNotOfferedReason(McpToolPinChange change, bool tooManyTools)
    {
        if (change.Tool is null)
        {
            return McpToolNotOfferedReason.None;
        }

        if (tooManyTools)
        {
            return McpToolNotOfferedReason.TooManyTools;
        }

        return change.Tool.InputSchema is JsonElement schema && RemoteToolText.HasHiddenContractText(schema, out _)
            ? McpToolNotOfferedReason.HiddenSchemaText
            : McpToolNotOfferedReason.None;
    }

    private static Dictionary<string, McpToolPinChange> ToDictionary(IReadOnlyList<McpToolPinChange> changes, StringComparer comparer = null)
    {
        var dictionary = new Dictionary<string, McpToolPinChange>(comparer ?? StringComparer.Ordinal);

        foreach (var change in changes ?? [])
        {
            if (!string.IsNullOrEmpty(change?.Name))
            {
                dictionary.TryAdd(change.Name, change);
            }
        }

        return dictionary;
    }
}
