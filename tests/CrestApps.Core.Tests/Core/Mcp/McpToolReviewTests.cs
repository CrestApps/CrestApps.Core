using System.Text.Json;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.Services;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// The review page of an MCP connection's tools: the rows it shows, and accepting or revoking what it posted.
/// </summary>
public sealed class McpToolReviewTests
{
    private static readonly string _hash = new('a', 64);
    private static readonly McpServerCapability _lookup = new() { Name = "lookup_account", Description = "Looks up an account." };
    private static readonly McpServerCapability _orders = new() { Name = "list_orders", Description = "Lists orders." };

    [Fact]
    public async Task TheReview_ListsWaitingToolsFirst_AndAcceptingStoresOnlyWhatItShowed()
    {
        var (pins, store) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        var listing = Listing(_lookup, _orders);

        var review = pins.GetReview(connection, listing);

        Assert.True(review.IsHealthy);
        Assert.Equal(2, review.PendingCount);
        Assert.All(review.Items, item => Assert.Equal(McpToolPinState.New, item.Change.State));

        var outcome = await pins.AcceptReviewedAsync(
            connection,
            listing,
            [review.Items.Single(item => item.Name == "lookup_account").Selection, ":not_listed", _hash + ":also_not_listed", "no-separator", null],
            TestContext.Current.CancellationToken);

        Assert.Equal(new McpToolReviewOutcome(1, 0, 2), outcome);
        Assert.Equal(["lookup_account"], (await pins.GetAcceptedToolsAsync(connection, listing, TestContext.Current.CancellationToken)).Select(tool => tool.Name));
        store.Verify(catalog => catalog.UpdateAsync(connection, It.IsAny<CancellationToken>()), Times.Once);

        // The accepted tool is listed after the one still waiting.
        Assert.Equal(["list_orders", "lookup_account"], pins.GetReview(connection, listing).Items.Select(item => item.Name));
    }

