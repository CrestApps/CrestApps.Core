using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Chat.Handlers;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Services;
using CrestApps.Core.Templates.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CrestApps.Core.Tests.Core.Chat;

/// <summary>
/// Keeps the MCP and A2A connections a chat interaction selects to connections that exist and that the host's filters
/// accept, both when the settings are saved and when a completion context is built.
/// </summary>
public sealed class ChatInteractionConnectionSelectionTests
{
    [Fact]
    public async Task FilterConnectionIds_WithoutAFilterForTheKind_KeepsNone()
    {
        IAIConnectionSelectionFilter[] filters = [new FixedFilter(AIConnectionSelectionTypes.A2A, "a")];

        var kept = await filters.FilterConnectionIdsAsync(
            AIConnectionSelectionTypes.Mcp,
            ["a", "b"],
            TestContext.Current.CancellationToken);

        Assert.Empty(kept);
    }

    [Fact]
    public async Task FilterConnectionIds_RunsEveryFilterOfTheKind_AndKeepsTheSelectedOrder()
    {
        IAIConnectionSelectionFilter[] filters =
        [
            new FixedFilter(AIConnectionSelectionTypes.Mcp, "c", "b", "a"),
            new FixedFilter(AIConnectionSelectionTypes.Mcp, "a", "c"),
            new FixedFilter(AIConnectionSelectionTypes.A2A, "b"),
        ];

        var kept = await filters.FilterConnectionIdsAsync(
            AIConnectionSelectionTypes.Mcp,
            ["c", "b", "", "a", "c", "made-up"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["c", "a"], kept);
    }

    [Fact]
    public async Task FilterConnectionIds_WithoutASelection_ReturnsNull()
    {
        IAIConnectionSelectionFilter[] filters = [new FixedFilter(AIConnectionSelectionTypes.Mcp, "a")];

        Assert.Null(await filters.FilterConnectionIdsAsync(
            AIConnectionSelectionTypes.Mcp,
            null,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task McpFilter_KeepsOnlyConnectionsThatExist()
    {
        var store = new Mock<ISourceCatalog<McpConnection>>();
        store
            .Setup(catalog => catalog.GetAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new McpConnection { ItemId = "existing" }]);

        var services = new ServiceCollection()
            .AddSingleton(store.Object)
            .BuildServiceProvider();

        var kept = await new McpConnectionSelectionFilter(services).FilterAsync(
            ["existing", "made-up"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["existing"], kept);
    }

    [Fact]
    public async Task A2AFilter_KeepsOnlyConnectionsThatExist()
    {
        var store = new Mock<ICatalog<A2AConnection>>();
        store
            .Setup(catalog => catalog.GetAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new A2AConnection { ItemId = "existing" }]);

        var services = new ServiceCollection()
            .AddSingleton(store.Object)
            .BuildServiceProvider();

        var kept = await new A2AConnectionSelectionFilter(services).FilterAsync(
            ["existing", "made-up"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["existing"], kept);
    }

    [Fact]
    public async Task Filters_WithoutAStore_KeepNone()
    {
        var services = new ServiceCollection().BuildServiceProvider();

        Assert.Empty(await new McpConnectionSelectionFilter(services).FilterAsync(
            ["a"],
            TestContext.Current.CancellationToken));
        Assert.Empty(await new A2AConnectionSelectionFilter(services).FilterAsync(
            ["a"],
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CompletionContext_LeavesOutStoredConnectionsTheFiltersRefuse()
    {
        var handler = new ChatInteractionCompletionContextBuilderHandler(
            Mock.Of<ITemplateService>(),
            [
                new FixedFilter(AIConnectionSelectionTypes.Mcp, "mcp-kept"),
                new FixedFilter(AIConnectionSelectionTypes.A2A, "a2a-kept"),
            ]);
        var interaction = new ChatInteraction
        {
            ItemId = "interaction-1",
            McpConnectionIds = ["mcp-kept", "mcp-deleted"],
            A2AConnectionIds = ["a2a-deleted", "a2a-kept"],
        };
        var completionContext = new AICompletionContext();

        await handler.BuildingAsync(new AICompletionContextBuildingContext(interaction, completionContext));

        Assert.Equal(["mcp-kept"], completionContext.McpConnectionIds);
        Assert.Equal(["a2a-kept"], completionContext.A2AConnectionIds);
    }

    private sealed class FixedFilter : IAIConnectionSelectionFilter
    {
        private readonly HashSet<string> _allowed;

        public FixedFilter(string connectionType, params string[] allowed)
        {
            ConnectionType = connectionType;
            _allowed = new HashSet<string>(allowed, StringComparer.Ordinal);
        }

        public string ConnectionType { get; }

        public ValueTask<IReadOnlyCollection<string>> FilterAsync(
            IReadOnlyCollection<string> connectionIds,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IReadOnlyCollection<string>>(
                connectionIds.Where(_allowed.Contains).ToArray());
        }
    }
}
