using System.Text.Json;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Functions;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// Keeps <c>mcp_invoke</c> to the MCP connections, and the tools of those connections, that the request it runs in
/// selected.
/// </summary>
public sealed class McpInvokeFunctionTests
{
    private const string SelectedConnection = "connection-selected";
    private const string OtherConnection = "connection-other";

    [Fact]
    public void Registration_GivesTheToolTheMcpInvokePurpose()
    {
        var services = new ServiceCollection();

        services.AddCoreAIMcpClient(includeStdIoTransport: false);

        using var serviceProvider = services.BuildServiceProvider();
        var options = serviceProvider.GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value;

        Assert.True(options.TryGetTool(McpInvokeFunction.FunctionName, out var definition));
        Assert.True(definition.HasPurpose(AIToolPurposes.McpInvoke));
    }

    [Fact]
    public async Task Invoke_WithoutARequest_RefusesWithoutLookingUpTheConnection()
    {
        var (function, store) = Create();

        var result = await function.InvokeAsync(Arguments(store, SelectedConnection, "tool", "search"), TestContext.Current.CancellationToken);

        AssertNotAvailable(result);
        store.Verify(catalog => catalog.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("prompt")]
    [InlineData("resource")]
    public async Task Invoke_AConnectionTheRequestDidNotSelect_IsRefusedLikeAMissingOne(string type)
    {
        var (function, store) = Create();

        using var scope = BeginRequest(new AICompletionContext { McpConnectionIds = [SelectedConnection] });

        var otherResult = await function.InvokeAsync(Arguments(store, OtherConnection, type, "search"), TestContext.Current.CancellationToken);
        var missingResult = await function.InvokeAsync(Arguments(store, SelectedConnection, type, "search"), TestContext.Current.CancellationToken);

        // The selected connection is looked up and does not exist; the other one is never looked up. Both answer the
        // same, so a caller cannot tell a connection the site has from one it does not.
        AssertNotAvailable(otherResult);
        Assert.Equal(missingResult, otherResult);
        store.Verify(catalog => catalog.FindByIdAsync(OtherConnection, It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(catalog => catalog.FindByIdAsync(SelectedConnection, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Invoke_AToolTheRequestDoesNotTakeFromTheConnection_IsRefused()
    {
        var (function, store) = Create();

        using var scope = BeginRequest(new AICompletionContext
        {
            McpConnectionIds = [SelectedConnection],
            McpToolNames = new Dictionary<string, string[]>
            {
                [SelectedConnection] = ["search"],
            },
        });

        var result = await function.InvokeAsync(Arguments(store, SelectedConnection, "tool", "delete"), TestContext.Current.CancellationToken);

        AssertNotAvailable(result);
        store.Verify(catalog => catalog.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("tool", "search", null)]
    [InlineData("tool", "search", "search")]
    [InlineData("prompt", "summarize", "search")]
    [InlineData("resource", "file://readme.md", "search")]
    public void IsSelected_AllowsWhatTheRequestSelected(string type, string id, string selectedTool)
    {
        var context = new AICompletionContext
        {
            McpConnectionIds = [SelectedConnection],
            McpToolNames = selectedTool is null
                ? null
                : new Dictionary<string, string[]> { [SelectedConnection] = [selectedTool] },
        };

        Assert.True(McpInvokeFunction.IsSelected(context, SelectedConnection, type, id));
    }

    [Fact]
    public void IsSelected_ComparesConnectionsAndToolsExactly()
    {
        var context = new AICompletionContext
        {
            McpConnectionIds = [SelectedConnection],
            McpToolNames = new Dictionary<string, string[]> { [SelectedConnection] = ["search"] },
        };

        Assert.False(McpInvokeFunction.IsSelected(context, SelectedConnection.ToUpperInvariant(), "tool", "search"));
        Assert.False(McpInvokeFunction.IsSelected(context, SelectedConnection, "tool", "SEARCH"));
        Assert.False(McpInvokeFunction.IsSelected(null, SelectedConnection, "prompt", "summarize"));
    }

    private static (AIFunction Function, Mock<ISourceCatalog<McpConnection>> Store) Create()
    {
        var store = new Mock<ISourceCatalog<McpConnection>>();

        store
            .Setup(catalog => catalog.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((McpConnection)null);

        return (new McpInvokeFunction(), store);
    }

    private static AIInvocationScope.Scope BeginRequest(AICompletionContext completionContext)
    {
        var scope = AIInvocationScope.Begin();

        scope.Context.CompletionContext = completionContext;

        return scope;
    }

    private static AIFunctionArguments Arguments(Mock<ISourceCatalog<McpConnection>> store, string clientId, string type, string id)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton(store.Object);

        return new AIFunctionArguments
        {
            Services = services.BuildServiceProvider(),
            ["clientId"] = clientId,
            ["type"] = type,
            ["id"] = id,
        };
    }

    private static void AssertNotAvailable(object result)
    {
        var text = Assert.IsType<string>(result);
        using var document = JsonDocument.Parse(text);

        Assert.Contains("not available", document.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(OtherConnection, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SelectedConnection, text, StringComparison.Ordinal);
    }
}
