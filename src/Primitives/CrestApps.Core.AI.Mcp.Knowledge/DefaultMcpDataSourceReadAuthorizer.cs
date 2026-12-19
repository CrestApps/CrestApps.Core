using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Mcp.Knowledge;

/// <summary>
/// The default <see cref="IMcpDataSourceReadAuthorizer"/>: a data source's figures may be read only when
/// <see cref="McpDataSourceFigureOptions"/> lists the data source or allows all of them.
/// </summary>
/// <remarks>
/// Core has no permission per data source, so it cannot tell who may read one. Allowing every data source a figure
/// resource can name would let a client that may read the resource guess its way into any data source; the default
/// therefore allows none, and an application that has permissions per data source replaces this service.
/// </remarks>
public sealed class DefaultMcpDataSourceReadAuthorizer : IMcpDataSourceReadAuthorizer
{
    private readonly McpDataSourceFigureOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMcpDataSourceReadAuthorizer"/> class.
    /// </summary>
    /// <param name="options">The options.</param>
    public DefaultMcpDataSourceReadAuthorizer(IOptions<McpDataSourceFigureOptions> options)
    {
        _options = options.Value;
    }

    /// <inheritdoc />
    public ValueTask<bool> CanReadAsync(string dataSourceId, AIToolCaller caller, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(
            !string.IsNullOrEmpty(dataSourceId) &&
            (_options.AllowAllDataSources || _options.DataSourceIds.Contains(dataSourceId)));
    }
}
