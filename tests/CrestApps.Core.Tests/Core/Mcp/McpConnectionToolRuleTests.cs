using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// Verifies how a remote tool's own rule is found, and that accepting tools forgets the cached listing.
/// </summary>
public sealed class McpConnectionToolRuleTests
{
    /// <summary>
    /// Verifies that a tool the server renames by case only keeps its own, stricter rule: accepted tools and the registry
    /// match names ignoring case, so the rule must too, or the tool would run under its connection's wider rule.
    /// </summary>
    [Fact]
    public void AToolRenamedByCaseOnly_KeepsItsOwnRule()
    {
        var connection = CreateConnection(new Dictionary<string, AIToolConnectionAccessSettings>
        {
            ["delete_records"] = new() { Kind = AIToolKind.Destructive, Callers = AIToolCallers.Permissions, Permissions = ["ManageRecords"] },
        });

        var subject = connection.CreateToolAccessSubject("Delete_Records");

        Assert.Equal(AIToolKind.Destructive, subject.Kind);
        Assert.Equal(["ManageRecords"], subject.Rule.PermissionNames);
    }

    /// <summary>
    /// Verifies that a rule stored under a tool's exact name wins over one stored under its name in other casing.
    /// </summary>
    [Fact]
    public void ARuleUnderTheExactName_WinsOverOneInOtherCasing()
    {
        var connection = CreateConnection(new Dictionary<string, AIToolConnectionAccessSettings>
        {
            ["LOOKUP"] = new() { Kind = AIToolKind.Destructive, Callers = AIToolCallers.Permissions, Permissions = ["Upper"] },
            ["lookup"] = new() { Kind = AIToolKind.Read, Callers = AIToolCallers.Permissions, Permissions = ["Exact"] },
        });

        Assert.Equal(["Exact"], connection.CreateToolAccessSubject("lookup").Rule.PermissionNames);
        Assert.Equal(["Upper"], connection.CreateToolAccessSubject("Lookup").Rule.PermissionNames);
    }

    /// <summary>
    /// Verifies that accepting or revoking tools forgets the cached listing of the connection's server: the pins are
    /// saved through the catalog, which runs no catalog handlers, and a cached listing of a server the connection no
    /// longer points at must not keep matching them.
    /// </summary>
    [Fact]
    public async Task AcceptingOrRevokingTools_ForgetsTheCachedListing()
    {
        var store = new Mock<ISourceCatalog<McpConnection>>();
        var metadata = new Mock<IMcpServerMetadataCacheProvider>();
        var pinService = new DefaultMcpToolPinService(
            new ServiceCollection().AddSingleton(store.Object).AddSingleton(metadata.Object).BuildServiceProvider(),
            TimeProvider.System,
            NullLogger<DefaultMcpToolPinService>.Instance);
        var connection = new McpConnection { ItemId = "connection-1" };

        await pinService.AcceptToolsAsync(connection, [new McpServerCapability { Name = "lookup" }], TestContext.Current.CancellationToken);
        await pinService.RevokeToolsAsync(connection, ["lookup"], TestContext.Current.CancellationToken);

        metadata.Verify(provider => provider.InvalidateAsync("connection-1"), Times.Exactly(2));
    }

    private static McpConnection CreateConnection(Dictionary<string, AIToolConnectionAccessSettings> tools)
    {
        var connection = new McpConnection { ItemId = "connection-1", DisplayText = "Records" };

        connection.Put(new McpConnectionAccessMetadata
        {
            Kind = AIToolKind.Read,
            Callers = AIToolCallers.SignedInUsers,
            Tools = tools,
        });

        return connection;
    }
}
