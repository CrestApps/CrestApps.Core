using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Chat.Handlers;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using CrestApps.Core.Templates.Services;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CrestApps.Core.Tests.Core.Chat;

/// <summary>
/// Keeps the MCP and A2A connections a chat interaction selects to connections that exist, that the caller may use and
/// that the host's filters accept, both when the settings are saved and when a completion context is built.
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
    public async Task McpFilter_KeepsOnlyConnectionsThatExistAndTheCallerMayUse()
    {
        // A signed-in user who holds no permission posts the ids of every connection, and one made up.
        using var services = BuildServices(
            withGate: true,
            mcpConnections:
            [
                McpConnectionFor("open", new McpConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read }),
                McpConnectionFor("guarded", null),
                McpConnectionFor("admins-only", new McpConnectionAccessMetadata { Callers = AIToolCallers.Permissions, Permissions = ["ManageEverything"] }),
            ]);
        using var scope = services.CreateScope();

        var kept = await new McpConnectionSelectionFilter(scope.ServiceProvider).FilterAsync(
            ["guarded", "open", "made-up", "admins-only"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["open"], kept);
    }

    [Fact]
    public async Task McpFilter_KeepsAConnectionWhoseToolOverrideTheCallerIsOffered()
    {
        // The connection needs its default permission, but one of its tools is open to every signed-in user: the
        // connection is kept, and the tool registry then offers that caller that tool alone.
        var metadata = new McpConnectionAccessMetadata
        {
            Tools = new Dictionary<string, AIToolConnectionAccessSettings>(StringComparer.Ordinal)
            {
                ["lookup_order"] = new() { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read },
            },
        };

        using var services = BuildServices(withGate: true, mcpConnections: [McpConnectionFor("one-tool-open", metadata)]);
        using var scope = services.CreateScope();

        var kept = await new McpConnectionSelectionFilter(scope.ServiceProvider).FilterAsync(
            ["one-tool-open"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["one-tool-open"], kept);
    }

    [Fact]
    public async Task A2AFilter_KeepsOnlyConnectionsThatExistAndTheCallerMayUse()
    {
        using var services = BuildServices(
            withGate: true,
            a2aConnections:
            [
                A2AConnectionFor("open", new A2AConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read }),
                A2AConnectionFor("guarded", null),
            ]);
        using var scope = services.CreateScope();

        var kept = await new A2AConnectionSelectionFilter(scope.ServiceProvider).FilterAsync(
            ["guarded", "open", "made-up"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["open"], kept);
    }

    [Fact]
    public async Task Filters_WithoutAGate_KeepNone()
    {
        using var services = BuildServices(
            withGate: false,
            mcpConnections: [McpConnectionFor("open", new McpConnectionAccessMetadata { Callers = AIToolCallers.Anyone, Kind = AIToolKind.Read })],
            a2aConnections: [A2AConnectionFor("open", new A2AConnectionAccessMetadata { Callers = AIToolCallers.Anyone, Kind = AIToolKind.Read })]);
        using var scope = services.CreateScope();

        Assert.Empty(await new McpConnectionSelectionFilter(scope.ServiceProvider).FilterAsync(
            ["open"],
            TestContext.Current.CancellationToken));
        Assert.Empty(await new A2AConnectionSelectionFilter(scope.ServiceProvider).FilterAsync(
            ["open"],
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Filters_WithoutAStore_KeepNone()
    {
        using var services = BuildServices(withGate: true);
        using var scope = services.CreateScope();

        Assert.Empty(await new McpConnectionSelectionFilter(scope.ServiceProvider).FilterAsync(
            ["a"],
            TestContext.Current.CancellationToken));
        Assert.Empty(await new A2AConnectionSelectionFilter(scope.ServiceProvider).FilterAsync(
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

    [Fact]
    public async Task CompletionContext_WithTheRealFilters_LeavesOutStoredConnectionsTheCallerMayNotUse()
    {
        // The interaction was saved with connections this caller may not use (selected by someone with more access, or
        // posted by a crafted request): they never reach the tool registry, which would ask their servers for tools.
        using var services = BuildServices(
            withGate: true,
            mcpConnections:
            [
                McpConnectionFor("mcp-open", new McpConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read }),
                McpConnectionFor("mcp-guarded", null),
            ],
            a2aConnections:
            [
                A2AConnectionFor("a2a-open", new A2AConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read }),
                A2AConnectionFor("a2a-guarded", null),
            ]);
        using var scope = services.CreateScope();

        var handler = new ChatInteractionCompletionContextBuilderHandler(
            Mock.Of<ITemplateService>(),
            [
                new McpConnectionSelectionFilter(scope.ServiceProvider),
                new A2AConnectionSelectionFilter(scope.ServiceProvider),
            ]);
        var interaction = new ChatInteraction
        {
            ItemId = "interaction-2",
            McpConnectionIds = ["mcp-guarded", "mcp-open"],
            A2AConnectionIds = ["a2a-open", "a2a-guarded"],
        };
        var completionContext = new AICompletionContext();

        await handler.BuildingAsync(new AICompletionContextBuildingContext(interaction, completionContext));

        Assert.Equal(["mcp-open"], completionContext.McpConnectionIds);
        Assert.Equal(["a2a-open"], completionContext.A2AConnectionIds);
    }

    /// <summary>
    /// Creates the services of a request by a signed-in user who holds no permission: the access gate when
    /// <paramref name="withGate"/>, and connection stores that return the stored connections of the ids asked for.
    /// </summary>
    private static ServiceProvider BuildServices(
        bool withGate,
        McpConnection[] mcpConnections = null,
        A2AConnection[] a2aConnections = null)
    {
        var services = new ServiceCollection();

        services.AddTestCaller(signedIn: true);

        if (withGate)
        {
            services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        }

        if (mcpConnections is not null)
        {
            var store = new Mock<ISourceCatalog<McpConnection>>();
            store
                .Setup(catalog => catalog.GetAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<string> ids, CancellationToken _) => new ValueTask<IReadOnlyCollection<McpConnection>>(
                    mcpConnections.Where(connection => ids.Contains(connection.ItemId)).ToArray()));

            services.AddSingleton(store.Object);
        }

        if (a2aConnections is not null)
        {
            var store = new Mock<ICatalog<A2AConnection>>();
            store
                .Setup(catalog => catalog.GetAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<string> ids, CancellationToken _) => new ValueTask<IReadOnlyCollection<A2AConnection>>(
                    a2aConnections.Where(connection => ids.Contains(connection.ItemId)).ToArray()));

            services.AddSingleton(store.Object);
        }

        return services.BuildServiceProvider();
    }

    private static McpConnection McpConnectionFor(string id, McpConnectionAccessMetadata access)
    {
        var connection = new McpConnection { ItemId = id, DisplayText = id };

        if (access is not null)
        {
            connection.Put(access);
        }

        return connection;
    }

    private static A2AConnection A2AConnectionFor(string id, A2AConnectionAccessMetadata access)
    {
        var connection = new A2AConnection { ItemId = id, DisplayText = id };

        if (access is not null)
        {
            connection.Put(access);
        }

        return connection;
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
