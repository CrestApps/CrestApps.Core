using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Mcp.Knowledge;

/// <summary>
/// Decides whether the caller of an MCP request may read the figures of a data source through the data source figure
/// resource. An application replaces it to map data sources to its own permissions.
/// </summary>
public interface IMcpDataSourceReadAuthorizer
{
    /// <summary>
    /// Determines whether the caller may read the figures of a data source.
    /// </summary>
    /// <param name="dataSourceId">The data source.</param>
    /// <param name="caller">The caller of the MCP request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the caller may read it.</returns>
    ValueTask<bool> CanReadAsync(string dataSourceId, AIToolCaller caller, CancellationToken cancellationToken = default);
}
