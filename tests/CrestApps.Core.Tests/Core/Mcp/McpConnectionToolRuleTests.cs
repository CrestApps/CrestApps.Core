using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Handlers;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Models;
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

    /// <summary>
    /// Verifies that when no rule is saved under a tool's exact name, the strictest of the rules saved under its name in
    /// other casings is the one that applies, whatever order they were saved in.
    /// </summary>
    [Fact]
    public void WithoutARuleUnderTheExactName_TheStrictestRuleInOtherCasingApplies()
    {
        // Arrange
        // The loosest rule sorts first in ordinal order ("LOOKUP" before "LookUp" before "lookup"), so taking the first
        // casing would let anyone in.
        var connection = CreateConnection(new Dictionary<string, AIToolConnectionAccessSettings>
        {
            ["LOOKUP"] = new() { Kind = AIToolKind.Read, Callers = AIToolCallers.Anyone },
            ["lookup"] = new() { Kind = AIToolKind.Destructive, Callers = AIToolCallers.Permissions, Permissions = ["Strict"] },
            ["LookUp"] = new() { Kind = AIToolKind.Read, Callers = AIToolCallers.SignedInUsers },
        });

        // Act
        var subject = connection.CreateToolAccessSubject("Lookup");

        // Assert
        Assert.Equal(["Strict"], subject.Rule.PermissionNames);
    }

    /// <summary>
    /// Verifies that a rule left on Default ranks as the connection's own callers, not as the strictest: on a connection
    /// open to anyone, a Default rule lets anyone in, so a rule for signed-in users in another casing is the stricter.
    /// </summary>
    [Fact]
    public void ARuleLeftOnDefault_RanksAsTheConnectionsCallers()
    {
        // Arrange
        var connection = new McpConnection { ItemId = "connection-1", DisplayText = "Records" };
        connection.Put(new McpConnectionAccessMetadata
        {
            Kind = AIToolKind.Read,
            Callers = AIToolCallers.Anyone,
            Tools = new Dictionary<string, AIToolConnectionAccessSettings>
            {
                ["LOOKUP"] = new() { Callers = AIToolCallers.Default, Kind = AIToolKind.Read },
                ["lookup"] = new() { Callers = AIToolCallers.SignedInUsers },
            },
        });

        // Act
        var subject = connection.CreateToolAccessSubject("Lookup");

        // Assert
        Assert.False(subject.Rule.IsAnonymousSafe);
        Assert.True(subject.Rule.RequiresSignedInUser);
    }

    [Fact]
    public async Task RulesSavedUnderNamesThatDifferOnlyByCase_AreRefused()
    {
        // Arrange
        var connection = CreateConnection(new Dictionary<string, AIToolConnectionAccessSettings>
        {
            ["lookup"] = new() { Kind = AIToolKind.Read, Callers = AIToolCallers.Anyone },
            ["LOOKUP"] = new() { Kind = AIToolKind.Destructive, Callers = AIToolCallers.Permissions, Permissions = ["Strict"] },
            ["other"] = new() { Kind = AIToolKind.Read, Callers = AIToolCallers.SignedInUsers },
        });
        var handler = new McpConnectionAccessCatalogHandler(new PassThroughLocalizer<McpConnectionAccessCatalogHandler>());
        var context = new ValidatingContext<McpConnection>(connection);

        // Act
        await handler.ValidatingAsync(context, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(context.Result.Succeeded);
        Assert.Contains(context.Result.Errors, error => error.ErrorMessage.Contains("differ only by case", StringComparison.Ordinal));
    }

    /// <summary>
    /// Verifies that accepting a tool and revoking one each write a change record naming the tool, the connection and the
    /// person who did it, and that the pins remember who accepted them.
    /// </summary>
    [Fact]
    public async Task AcceptingAndRevokingTools_IsRecordedWithWhoDidIt()
    {
        // Arrange
        var changes = new RecordingChangeSink();
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "admin"), new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "admin-id")], "test"));
        var pinService = new DefaultMcpToolPinService(
            new ServiceCollection()
                .AddSingleton(new Mock<ISourceCatalog<McpConnection>>().Object)
                .AddSingleton(new Mock<IMcpServerMetadataCacheProvider>().Object)
                .AddSingleton<IAIToolAccessChangeSink>(changes)
                .AddSingleton(CrestApps.Core.Tests.Tooling.TestAccessSubjects.Caller(user))
                .BuildServiceProvider(),
            TimeProvider.System,
            NullLogger<DefaultMcpToolPinService>.Instance);
        var connection = new McpConnection { ItemId = "connection-1" };

        // Act
        await pinService.AcceptToolsAsync(connection, [new McpServerCapability { Name = "lookup" }], TestContext.Current.CancellationToken);
        await pinService.RevokeToolsAsync(connection, ["lookup"], TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(
            [(AIToolAccessChangeTypes.Accepted, true), (AIToolAccessChangeTypes.Revoked, false)],
            changes.Records.Select(record => (record.Change, record.Loosened)));
        Assert.All(changes.Records, record =>
        {
            Assert.Equal(AIToolAccessChangeTypes.McpToolPin, record.ResourceType);
            Assert.Equal("connection-1", record.ResourceId);
            Assert.Equal("lookup", record.ResourceName);
            Assert.Equal("admin", record.ChangedBy);
            Assert.Equal("admin-id", record.ChangedById);
        });
        Assert.True(connection.TryGet<McpConnectionToolPins>(out var pins));
        Assert.Equal("admin", pins.AcceptedBy);
        Assert.Equal("admin-id", pins.AcceptedById);
    }

    private sealed class RecordingChangeSink : IAIToolAccessChangeSink
    {
        public List<AIToolAccessChangeRecord> Records { get; } = [];

        public Task RecordAsync(AIToolAccessChangeRecord record, CancellationToken cancellationToken = default)
        {
            Records.Add(record);

            return Task.CompletedTask;
        }
    }

    private sealed class PassThroughLocalizer<T> : Microsoft.Extensions.Localization.IStringLocalizer<T>
    {
        public Microsoft.Extensions.Localization.LocalizedString this[string name] => new(name, name);

        public Microsoft.Extensions.Localization.LocalizedString this[string name, params object[] arguments] => new(name, string.Format(System.Globalization.CultureInfo.InvariantCulture, name, arguments));

        public IEnumerable<Microsoft.Extensions.Localization.LocalizedString> GetAllStrings(bool includeParentCultures) => [];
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
