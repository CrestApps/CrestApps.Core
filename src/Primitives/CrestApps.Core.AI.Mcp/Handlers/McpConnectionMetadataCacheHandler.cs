using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.Handlers;
using CrestApps.Core.Models;

namespace CrestApps.Core.AI.Mcp.Handlers;

/// <summary>
/// Forgets the cached listing of an MCP connection's server when the connection is saved or deleted. Its endpoint or
/// credentials may have changed, and a cached listing of the old server would otherwise be offered, for the length of
/// the cache, while calls go to the new one. The accepted tools stay: the new server's listing must match them.
/// </summary>
internal sealed class McpConnectionMetadataCacheHandler : CatalogEntryHandlerBase<McpConnection>
{
    private readonly IMcpServerMetadataCacheProvider _metadataProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpConnectionMetadataCacheHandler"/> class.
    /// </summary>
    /// <param name="metadataProvider">The cache of server listings.</param>
    public McpConnectionMetadataCacheHandler(IMcpServerMetadataCacheProvider metadataProvider)
    {
        _metadataProvider = metadataProvider;
    }

    /// <inheritdoc />
    public override Task UpdatedAsync(UpdatedContext<McpConnection> context, CancellationToken cancellationToken = default)
        => InvalidateAsync(context.Model);

    /// <inheritdoc />
    public override Task DeletedAsync(DeletedContext<McpConnection> context, CancellationToken cancellationToken = default)
        => InvalidateAsync(context.Model);

    private Task InvalidateAsync(McpConnection connection)
        => string.IsNullOrEmpty(connection?.ItemId)
            ? Task.CompletedTask
            : _metadataProvider.InvalidateAsync(connection.ItemId);
}
