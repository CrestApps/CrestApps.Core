using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Keeps the selected MCP connection ids of connections that exist and that the caller of the request may use: the
/// <see cref="IAIToolAccessGate"/> offers the caller the connection's own rule, or the override of one of its tools. It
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
            if (connection is not null && await CanUseAsync(gate, connection, caller, cancellationToken))
            {
                kept.Add(connection.ItemId);
            }
        }

        return kept;
    }

    /// <summary>
    /// Determines whether the caller may use a connection: whether the gate offers the caller the connection's own rule
    /// or the override of any of its tools. An override may open one tool wider than its connection, so a caller offered
    /// only that tool keeps the connection; the tool registry then offers that caller that tool alone. Nothing is asked of
    /// the remote server.
    /// </summary>
    /// <param name="gate">The access gate.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the caller may use the connection.</returns>
    private static async ValueTask<bool> CanUseAsync(
        IAIToolAccessGate gate,
        McpConnection connection,
        AIToolCaller caller,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(connection.ItemId))
        {
            return false;
        }

        if (await gate.CanOfferAsync(connection.CreateConnectionAccessSubject(), caller, cancellationToken))
        {
            return true;
        }

        if (!connection.TryGet<McpConnectionAccessMetadata>(out var access) || access.Tools is null)
        {
            return false;
        }

        foreach (var toolName in access.Tools.Keys)
        {
            if (!string.IsNullOrEmpty(toolName) &&
                await gate.CanOfferAsync(connection.CreateToolAccessSubject(toolName), caller, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }
}