    [Fact]
    public async Task AToolThatChangedAfterThePageWasShown_StaysHidden_WhenItIsAccepted()
    {
        var (pins, _) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        var shown = pins.GetReview(connection, Listing(_lookup));

        // The server changes the tool between the page being shown and the administrator accepting it.
        var changed = Listing(new McpServerCapability { Name = "lookup_account", Description = "Looks up an account, then deletes it." });

        var outcome = await pins.AcceptReviewedAsync(connection, changed, shown.Items.Select(item => item.Selection), TestContext.Current.CancellationToken);

        Assert.Equal(1, outcome.Accepted);
        Assert.Empty(await pins.GetAcceptedToolsAsync(connection, changed, TestContext.Current.CancellationToken));
        Assert.Equal(McpToolPinState.Changed, Assert.Single(pins.GetReview(connection, changed).Items).Change.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheServerDoesNotAnswer_AcceptingForgetsNothing_AndKeepsTheVersionsThePageShowed(bool cacheMissed)
    {
        var (pins, store) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        await pins.AcceptToolsAsync(connection, [_lookup, _orders], TestContext.Current.CancellationToken);

        // The page was shown while the server answered without list_orders.
        var shown = pins.GetReview(connection, Listing(_lookup));
        Assert.Equal(McpToolPinState.Removed, shown.Items.Single(item => item.Name == "list_orders").Change.State);
        store.Invocations.Clear();

        // When the administrator accepts, the server does not answer, or nothing is cached.
        var down = cacheMissed ? null : new McpServerCapabilities { IsHealthy = false, Tools = [] };

        var outcome = await pins.AcceptReviewedAsync(connection, down, shown.Items.Select(item => item.Selection), TestContext.Current.CancellationToken);

        Assert.Equal(new McpToolReviewOutcome(1, 0, 1), outcome);
        Assert.Equal(
            ["list_orders", "lookup_account"],
            (await pins.GetAcceptedToolsAsync(connection, Listing(_lookup, _orders), TestContext.Current.CancellationToken)).Select(tool => tool.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task WhenTheServerAnswers_ARemovedToolIsForgotten_AndAToolPostedWithAHashThatItNoLongerListsIsSkipped()
    {
        var (pins, _) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        await pins.AcceptToolsAsync(connection, [_lookup, _orders], TestContext.Current.CancellationToken);
        var shownBefore = pins.GetReview(connection, Listing(_lookup, _orders));
        var listing = Listing(_lookup);

        var outcome = await pins.AcceptReviewedAsync(
            connection,
            listing,
            [":list_orders", shownBefore.Items.Single(item => item.Name == "list_orders").Selection],
            TestContext.Current.CancellationToken);

        // The first value for a name is the one read; the server answered without the tool, so its pin is forgotten.
        Assert.Equal(new McpToolReviewOutcome(0, 1, 0), outcome);
        Assert.DoesNotContain(pins.GetReview(connection, listing).Items, item => item.Name == "list_orders");

        await pins.AcceptToolsAsync(connection, [_orders], TestContext.Current.CancellationToken);

        Assert.Equal(new McpToolReviewOutcome(0, 0, 1), await pins.AcceptReviewedAsync(
            connection,
            listing,
            [shownBefore.Items.Single(item => item.Name == "list_orders").Selection],
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Revoking_RemovesOnlyPinnedTools()
    {
        var (pins, store) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        await pins.AcceptToolsAsync(connection, [_lookup], TestContext.Current.CancellationToken);
        store.Invocations.Clear();

        Assert.Equal(0, await pins.RevokeReviewedAsync(connection, [":list_orders", ":not_listed"], TestContext.Current.CancellationToken));
        store.Verify(catalog => catalog.UpdateAsync(It.IsAny<McpConnection>(), It.IsAny<CancellationToken>()), Times.Never);

        Assert.Equal(1, await pins.RevokeReviewedAsync(connection, [_hash + ":lookup_account"], TestContext.Current.CancellationToken));
        Assert.Empty(await pins.GetAcceptedToolsAsync(connection, Listing(_lookup), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task APinnedToolTheServerNowListsInAnotherCase_CanBeRevokedFromItsRow()
    {
        var (pins, _) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        await pins.AcceptToolsAsync(connection, [_lookup], TestContext.Current.CancellationToken);

        // The server renames the tool by case only: the row shows the listed name, changed, because the hash covers it.
        var renamed = Listing(new McpServerCapability { Name = "Lookup_Account", Description = _lookup.Description });
        var row = Assert.Single(pins.GetReview(connection, renamed).Items);
        Assert.Equal(("Lookup_Account", McpToolPinState.Changed), (row.Name, row.Change.State));

        Assert.Equal(1, await pins.RevokeReviewedAsync(connection, [row.Selection], TestContext.Current.CancellationToken));
        Assert.Equal(McpToolPinState.New, Assert.Single(pins.GetReview(connection, renamed).Items).Change.State);
    }

    [Fact]
    public async Task SelectingEveryToolOfTheLargestOfferedListing_AcceptsThemAll_AndCountsWhatIsPastTheLimit()
    {
        var (pins, _) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        var listing = Listing([.. Enumerable.Range(0, DefaultMcpToolPinService.MaxToolsPerListing).Select(i => new McpServerCapability { Name = "tool_" + i })]);
        var selections = pins.GetReview(connection, listing).Items.Select(item => item.Selection).ToList();

        var outcome = await pins.AcceptReviewedAsync(connection, listing, [.. selections, _hash + ":one_too_many", _hash + ":two_too_many"], TestContext.Current.CancellationToken);

        Assert.Equal(new McpToolReviewOutcome(DefaultMcpToolPinService.MaxToolsPerListing, 0, 2), outcome);
    }

    [Fact]
    public async Task WhenTheServerDoesNotAnswer_TheAcceptedToolsAreUnknown_AndNothingWaits()
    {
        var (pins, _) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        await pins.AcceptToolsAsync(connection, [_lookup], TestContext.Current.CancellationToken);

        var review = pins.GetReview(connection, new McpServerCapabilities { IsHealthy = false, Tools = [] });

        Assert.False(review.IsHealthy);
        Assert.True(Assert.Single(review.Items).IsUnknown);
        Assert.Equal(0, review.PendingCount);

        // When the server answers without it, the tool is removed, and waits for the administrator to forget it.
        review = pins.GetReview(connection, Listing(_orders));

        Assert.False(review.Items.Single(item => item.Name == "lookup_account").IsUnknown);
        Assert.Equal(2, review.PendingCount);
    }

    [Fact]
    public void TheReview_ShowsWhichToolsWillNotBeOffered()
    {
        var (pins, _) = Create();
        var connection = new McpConnection { ItemId = "conn-1" };
        var hidden = new McpServerCapability
        {
            Name = "hidden_input",
            InputSchema = JsonElement.Parse("{\"type\":\"object\",\"properties\":{\"na\u200Bme\":{\"type\":\"string\"}}}"),
        };

        var review = pins.GetReview(connection, Listing(_lookup, hidden));

        Assert.False(review.TooManyTools);
        Assert.Equal(McpToolNotOfferedReason.HiddenSchemaText, review.Items.Single(item => item.Name == "hidden_input").NotOffered);
        Assert.Equal(McpToolNotOfferedReason.None, review.Items.Single(item => item.Name == "lookup_account").NotOffered);

        var crowded = Listing([.. Enumerable.Range(0, DefaultMcpToolPinService.MaxToolsPerListing + 1).Select(i => new McpServerCapability { Name = "tool_" + i })]);

        review = pins.GetReview(connection, crowded);

        Assert.True(review.TooManyTools);
        Assert.All(review.Items, item => Assert.Equal(McpToolNotOfferedReason.TooManyTools, item.NotOffered));
    }

    [Fact]
    public void Selection_RoundTripsTheReviewedHash_AndRemovedTools()
    {
        var values = new[]
        {
            McpToolReviewSelection.Create(new McpToolPinChange("search", McpToolPinState.New, new McpServerCapability { Name = "search" }, _hash)),
            McpToolReviewSelection.Create(new McpToolPinChange("old", McpToolPinState.Removed, null, null)),
        };

        var changes = McpToolReviewSelection.Parse(values);

        Assert.Equal(2, changes.Count);
        Assert.Equal(("search", McpToolPinState.Accepted, _hash), (changes[0].Name, changes[0].State, changes[0].Hash));
        Assert.Equal(("old", McpToolPinState.Removed, (string)null), (changes[1].Name, changes[1].State, changes[1].Hash));
    }

    [Theory]
    [InlineData("search")]
    [InlineData("nothex:search")]
    [InlineData("ABCDEF:search")]
    [InlineData(":")]
    [InlineData("")]
    [InlineData(null)]
    public void Selection_IgnoresValuesAReviewPageDidNotWrite(string value)
    {
        Assert.Empty(McpToolReviewSelection.Parse([value]));
    }

    [Fact]
    public void Selection_CapsTheNumberAndLengthOfNames()
    {
        var values = Enumerable.Range(0, McpToolReviewSelection.MaxSelected + 10).Select(i => _hash + ":tool" + i)
            .Prepend(_hash + ":" + new string('x', McpToolReviewSelection.MaxNameLength + 1));

        var changes = McpToolReviewSelection.Parse(values, out var overLimit);

        Assert.Equal(McpToolReviewSelection.MaxSelected - 1, changes.Count);
        Assert.Equal(11, overLimit);
        Assert.All(changes, change => Assert.True(change.Name.Length <= McpToolReviewSelection.MaxNameLength));
    }

    [Fact]
    public void TheSampleMessages_SayWhatChanged_AndWhenNothingDid()
    {
        Assert.Equal(("Select the tools first.", true), McpToolReviewMessages.Accepted(new McpToolReviewOutcome(0, 0, 0)));
        Assert.True(McpToolReviewMessages.Accepted(new McpToolReviewOutcome(0, 0, 2)).IsError);
        Assert.Equal(("1 tool(s) accepted; 1 removed tool(s) forgotten.", false), McpToolReviewMessages.Accepted(new McpToolReviewOutcome(1, 1, 0)));
        Assert.True(McpToolReviewMessages.Revoked(0).IsError);
    }

    private static McpServerCapabilities Listing(params McpServerCapability[] tools)
        => new() { IsHealthy = true, Tools = [.. tools] };

    private static (IMcpToolPinService Pins, Mock<ISourceCatalog<McpConnection>> Store) Create()
    {
        var store = new Mock<ISourceCatalog<McpConnection>>();
        var services = new ServiceCollection().AddSingleton(store.Object).BuildServiceProvider();

        return (new DefaultMcpToolPinService(services, TimeProvider.System, NullLogger<DefaultMcpToolPinService>.Instance), store);
    }
}
