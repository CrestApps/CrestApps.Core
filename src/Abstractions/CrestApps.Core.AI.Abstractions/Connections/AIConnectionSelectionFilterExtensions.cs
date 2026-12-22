namespace CrestApps.Core.AI.Connections;

/// <summary>
/// Applies the registered <see cref="IAIConnectionSelectionFilter"/> instances to a selection of connections.
/// </summary>
public static class AIConnectionSelectionFilterExtensions
{
    /// <summary>
    /// Keeps the selected connection ids that every filter of <paramref name="connectionType"/> accepts.
    /// </summary>
    /// <param name="filters">The registered filters.</param>
    /// <param name="connectionType">The kind of connection, one of <see cref="AIConnectionSelectionTypes"/>.</param>
    /// <param name="connectionIds">The selected ids.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The kept ids in their selected order, or <see langword="null"/> when <paramref name="connectionIds"/> is
    /// <see langword="null"/>. No id is kept when no filter handles <paramref name="connectionType"/>.
    /// </returns>
    public static async ValueTask<string[]> FilterConnectionIdsAsync(
        this IEnumerable<IAIConnectionSelectionFilter> filters,
        string connectionType,
        IEnumerable<string> connectionIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentException.ThrowIfNullOrEmpty(connectionType);

        if (connectionIds is null)
        {
            return null;
        }

        var selected = connectionIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (selected.Length == 0)
        {
            return [];
        }

        var handled = false;
        IReadOnlyCollection<string> kept = selected;

        foreach (var filter in filters)
        {
            if (filter is null || !string.Equals(filter.ConnectionType, connectionType, StringComparison.Ordinal))
            {
                continue;
            }

            handled = true;
            kept = await filter.FilterAsync(kept, cancellationToken) ?? [];

            if (kept.Count == 0)
            {
                return [];
            }
        }

        if (!handled)
        {
            return [];
        }

        var keptIds = kept.ToHashSet(StringComparer.Ordinal);

        return selected
            .Where(keptIds.Contains)
            .ToArray();
    }
}
