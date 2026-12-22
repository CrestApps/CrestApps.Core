using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Handlers;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.Models;
using Moq;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// Saving or deleting an MCP connection forgets its server's cached listing.
/// </summary>
public sealed class McpConnectionMetadataCacheHandlerTests
{
    /// <summary>
    /// Verifies that a saved connection's cached listing is forgotten, so a changed endpoint is asked again instead of
    /// the old server's listing being offered.
    /// </summary>
    [Fact]
    public async Task SavingAConnection_ForgetsItsCachedListing()
    {
        var metadata = new Mock<IMcpServerMetadataCacheProvider>();
        var handler = new McpConnectionMetadataCacheHandler(metadata.Object);

        await handler.UpdatedAsync(new UpdatedContext<McpConnection>(new McpConnection { ItemId = "conn-1" }), TestContext.Current.CancellationToken);

        metadata.Verify(provider => provider.InvalidateAsync("conn-1"), Times.Once);
    }

    /// <summary>
    /// Verifies that a deleted connection's cached listing is forgotten.
    /// </summary>
    [Fact]
    public async Task DeletingAConnection_ForgetsItsCachedListing()
    {
        var metadata = new Mock<IMcpServerMetadataCacheProvider>();
        var handler = new McpConnectionMetadataCacheHandler(metadata.Object);

        await handler.DeletedAsync(new DeletedContext<McpConnection>(new McpConnection { ItemId = "conn-1" }), TestContext.Current.CancellationToken);

        metadata.Verify(provider => provider.InvalidateAsync("conn-1"), Times.Once);
    }
}
