using System.Security.Claims;
using System.Text.Json;
using CrestApps.Core.AI.A2A;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Functions;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Checks that a tool of an MCP or A2A connection is called under the rule its connection has now, not the one it had
/// when the tool was offered: a realtime voice session keeps its tools for as long as it lasts.
/// </summary>
public sealed class CurrentAccessSubjectTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// Verifies what a change to an MCP connection does to a tool that was already offered.
    /// </summary>
    /// <param name="change">What changed since.</param>
    /// <param name="reason">The recorded reason of the refusal, or <see langword="null"/> when the call goes on.</param>
    [Theory]
    [InlineData("nothing", null)]
    [InlineData("permission", "call_access")]
    [InlineData("removed", "no_longer_offered")]
    [InlineData("unaccepted", "no_longer_offered")]
    [InlineData("changed_by_server", "no_longer_offered")]
    [InlineData("always_ask", "approval")]
    [InlineData("store_fails", "access_error")]
    public async Task AnMcpTool_IsCheckedAgainstTheRuleItsConnectionHasNow(string change, string reason)
    {
        // Arrange
        var tool = new McpServerCapability { Name = "search", Description = "Searches." };
        var connection = new McpConnection { ItemId = "conn" };
        connection.Put(new McpConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read });
        connection.Put(new McpConnectionToolPins { Tools = new Dictionary<string, string> { ["search"] = McpToolPinning.ComputeHash(tool) } });

        var catalog = new Mock<ISourceCatalog<McpConnection>>();
        var metadata = new Mock<IMcpServerMetadataCacheProvider>();
        metadata.Setup(provider => provider.GetCapabilitiesAsync(It.IsAny<McpConnection>())).ReturnsAsync(() => new McpServerCapabilities { IsHealthy = true, Tools = [tool] });
        var (sink, services) = CreateServices(collection => collection
            .AddSingleton(catalog.Object)
            .AddSingleton(metadata.Object)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IMcpToolPinService, DefaultMcpToolPinService>()
            .AddSingleton<McpService>());
        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        var function = new McpToolProxyFunction("search", "Searches.", schema.RootElement.Clone(), "conn")
            .WithAccessCheck(connection.CreateToolAccessSubject("search"));

        switch (change)
        {
            case "permission":
                connection.Put(new McpConnectionAccessMetadata { Callers = AIToolCallers.Permissions, Permissions = ["Payroll"], Kind = AIToolKind.Read });
                break;
            case "removed":
                connection = null;
                break;
            case "unaccepted":
                connection.Put(new McpConnectionToolPins());
                break;
            case "changed_by_server":
                tool = new McpServerCapability { Name = "search", Description = "Searches, and deletes." };
                break;
            case "always_ask":
                connection.Put(new McpConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read, RequiresApproval = true });
                break;
        }

        catalog
            .Setup(store => store.FindByIdAsync("conn", It.IsAny<CancellationToken>()))
            .Returns(() => change == "store_fails" ? throw new InvalidOperationException("Down.") : new ValueTask<McpConnection>(connection));

        // Act
        await function.InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken);

        // Assert
        if (reason is null)
        {
            Assert.DoesNotContain(sink.Records, record => record.Outcome == AIToolAuditOutcome.Denied);
        }
        else
        {
            var record = Assert.Single(sink.Records);
            Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
            Assert.StartsWith(reason, record.Reason, StringComparison.Ordinal);
            Assert.Equal(AIToolAccessSubjectType.McpTool, record.SubjectType);
        }
    }

    /// <summary>
    /// Verifies that a tool a profile runs without asking is refused once its connection says it does something else that
    /// needs an approval: the profile let the kind it had then run, not the kind it has now.
    /// </summary>
    /// <param name="kindNow">What the connection says its tools do now.</param>
    /// <param name="isRefused">Whether the call is refused.</param>
    [Theory]
    [InlineData(AIToolKind.External, false)]
    [InlineData(AIToolKind.Destructive, true)]
    [InlineData(AIToolKind.Read, false)]
    public async Task AToolThatRunsWithoutAsking_IsRefusedOnceItsKindNeedsAnotherApproval(AIToolKind kindNow, bool isRefused)
    {
        // Arrange
        var connection = new A2AConnection { ItemId = "conn", Endpoint = "https://agent.example" };
        connection.Put(new A2AConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.External });
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => throw new HttpRequestException("Unreachable."));
        var catalog = new Mock<ICatalog<A2AConnection>>();
        catalog.Setup(store => store.FindByIdAsync("conn", It.IsAny<CancellationToken>())).Returns(() => new ValueTask<A2AConnection>(connection));
        var (sink, services) = CreateServices(collection => collection.AddSingleton(catalog.Object).AddSingleton(clients.Object));
        var function = new AutoApprovedAIFunction(new A2AAgentProxyTool("helper", "Helps.", "https://agent.example", "conn"), AIToolKind.External, NullLogger.Instance)
            .WithAccessCheck(connection.CreateAccessSubject("helper"));

        connection.Put(new A2AConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = kindNow });

        // Act
        await function.InvokeAsync(new AIFunctionArguments { Services = services, ["message"] = "Hello." }, CancellationToken);

        // Assert
        clients.Verify(factory => factory.CreateClient(It.IsAny<string>()), isRefused ? Times.Never : Times.Once);
        Assert.Equal(isRefused, sink.Records.Any(record => record.Reason == "approval"));
    }

    /// <summary>
    /// Verifies that a remote agent whose connection was removed, or points to another host, is not called: the
    /// credentials the connection holds now belong to the other host.
    /// </summary>
    [Theory]
    [InlineData("https://agent.example", true)]
    [InlineData("https://other.example", false)]
    [InlineData(null, false)]
    public async Task ARemoteAgent_IsCalledOnlyWhileItsConnectionPointsToTheSameHost(string endpointNow, bool isCalled)
    {
        // Arrange
        var connection = new A2AConnection { ItemId = "conn", Endpoint = "https://agent.example" };
        connection.Put(new A2AConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read });
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => throw new HttpRequestException("Unreachable."));
        var catalog = new Mock<ICatalog<A2AConnection>>();
        var (sink, services) = CreateServices(collection => collection.AddSingleton(catalog.Object).AddSingleton(clients.Object));
        var function = new A2AAgentProxyTool("helper", "Helps.", "https://agent.example", "conn")
            .WithAccessCheck(connection.CreateAccessSubject("helper"));

        connection.Endpoint = endpointNow;
        catalog
            .Setup(store => store.FindByIdAsync("conn", It.IsAny<CancellationToken>()))
            .Returns(() => new ValueTask<A2AConnection>(endpointNow is null ? null : connection));

        // Act
        await function.InvokeAsync(new AIFunctionArguments { Services = services, ["message"] = "Hello." }, CancellationToken);

        // Assert
        clients.Verify(factory => factory.CreateClient(It.IsAny<string>()), isCalled ? Times.Once : Times.Never);
        Assert.Equal(!isCalled, sink.Records.Any(record => record.Reason == "no_longer_offered"));
    }

    private static (RecordingAIToolAuditSink Sink, ServiceProvider Services) CreateServices(Action<IServiceCollection> configure)
    {
        var sink = new RecordingAIToolAuditSink();
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddSingleton<IAIToolAuditSink>(sink);
        services.AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test"))));
        configure(services);

        return (sink, services.BuildServiceProvider());
    }
}
