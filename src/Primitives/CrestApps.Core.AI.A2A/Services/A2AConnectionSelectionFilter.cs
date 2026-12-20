using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.A2A.Services;

/// <summary>
/// Keeps the selected A2A connection ids of connections that exist and whose agent the caller of the request may call:
/// the <see cref="IAIToolAccessGate"/> offers the caller the connection's rule. It runs before anything reaches the
/// remote agent, so a made-up selection never makes the application call an agent with the connection's stored
/// credentials on behalf of a caller who may not use it.
/// </summary>
internal sealed class A2AConnectionSelectionFilter : IAIConnectionSelectionFilter
{
    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="A2AConnectionSelectionFilter"/> class.
    /// </summary>
    /// <param name="services">
    /// The services of the request, used to resolve the connection store, the access gate and the accessor of the caller
    /// when they are registered.
    /// </param>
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

        // Without a store no connection exists, and without a gate nobody may be shown to use one: none is kept.
        var store = _services.GetService<ICatalog<A2AConnection>>();
        var gate = _services.GetService<IAIToolAccessGate>();

        if (store is null || gate is null || connectionIds.Count == 0)
        {
            return [];
        }

        var connections = await store.GetAsync(connectionIds, cancellationToken);

        if (connections is null || connections.Count == 0)
        {
            return [];
        }

        var caller = AIToolCaller.From(_services.GetService<IUserAccessor>());
        var kept = new List<string>(connections.Count);

        foreach (var connection in connections)
        {
            if (connection is null || string.IsNullOrEmpty(connection.ItemId))
            {
                continue;
            }

            // Every skill of the agent takes the connection's rule (an A2A connection has no override per skill), so
            // the subject the agent list checks, named after the connection, decides for all of them.
            var subjectName = string.IsNullOrEmpty(connection.DisplayText)
                ? connection.ItemId
                : connection.DisplayText;

            if (await gate.CanOfferAsync(connection.CreateAccessSubject(subjectName), caller, cancellationToken))
            {
                kept.Add(connection.ItemId);
            }
        }

        return kept;
    }
}
