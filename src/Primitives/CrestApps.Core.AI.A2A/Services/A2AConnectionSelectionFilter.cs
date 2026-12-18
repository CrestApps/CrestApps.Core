using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.A2A.Services;

/// <summary>
/// Keeps the selected A2A connection ids of connections that exist.
/// </summary>
internal sealed class A2AConnectionSelectionFilter : IAIConnectionSelectionFilter
{
    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="A2AConnectionSelectionFilter"/> class.
    /// </summary>
    /// <param name="services">The service provider, used to resolve the connection store when one is registered.</param>
    public A2AConnectionSelectionFilter(IServiceProvider services)
    {
        _services = services;
    }

    /// <inheritdoc />
    public string ConnectionType => AIConnectionSelectionTypes.A2A;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<string>> FilterAsync(
        IReadOnlyCollection<string> connectionIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionIds);

        // Without a store no connection exists, so none is kept.
        var store = _services.GetService<ICatalog<A2AConnection>>();

        if (store is null || connectionIds.Count == 0)
        {
            return [];
        }

        var connections = await store.GetAsync(connectionIds, cancellationToken);

        return connections?
            .Where(connection => connection is not null)
            .Select(connection => connection.ItemId)
            .ToArray() ?? [];
    }
}
