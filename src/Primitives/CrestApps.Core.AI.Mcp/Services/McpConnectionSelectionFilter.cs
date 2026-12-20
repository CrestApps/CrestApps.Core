using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Keeps the selected MCP connection ids of connections that exist and that the caller of the request may use: the
/// <see cref="IAIToolAccessGate"/> offers the caller the connection's own rule, or the override of one of its tools (see
/// <see cref="McpConnectionAccess"/>). It
/// runs before anything reaches the remote server, so a made-up selection never makes the application call a server with
/// the connection's stored credentials on behalf of a caller who may not use it.
/// </summary>
internal sealed class McpConnectionSelectionFilter : IAIConnectionSelectionFilter
{
    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpConnectionSelectionFilter"/> class.
    /// </summary>
    /// <param name="services">
    /// The services of the request, used to resolve the connection store, the access gate and the accessor of the caller
    /// when they are registered.
    /// </param>
    public McpConnectionSelectionFilter(IServiceProvider services)
    {
        _services = services;
    }

    /// <inheritdoc />
    public string ConnectionType => AIConnectionSelectionTypes.Mcp;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<string>> FilterAsync(
        IReadOnlyCollection<string> connectionIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionIds);

        // Without a store no connection exists, and without a gate nobody may be shown to use one: none is kept.
        var store = _services.GetService<ISourceCatalog<McpConnection>>();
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
            if (connection is not null && await McpConnectionAccess.CanUseAsync(gate, connection, caller, cancellationToken))
            {
                kept.Add(connection.ItemId);
            }
        }

        return kept;
    }
}
