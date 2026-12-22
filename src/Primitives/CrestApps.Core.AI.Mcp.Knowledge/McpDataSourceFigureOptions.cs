namespace CrestApps.Core.AI.Mcp.Knowledge;

/// <summary>
/// The data sources whose figures the default <see cref="IMcpDataSourceReadAuthorizer"/> lets MCP clients read.
/// </summary>
public sealed class McpDataSourceFigureOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether the figures of every data source may be read by any caller the resource
    /// itself lets in. Off by default.
    /// </summary>
    public bool AllowAllDataSources { get; set; }

    /// <summary>
    /// Gets the data sources whose figures may be read by any caller the resource itself lets in.
    /// </summary>
    public ISet<string> DataSourceIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}
