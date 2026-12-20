using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.Services;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Framework.Mvc;

public sealed class McpToolReviewTests
{
    private static readonly McpServerCapability _lookup = new() { Name = "lookup_account", Description = "Looks up an account." };
    private static readonly McpServerCapability _orders = new() { Name = "list_orders", Description = "Lists orders." };

    [Fact]
    public async Task TheSampleReviewPage_ListsWaitingToolsFirst_AndAcceptsOnlyWhatItShowed()
    {
        var (metadata, pins, store) = Create(_lookup, _orders);
        var connection = new McpConnection { ItemId = "conn-1" };

        var changes = await McpToolReview.GetChangesAsync(metadata.Object, pins, connection);

        Assert.All(changes, change => Assert.Equal(McpToolPinState.New, change.State));
        metadata.Verify(provider => provider.InvalidateAsync("conn-1"), Times.Once);

        var accepted = await McpToolReview.AcceptAsync(
            metadata.Object,
            pins,
            connection,
            [McpToolReview.ToSelection(changes.Single(change => change.Name == "lookup_account")), "|not_listed", "no-separator", null],
            TestContext.Current.CancellationToken);

        Assert.Equal(1, accepted);
        Assert.Equal(["lookup_account"], (await pins.GetAcceptedToolsAsync(connection, await metadata.Object.GetCapabilitiesAsync(connection), TestContext.Current.CancellationToken)).Select(tool => tool.Name));
        store.Verify(catalog => catalog.UpdateAsync(connection, It.IsAny<CancellationToken>()), Times.Once);

        // The accepted tool is listed after the one still waiting.
        changes = await McpToolReview.GetChangesAsync(metadata.Object, pins, connection);

        Assert.Equal(["list_orders", "lookup_account"], changes.Select(change => change.Name));
    }

    [Fact]
    public async Task AToolThatChangedAfterThePageWasShown_StaysHidden_WhenItIsAccepted()
    {
        var (metadata, pins, _) = Create(_lookup);
        var connection = new McpConnection { ItemId = "conn-1" };
        var shown = await McpToolReview.GetChangesAsync(metadata.Object, pins, connection);

        // The server changes the tool between the page being shown and the administrator accepting it.
        var changed = new McpServerCapability { Name = "lookup_account", Description = "Looks up an account, then deletes it." };
        metadata.Setup(provider => provider.GetCapabilitiesAsync(connection))
            .ReturnsAsync(new McpServerCapabilities { IsHealthy = true, Tools = [changed] });

        await McpToolReview.AcceptAsync(metadata.Object, pins, connection, shown.Select(McpToolReview.ToSelection), TestContext.Current.CancellationToken);

        Assert.Empty(await pins.GetAcceptedToolsAsync(connection, await metadata.Object.GetCapabilitiesAsync(connection), TestContext.Current.CancellationToken));
        Assert.Equal(McpToolPinState.Changed, Assert.Single(pins.GetChanges(connection, await metadata.Object.GetCapabilitiesAsync(connection))).State);
    }

    [Fact]
    public async Task Revoking_RemovesOnlyPinnedTools_WhateverTheCaseOfThePostedName()
    {
        var (metadata, pins, store) = Create(_lookup, _orders);
        var connection = new McpConnection { ItemId = "conn-1" };
        await pins.AcceptToolsAsync(connection, [_lookup], TestContext.Current.CancellationToken);
        store.Invocations.Clear();

        Assert.Equal(0, await McpToolReview.RevokeAsync(pins, connection, ["|list_orders"], TestContext.Current.CancellationToken));
        store.Verify(catalog => catalog.UpdateAsync(It.IsAny<McpConnection>(), It.IsAny<CancellationToken>()), Times.Never);

        Assert.Equal(1, await McpToolReview.RevokeAsync(pins, connection, ["x|LOOKUP_ACCOUNT"], TestContext.Current.CancellationToken));
        Assert.Empty(await pins.GetAcceptedToolsAsync(connection, await metadata.Object.GetCapabilitiesAsync(connection), TestContext.Current.CancellationToken));
    }

    private static (Mock<IMcpServerMetadataCacheProvider> Metadata, IMcpToolPinService Pins, Mock<ISourceCatalog<McpConnection>> Store) Create(params McpServerCapability[] tools)
    {
        var metadata = new Mock<IMcpServerMetadataCacheProvider>();
        metadata.Setup(provider => provider.GetCapabilitiesAsync(It.IsAny<McpConnection>()))
            .ReturnsAsync(new McpServerCapabilities { IsHealthy = true, Tools = [.. tools] });

        var store = new Mock<ISourceCatalog<McpConnection>>();
        var services = new ServiceCollection().AddSingleton(store.Object).BuildServiceProvider();

        return (metadata, new DefaultMcpToolPinService(services, TimeProvider.System, NullLogger<DefaultMcpToolPinService>.Instance), store);
    }
}
