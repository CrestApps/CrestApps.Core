using System.IO.Pipelines;
using System.Security.Claims;
using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using ServerToolOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.Tests.Core.Mcp;

public sealed class McpServerBuilderExtensionsTests
{
    /// <summary>
    /// Verifies, through a real server and client, that what an application registered with the MCP SDK is not served by
    /// the SDK itself, which checks neither who the client is nor what the settings expose.
    /// </summary>
    [Fact]
    public async Task WhatIsRegisteredWithTheSdk_IsNotServedAroundTheAccessCheck()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var ran = 0;
        var services = CreateServices();
        services.AddSingleton(McpServerTool.Create((Func<string>)(() => $"tool {++ran}"), new McpServerToolCreateOptions { Name = "sdk_tool" }));
        services.AddSingleton(McpServerPrompt.Create((Func<string>)(() => $"prompt {++ran}"), new McpServerPromptCreateOptions { Name = "sdk_prompt" }));
        services.AddSingleton(McpServerResource.Create((Func<string>)(() => $"resource {++ran}"), new McpServerResourceCreateOptions { Name = "sdk_resource", UriTemplate = "sdk://secret" }));
        services.AddSingleton<IMcpServerPromptService>(provider => new DefaultMcpServerPromptService(new Mock<INamedCatalog<CrestApps.Core.AI.Mcp.Models.McpPrompt>>().Object, [], provider.GetServices<McpServerPrompt>(), provider));

        await using var provider = services.BuildServiceProvider();
        var toServer = new Pipe();
        var toClient = new Pipe();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        await using var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), options, serviceProvider: provider);
        var run = server.RunAsync(cancellationToken);
        await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), cancellationToken: cancellationToken);

        // Act
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        var called = await Record.ExceptionAsync(async () => Assert.True((await client.CallToolAsync("sdk_tool", cancellationToken: cancellationToken)).IsError));
        var read = await Record.ExceptionAsync(async () => await client.GetPromptAsync("sdk_prompt", cancellationToken: cancellationToken));

        // Assert
        Assert.Empty(tools);
        Assert.True(called is null or McpException, called?.ToString());
        Assert.IsAssignableFrom<McpException>(read);
        Assert.Equal(0, ran);
        Assert.Null(options.ToolCollection);
        Assert.Null(options.PromptCollection);
        Assert.Null(options.ResourceCollection);

        await server.DisposeAsync();
        await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
    }

    /// <summary>
    /// Verifies that with the default settings (nothing allowed and <c>ExposeAllTools</c> off) no tools
    /// are listed, even when tools are registered, so an MCP server exposes nothing until explicitly told to.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_DefaultDeny_ReturnsEmpty()
    {
        var services = CreateServices();

        AddLocalTool(services, "search-key", new TestAIFunction("search"));
        AddLocalTool(services, "create-key", new TestAIFunction("create"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(result.Tools);
    }

    /// <summary>
    /// Verifies that enabling <c>ExposeAllTools</c> lists every selectable tool while hidden and system
    /// tools are omitted, because system tools are auto-included by agents and must not be exposed over MCP.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_ExposeAllTools_ReturnsVisibleToolsAndOmitsHidden()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);

        AddLocalTool(services, "search-key", new TestAIFunction("search"));
        AddLocalTool(services, "hidden-key", new TestAIFunction("hidden"), hidden: true);
        AddLocalTool(services, "system-key", new TestAIFunction("system"), isSystemTool: true);
        AddLocalTool(services, "create-key", new TestAIFunction("create"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["search", "create"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that the allow-list exposes only the tools whose registration key is listed.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_AllowList_ExposesOnlyNamedTools()
    {
        var services = CreateServices(configureOptions: options => options.Tools = ["search-key"]);

        AddLocalTool(services, "search-key", new TestAIFunction("search"));
        AddLocalTool(services, "create-key", new TestAIFunction("create"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["search"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that allow-list matching is case-insensitive.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_AllowList_MatchesNameCaseInsensitively()
    {
        var services = CreateServices(configureOptions: options => options.Tools = ["SEARCH-KEY"]);

        AddLocalTool(services, "search-key", new TestAIFunction("search"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["search"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that keyed tool creation failures are logged and skipped instead of failing the whole list.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_LogsAndSkipsKeyedServiceCreationFailures()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);
        var logger = new Mock<ILogger<IMcpServerPromptService>>();
        var failure = new InvalidOperationException("Tool creation failed.");

        AddLocalToolDefinition(services, "broken-key");
        services.AddKeyedSingleton<AITool>("broken-key", (_, _) => throw failure);
        AddLocalTool(services, "healthy-key", new TestAIFunction("healthy"));
        services.AddSingleton(logger.Object);

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["healthy"], result.Tools.Select(tool => tool.Name));
#pragma warning disable CA1873
        logger.Verify(
            value => value.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) =>
                    state.ToString().Contains(
                        "Error creating tool instance for 'broken-key'.",
                        StringComparison.Ordinal)),
                It.Is<Exception>(exception => ReferenceEquals(exception, failure)),
                It.IsAny<Func<It.IsAnyType, Exception, string>>()),
            Times.Once);
#pragma warning restore CA1873
    }

    /// <summary>
    /// Verifies that a configured tool instance is exposed when its name is on the allow-list.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_AllowList_ExposesNamedToolInstance()
    {
        var instance = new AIToolInstance
        {
            ItemId = "instance-1",
            Source = "docs-source",
            Name = "crestapps-docs",
        };

        var services = CreateServices(configureOptions: options => options.Tools = ["crestapps-docs"]);

        AddToolInstances(services, instance);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["crestapps-docs"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that configured tool instances are exposed when <c>ExposeAllTools</c> is enabled.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_ExposeAll_IncludesToolInstances()
    {
        var instance = new AIToolInstance
        {
            ItemId = "instance-1",
            Source = "docs-source",
            Name = "crestapps-docs",
        };

        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);

        AddToolInstances(services, instance);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(result.Tools, tool => tool.Name == "crestapps-docs");
    }

    /// <summary>
    /// Verifies that exposing every tool leaves out a tool instance that deletes data, the same as a code tool of that kind,
    /// and still exposes one that reads data.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_ExposeAll_OmitsDestructiveToolInstances()
    {
        var reads = new AIToolInstance { ItemId = "instance-1", Source = "docs-source", Name = "crestapps-docs" };
        var deletes = new AIToolInstance { ItemId = "instance-2", Source = "docs-source", Name = "purge-docs" };
        deletes.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Destructive });

        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);

        AddToolInstances(services, reads, deletes);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["crestapps-docs"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that configured tool instances are not exposed by default.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_DefaultDeny_OmitsToolInstances()
    {
        var instance = new AIToolInstance
        {
            ItemId = "instance-1",
            Source = "docs-source",
            Name = "crestapps-docs",
        };

        var services = CreateServices();

        AddToolInstances(services, instance);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(result.Tools);
    }

    /// <summary>
    /// Verifies that exposing every tool leaves out the tools without a kind, the destructive and security tools and
    /// every tool that requires an approval; that naming a tool without a kind, or a destructive tool that requires no
    /// approval, in the allow-list exposes it; and that naming a tool that requires an approval never does.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_ExposeAllTools_LeavesOutUnspecifiedDestructiveSecurityAndApprovalTools()
    {
        var services = CreateServices(signedIn: true, configureOptions: options =>
        {
            options.ExposeAllTools = true;
            options.Tools = ["purge-key", "named-plain-key", "named-send-key", "named-asks-key"];
        });

        AddLocalTool(services, "plain-key", new TestAIFunction("plain"), configure: entry => entry.Kind = AIToolKind.Unspecified);
        AddLocalTool(services, "named-plain-key", new TestAIFunction("named-plain"), configure: entry => entry.Kind = AIToolKind.Unspecified);
        AddLocalTool(services, "named-send-key", new TestAIFunction("named-send"), configure: entry => entry.Kind = AIToolKind.External);
        AddLocalTool(services, "named-asks-key", new TestAIFunction("named-asks"), configure: entry => entry.RequiresApproval = true);
        AddLocalTool(services, "list-key", new TestAIFunction("list"), configure: entry => entry.Kind = AIToolKind.Read);
        AddLocalTool(services, "save-key", new TestAIFunction("save"), configure: entry => entry.Kind = AIToolKind.Write);
        AddLocalTool(services, "send-key", new TestAIFunction("send"), configure: entry => entry.Kind = AIToolKind.External);
        AddLocalTool(services, "delete-key", new TestAIFunction("delete"), configure: entry => entry.Kind = AIToolKind.Destructive);
        AddLocalTool(services, "grant-key", new TestAIFunction("grant"), configure: entry => entry.Kind = AIToolKind.Security);
        AddLocalTool(services, "purge-key", new TestAIFunction("purge"), configure: entry =>
        {
            entry.Kind = AIToolKind.Destructive;
            entry.RequiresApproval = false;
        });
        AddLocalTool(services, "asks-key", new TestAIFunction("asks"), configure: entry => entry.RequiresApproval = true);
        AddLocalTool(services, "notify-key", new TestAIFunction("notify"), configure: entry =>
        {
            entry.Kind = AIToolKind.External;
            entry.RequiresApproval = false;
        });

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        // An MCP client cannot be asked for an approval: "send", "named-send" (external) and "asks", "named-asks" require
        // one, so they are never exposed, named or not. "notify" is external but opted out of the approval, so it is
        // exposed with every tool. "plain" says nothing about what it does, so only naming it exposes it.
        Assert.Equal(["named-plain", "list", "save", "purge", "notify"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that a destructive tool the server leaves out when it exposes every tool cannot be called either,
    /// and that the same tool can be called once the allow-list names it.
    /// </summary>
    /// <param name="named">Whether the allow-list names the tool.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallToolHandler_ExposeAllTools_CallsADestructiveToolOnlyWhenNamed(bool named)
    {
        var services = CreateServices(signedIn: true, configureOptions: options =>
        {
            options.ExposeAllTools = true;
            options.Tools = named ? ["delete"] : [];
        });

        AddLocalTool(services, "delete", new TestAIFunction("delete"), configure: entry =>
        {
            entry.Kind = AIToolKind.Destructive;
            entry.RequiresApproval = false;
        });

        using var serviceProvider = services.BuildServiceProvider();

        if (named)
        {
            Assert.NotNull(await InvokeCallToolHandlerAsync(serviceProvider, "delete", cancellationToken: TestContext.Current.CancellationToken));

            return;
        }

        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, "delete", cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that a listed tool tells the client its kind through the MCP tool annotations, and that a tool
    /// without a kind has none.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_DescribesTheKindOfAToolInItsAnnotations()
    {
        var services = CreateServices(signedIn: true, configureOptions: options => options.Tools = ["plain", "list", "delete", "send"]);

        // A tool that requires an approval is never exposed, so the destructive and external tools opt out of it here.
        AddLocalTool(services, "plain", new TestAIFunction("plain"), configure: entry => entry.Kind = AIToolKind.Unspecified);
        AddLocalTool(services, "list", new TestAIFunction("list"), configure: entry => entry.Kind = AIToolKind.Read);
        AddLocalTool(services, "delete", new TestAIFunction("delete"), configure: entry =>
        {
            entry.Kind = AIToolKind.Destructive;
            entry.RequiresApproval = false;
        });
        AddLocalTool(services, "send", new TestAIFunction("send"), configure: entry =>
        {
            entry.Kind = AIToolKind.External;
            entry.RequiresApproval = false;
        });

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);
        var tools = result.Tools.ToDictionary(tool => tool.Name);

        Assert.Null(tools["plain"].Annotations);
        Assert.True(tools["list"].Annotations.ReadOnlyHint);
        Assert.False(tools["delete"].Annotations.ReadOnlyHint);
        Assert.True(tools["delete"].Annotations.DestructiveHint);
        Assert.True(tools["send"].Annotations.OpenWorldHint);

        // Hints left out take the MCP defaults (open world, and destructive when not read-only), so each one the kind
        // can back is set. An external tool reaches systems whose effects nobody here knows, so it does not claim to be
        // harmless: its destructive hint is left to the default.
        Assert.False(tools["list"].Annotations.OpenWorldHint);
        Assert.False(tools["delete"].Annotations.OpenWorldHint);
        Assert.Null(tools["send"].Annotations.DestructiveHint);
        Assert.Null(tools["send"].Annotations.IdempotentHint);
    }

    [Theory]
    [InlineData(AIToolKind.Read, true, null, false)]
    [InlineData(AIToolKind.Write, false, false, false)]
    [InlineData(AIToolKind.Destructive, false, true, false)]
    [InlineData(AIToolKind.External, false, null, true)]
    [InlineData(AIToolKind.Security, false, true, false)]
    public void CreateAnnotations_SetsEveryHintTheKindDecides(AIToolKind kind, bool readOnly, bool? destructive, bool openWorld)
    {
        var annotations = CrestApps.Core.AI.Mcp.McpServerBuilderExtensions.CreateAnnotations(kind);

        Assert.Equal(readOnly, annotations.ReadOnlyHint);
        Assert.Equal(destructive, annotations.DestructiveHint);
        Assert.Equal(openWorld, annotations.OpenWorldHint);
    }

    /// <summary>
    /// Verifies that an allow-list that still holds the earlier name of a renamed tool (one of its aliases) keeps
    /// exposing the tool, listed once under its current name, and keeps it callable.
    /// </summary>
    [Fact]
    public async Task AllowList_WithTheEarlierNameOfARenamedTool_StillExposesTheTool()
    {
        var services = CreateServices(configureOptions: options => options.Tools = ["searchForUsers"]);

        AddLocalTool(services, "listUsers", new TestAIFunction("listUsers"), configure: entry => entry.AddAlias("searchForUsers"));
        AddLocalTool(services, "getUser", new TestAIFunction("getUser"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["listUsers"], result.Tools.Select(tool => tool.Name));
        Assert.NotNull(await InvokeCallToolHandlerAsync(serviceProvider, "listUsers", cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that a tool an MCP client calls checks who may call it, as it does for a chat.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task CallToolHandler_ChecksTheAccessRuleOfTheTool(bool signedIn, int runs)
    {
        var services = CreateServices(configureOptions: options => options.Tools = [AccessRuleTestTool.TheName]);

        services.AddAccessRuleTestTool(signedIn).Selectable();

        using var serviceProvider = services.BuildServiceProvider();

        // A tool the client may not use is not found, as if it did not exist.
        if (signedIn)
        {
            await InvokeCallToolHandlerAsync(serviceProvider, AccessRuleTestTool.TheName, cancellationToken: TestContext.Current.CancellationToken);
        }
        else
        {
            var refused = await Assert.ThrowsAsync<McpException>(async () =>
                await InvokeCallToolHandlerAsync(serviceProvider, AccessRuleTestTool.TheName, cancellationToken: TestContext.Current.CancellationToken));

            // The same answer as for a tool that does not exist, so a client cannot tell the tool is there.
            Assert.Equal($"Tool '{AccessRuleTestTool.TheName}' not found.", refused.Message);
        }

        Assert.Equal(runs, serviceProvider.GetRequiredService<AccessRuleTestTool>().CallCount);
    }

    /// <summary>
    /// Verifies that a tool the client may not use leaves no trace in the list, and is listed for a client that may.
    /// </summary>
    /// <param name="signedIn">Whether the caller is signed in.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListToolsHandler_ListsOnlyTheToolsTheClientMayUse(bool signedIn)
    {
        var services = CreateServices(configureOptions: options => options.Tools = [AccessRuleTestTool.TheName]);

        services.AddAccessRuleTestTool(signedIn).Selectable();

        using var serviceProvider = services.BuildServiceProvider();

        var listed = await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(signedIn, listed.Tools.Any(tool => tool.Name == AccessRuleTestTool.TheName));
    }

    /// <summary>
    /// Verifies that a call the tool refuses reaches the client as an error, and an allowed call does not.
    /// </summary>
    /// <param name="signedIn">Whether the caller is signed in.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallToolHandler_ARefusedCall_IsAnError(bool signedIn)
    {
        // The tool is offered to every signed-in caller, and its policy refuses this call.
        var services = CreateServices(configureOptions: options => options.Tools = [AccessRuleTestTool.TheName]);

        services.AddTestCaller(signedIn: true);
        services.AddCoreAITool<AccessRuleTestTool>(AccessRuleTestTool.TheName)
            .WithKind(AIToolKind.Read)
            .RequirePolicy<RefusingUnlessAllowedPolicy>()
            .Selectable();
        services.AddSingleton(new RefusingUnlessAllowedPolicy(signedIn));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeCallToolHandlerAsync(serviceProvider, AccessRuleTestTool.TheName, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(!signedIn, result.IsError == true);
    }

    private sealed class RefusingUnlessAllowedPolicy : IAIToolAccessPolicy
    {
        private readonly bool _allow;

        public RefusingUnlessAllowedPolicy(bool allow)
        {
            _allow = allow;
        }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(_allow ? AIToolAccessDecision.Allow() : AIToolAccessDecision.Refuse());
        }
    }

    /// <summary>
    /// Verifies that a tool that requires an approval is neither listed nor called over MCP, even when the allow-list
    /// names it, because nobody can approve the call there.
    /// </summary>
    [Fact]
    public async Task ATool_ThatRequiresAnApproval_IsNeverExposed_EvenWhenNamed()
    {
        var services = CreateServices(configureOptions: options => options.Tools = ["send", "approve"]);
        var send = new CountingAIFunction("send");
        var approve = new CountingAIFunction("approve");

        AddLocalTool(services, "send", send, configure: entry => entry.Kind = AIToolKind.External);
        AddLocalTool(services, "approve", approve, configure: entry => entry.RequiresApproval = true);

        using var serviceProvider = services.BuildServiceProvider();

        var listed = await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(listed.Tools);
        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, "send", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, "approve", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, send.CallCount);
        Assert.Equal(0, approve.CallCount);
    }

    /// <summary>
    /// Verifies that exposing every tool leaves out a tool that declares no kind, for the call as for the list.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_ExposeAllTools_DoesNotCallAToolWithoutAKind()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);
        var plain = new CountingAIFunction("plain");

        AddLocalTool(services, "plain", plain, configure: entry => entry.Kind = AIToolKind.Unspecified);

        using var serviceProvider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, "plain", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, plain.CallCount);
    }

    /// <summary>
    /// Verifies that a tool instance is called only by the exact name tools/list gives it: not by the instance's own
    /// name, and not by a name that differs only in case.
    /// </summary>
    /// <param name="calledName">The name of the call.</param>
    [Theory]
    [InlineData("crestapps-docs")]
    [InlineData("TOOL_INSTANCE_CRESTAPPS-DOCS")]
    public async Task CallToolHandler_ToolInstance_IsCalledOnlyByItsListedName(string calledName)
    {
        var instance = new AIToolInstance
        {
            ItemId = "instance-1",
            Source = "named-source",
            Name = "crestapps-docs",
        };

        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);

        AddToolInstances(services, instance);
        services.AddKeyedSingleton<IAIToolInstanceSource>("named-source", (_, _) => new FunctionNameToolInstanceSource());

        using var serviceProvider = services.BuildServiceProvider();

        var listed = await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([instance.GetFunctionName()], listed.Tools.Select(tool => tool.Name));
        Assert.NotNull(await InvokeCallToolHandlerAsync(serviceProvider, instance.GetFunctionName(), cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, calledName, cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that a tool instance anyone may call is neither listed nor callable until the server's settings name it,
    /// the same as any other tool.
    /// </summary>
    [Fact]
    public async Task AToolInstance_IsNotExposed_UntilTheSettingsNameIt()
    {
        var instance = new AIToolInstance { ItemId = "instance-1", Source = "docs-source", Name = "crestapps-docs" };
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone });

        var services = CreateServices(configureOptions: options => options.Tools = ["another-tool"]);
        AddToolInstances(services, instance);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        Assert.Empty((await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken)).Tools);
        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, "crestapps-docs", cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that a caller without an instance's access gets no trace of it, in the list or in a call, and that a
    /// caller with it gets the instance, described by its effective kind.
    /// </summary>
    /// <param name="signedIn">Whether the caller is signed in.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AToolInstance_IsListedAndCalledOnlyForTheCallersItsRuleLetsIn(bool signedIn)
    {
        var instance = new AIToolInstance { ItemId = "instance-1", Source = "docs-source", Name = "crestapps-docs" };
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);
        services.AddTestCaller(signedIn);
        AddToolInstances(services, instance);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        var listed = await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken);

        if (signedIn)
        {
            var tool = Assert.Single(listed.Tools);
            Assert.True(tool.Annotations.ReadOnlyHint);
            Assert.NotNull(await InvokeCallToolHandlerAsync(serviceProvider, "crestapps-docs", cancellationToken: TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.Empty(listed.Tools);
            var refused = await Assert.ThrowsAsync<McpException>(async () =>
                await InvokeCallToolHandlerAsync(serviceProvider, "crestapps-docs", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal("Tool 'crestapps-docs' not found.", refused.Message);
        }
    }

    /// <summary>
    /// Verifies that the tools the server does not offer a client are audited once per listing, under the MCP path, and
    /// that a call of one of them is audited as refused.
    /// </summary>
    [Fact]
    public async Task TheToolsAClientMayNotUse_AreAuditedOnListAndCall()
    {
        var instance = new AIToolInstance { ItemId = "instance-1", Source = "docs-source", Name = "crestapps-docs" };
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        var sink = new RecordingAIToolAuditSink();
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);
        services.AddTestCaller(false);
        services.AddSingleton<IAIToolAuditSink>(sink);
        AddToolInstances(services, instance);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken);

        var offer = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.NotOffered, offer.Outcome);
        Assert.Equal(AIToolCallPath.Mcp, offer.Path);
        Assert.Contains(instance.GetFunctionName(), offer.DeniedTools);

        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, instance.GetFunctionName(), cancellationToken: TestContext.Current.CancellationToken));

        var call = sink.Records[^1];
        Assert.Equal(AIToolAuditOutcome.Denied, call.Outcome);
        Assert.Equal(AIToolAccessSubjectType.ToolInstance, call.SubjectType);
        Assert.Equal(AIToolCallerTrust.Visitor, call.CallerTrust);
        Assert.Equal(AIToolCallPath.Mcp, call.Path);
    }

    /// <summary>
    /// Verifies that an instance saved before instances had rules needs its default permission, which Core cannot grant
    /// on its own, and that an instance that needs an approval is never exposed, even when named.
    /// </summary>
    [Fact]
    public async Task AnInstanceWithoutRules_OrThatNeedsAnApproval_IsNotExposed()
    {
        var withoutRules = new AIToolInstance { ItemId = "instance-1", Source = "docs-source", Name = "old-docs" };
        withoutRules.Put(new AIToolInstanceAccessMetadata());

        var needsApproval = new AIToolInstance { ItemId = "instance-2", Source = "docs-source", Name = "careful-docs" };
        needsApproval.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone, RequiresApproval = true });

        var services = CreateServices(configureOptions: options => options.Tools = ["old-docs", "careful-docs"]);
        services.AddTestCaller(true);
        AddToolInstances(services, withoutRules, needsApproval);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        Assert.Empty((await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken)).Tools);
    }

    /// <summary>
    /// Verifies that an exposed agent is described as reaching the outside world.
    /// </summary>
    [Fact]
    public async Task AnExposedAgent_IsAnnotatedAsExternal()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllAgents = true);
        AddAgents(services, CreateAgent("researcher"));

        using var serviceProvider = services.BuildServiceProvider();

        var tool = Assert.Single((await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken)).Tools);

        Assert.True(tool.Annotations.OpenWorldHint);
        Assert.False(tool.Annotations.ReadOnlyHint);
    }

    /// <summary>
    /// Verifies that an agent whose rule does not let the caller in is neither listed nor callable.
    /// </summary>
    [Fact]
    public async Task AnAgent_ThatOnlySignedInPeopleMayCall_IsNotExposedToAVisitor()
    {
        var agent = CreateAgent("researcher");
        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        var services = CreateServices(configureOptions: options => options.ExposeAllAgents = true);
        services.AddTestCaller(false);
        AddAgents(services, agent);

        using var serviceProvider = services.BuildServiceProvider();

        Assert.Empty((await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken)).Tools);
        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, "researcher", new Dictionary<string, JsonElement> { ["prompt"] = JsonSerializer.SerializeToElement("hi") }, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that the handlers refuse to start on a transport that runs a session on its first request's identity.
    /// </summary>
    [Fact]
    public void TheHandlers_RefuseAPerSessionExecutionContext()
    {
        var services = CreateServices();
#pragma warning disable MCP9006 // The option is obsolete, and still refused.
        services.Configure<ModelContextProtocol.AspNetCore.HttpServerTransportOptions>(options => options.PerSessionExecutionContext = true);
#pragma warning restore MCP9006

        using var serviceProvider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => serviceProvider.GetRequiredService<IOptions<ModelContextProtocol.AspNetCore.HttpServerTransportOptions>>().Value);
    }

    /// <summary>
    /// Verifies that the handlers refuse to start with the legacy SSE endpoints, which run every call of a session on
    /// the identity of the GET request that opened its stream, and start without them.
    /// </summary>
    /// <param name="enableLegacySse">Whether the legacy SSE endpoints are on.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheHandlers_RefuseTheLegacySseEndpoints(bool enableLegacySse)
    {
        var services = CreateServices();
#pragma warning disable MCP9004 // The option is obsolete, and still refused.
        services.Configure<ModelContextProtocol.AspNetCore.HttpServerTransportOptions>(options => options.EnableLegacySse = enableLegacySse);
#pragma warning restore MCP9004

        using var serviceProvider = services.BuildServiceProvider();

        var exception = Record.Exception(() => serviceProvider.GetRequiredService<IOptions<ModelContextProtocol.AspNetCore.HttpServerTransportOptions>>().Value);

        if (enableLegacySse)
        {
            Assert.Contains("EnableLegacySse", Assert.IsType<OptionsValidationException>(exception).Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(exception);
        }
    }

    /// <summary>
    /// Verifies which requests may reach the server. The server's own origin counts only under a host it answers to, so
    /// a page on a rebound name (origin and host both the attacker's) is refused; once hosts are configured, no request
    /// reaches the server under another name.
    /// </summary>
    /// <param name="host">The host the request names.</param>
    /// <param name="origin">The origin of the request.</param>
    /// <param name="configuredHosts">The hosts the server answers to, separated by semicolons, or empty.</param>
    /// <param name="allowed">Whether it may reach the server.</param>
    [Theory]
    [InlineData("app.example.com", null, "", true)]
    [InlineData("app.example.com", "https://partner.example.org", "", true)]
    [InlineData("app.example.com", "https://evil.example.net", "", false)]
    [InlineData("app.example.com", "null", "", false)]
    [InlineData("evil.example.net", "https://evil.example.net", "", false)]
    [InlineData("app.example.com", "https://app.example.com", "", false)]
    [InlineData("app.example.com", "https://app.example.com", "app.example.com", true)]
    [InlineData("tools.example.com", "https://tools.example.com", "*.example.com", true)]
    [InlineData("localhost:5001", "https://localhost:5001", "", true)]
    [InlineData("127.0.0.1:5001", "https://127.0.0.1:5001", "", true)]
    [InlineData("[::1]:5001", "https://[::1]:5001", "", true)]
    [InlineData("evil.example.net", null, "app.example.com", false)]
    [InlineData("evil.example.net", null, "*", true)]
    public void TheOriginCheck_RequiresAHostTheServerAnswersTo(string host, string origin, string configuredHosts, bool allowed)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString(host);

        if (origin is not null)
        {
            context.Request.Headers.Origin = origin;
        }

        Assert.Equal(allowed, McpOriginCheck.IsAllowed(context.Request, ["https://partner.example.org/"], configuredHosts.Split(';', StringSplitOptions.RemoveEmptyEntries)));
    }

    /// <summary>
    /// Verifies that the endpoint convention refuses, with 403, a request the check refuses, before the MCP endpoint
    /// runs, and reads the hosts ASP.NET Core host filtering allows.
    /// </summary>
    /// <param name="host">The host the request names.</param>
    /// <param name="status">The status the request gets.</param>
    [Theory]
    [InlineData("evil.example.net", 403)]
    [InlineData("app.example.com", 200)]
    public async Task TheEndpointConvention_ChecksEveryRequestOfTheMcpEndpoints(string host, int status)
    {
        var ran = false;
        var endpoint = new Microsoft.AspNetCore.Routing.RouteEndpointBuilder(
            httpContext =>
            {
                ran = true;
                httpContext.Response.StatusCode = 200;

                return Task.CompletedTask;
            },
            Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse("/mcp"),
            0);

        var conventions = new ConventionCollector();
        conventions.RequireMcpOriginCheck();
        conventions.Apply(endpoint);

        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<Microsoft.AspNetCore.HostFiltering.HostFilteringOptions>(options => options.AllowedHosts = ["app.example.com"]);

        using var serviceProvider = services.BuildServiceProvider();

        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = serviceProvider };
        context.Request.Method = "GET";
        context.Request.Scheme = "https";
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString(host);

        await endpoint.RequestDelegate(context);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(status == 200, ran);
    }

    private sealed class ConventionCollector : Microsoft.AspNetCore.Builder.IEndpointConventionBuilder
    {
        private readonly List<Action<Microsoft.AspNetCore.Builder.EndpointBuilder>> _conventions = [];

        public void Add(Action<Microsoft.AspNetCore.Builder.EndpointBuilder> convention) => _conventions.Add(convention);

        public void Apply(Microsoft.AspNetCore.Builder.EndpointBuilder endpoint)
        {
            foreach (var convention in _conventions)
            {
                convention(endpoint);
            }
        }
    }

    /// <summary>
    /// Verifies that an exposed agent is called only by its exact name.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_Agent_IsNotCalledByANameThatDiffersInCase()
    {
        var services = CreateServices(configureOptions: options => options.Agents = ["researcher"]);

        AddAgents(services, CreateAgent("researcher"));

        using var serviceProvider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, "RESEARCHER", AgentPrompt("Hello"), cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that, with the default that requires access rules, a tool that declares no rule is neither listed nor
    /// called, even when the allow-list names it, while a tool that declares one is.
    /// </summary>
    [Fact]
    public async Task ATool_WithoutAnAccessRule_IsNotExposedByDefault()
    {
        var services = CreateServices(configureOptions: options => options.Tools = ["bare", "ruled"]);
        var bare = new CountingAIFunction("bare");

        AddLocalTool(services, "bare", bare, configure: entry => entry.AccessRule = null);
        AddLocalTool(
            services,
            "ruled",
            new CountingAIFunction("ruled"),
            configure: entry => entry.AccessRule = AIToolAccessRule.AnonymousSafe);

        using var serviceProvider = services.BuildServiceProvider();

        var listed = await InvokeListToolsHandlerAsync(serviceProvider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["ruled"], listed.Tools.Select(tool => tool.Name));
        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(serviceProvider, "bare", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, bare.CallCount);
    }

    /// <summary>
    /// Verifies that a tool not on the allow-list cannot be invoked through the call handler.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_DefaultDeny_RejectsTool()
    {
        var services = CreateServices();

        AddLocalTool(services, "search", new TestAIFunction("search"));

        using var serviceProvider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(
                serviceProvider,
                "search",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that an allow-listed tool can be invoked through the call handler.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_InvokesAllowedTool()
    {
        var services = CreateServices(configureOptions: options => options.Tools = ["search"]);

        AddLocalTool(services, "search", new TestAIFunction("search"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeCallToolHandlerAsync(
            serviceProvider,
            "search",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
    }

    /// <summary>
    /// Pins how a tool result reaches the client today: a plain string becomes exactly one text block. Rich
    /// tool results are about to map to more than text, and a string result must keep mapping this way. This
    /// test is not edited to make a later change pass.
    /// </summary>
    [Fact]
    public async Task CallTool_StringResult_IsSingleTextBlock()
    {
        var services = CreateServices(configureOptions: options => options.Tools = ["search"]);

        AddLocalTool(services, "search", new TestAIFunction("search", result: "plain text answer"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeCallToolHandlerAsync(
            serviceProvider,
            "search",
            cancellationToken: TestContext.Current.CancellationToken);

        var block = Assert.Single(result.Content);
        var text = Assert.IsType<TextContentBlock>(block);

        Assert.Equal("plain text answer", text.Text);
    }

    /// <summary>
    /// Verifies that a tool advertised by its function name can be invoked even when the function name
    /// differs from the registration key it is keyed under, mirroring how the list handler publishes the
    /// function name rather than the key.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_InvokesTool_WhenFunctionNameDiffersFromKey()
    {
        var services = CreateServices(configureOptions: options => options.Tools = ["search-key"]);

        AddLocalTool(services, "search-key", new TestAIFunction("search"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeCallToolHandlerAsync(
            serviceProvider,
            "search",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
    }
    [Fact]
    public async Task CallToolHandler_ExposeAll_InvokesTool()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);

        AddLocalTool(services, "search", new TestAIFunction("search"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeCallToolHandlerAsync(
            serviceProvider,
            "search",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
    }

    /// <summary>
    /// Verifies that an allow-listed tool instance can be invoked through the call handler by its name.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_InvokesAllowedToolInstance()
    {
        var instance = new AIToolInstance
        {
            ItemId = "instance-1",
            Source = "docs-source",
            Name = "crestapps-docs",
        };

        var services = CreateServices(configureOptions: options => options.Tools = ["crestapps-docs"]);

        AddToolInstances(services, instance);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeCallToolHandlerAsync(
            serviceProvider,
            "crestapps-docs",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
    }

    /// <summary>
    /// Verifies that a tool instance not on the allow-list cannot be invoked through the call handler.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_DefaultDeny_RejectsToolInstance()
    {
        var instance = new AIToolInstance
        {
            ItemId = "instance-1",
            Source = "docs-source",
            Name = "crestapps-docs",
        };

        var services = CreateServices();

        AddToolInstances(services, instance);
        AddToolInstanceSource(services, "docs-source");

        using var serviceProvider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(
                serviceProvider,
                "crestapps-docs",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that a system tool cannot be invoked through the call handler even when
    /// <c>ExposeAllTools</c> is enabled, because system tools are never exposed over MCP.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_ExposeAll_RejectsSystemTool()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);

        AddLocalTool(services, "system", new TestAIFunction("system"), isSystemTool: true);

        using var serviceProvider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(
                serviceProvider,
                "system",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that agents stay hidden until explicitly allowed, so adding the feature never widens an
    /// existing server's surface on upgrade.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_DefaultDeny_DoesNotExposeAgents()
    {
        var services = CreateServices();

        AddAgents(services, CreateAgent("researcher"), CreateAgent("summarizer"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(result.Tools);
    }

    /// <summary>
    /// Verifies that turning on every tool does NOT turn on every agent. An agent runs a whole profile with
    /// its own tools and credentials, so a server that had opted into exposing tools must not start exposing
    /// agents the moment this feature ships.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_ExposeAllTools_DoesNotExposeAgents()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);

        AddLocalTool(services, "search-key", new TestAIFunction("search"));
        AddAgents(services, CreateAgent("researcher"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["search"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that an allow-listed agent is exposed as a tool carrying the agent's own description and the
    /// prompt schema, so a client calls it the way the orchestrator does.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_AgentAllowList_ExposesOnlyNamedAgents()
    {
        var services = CreateServices(configureOptions: options => options.Agents = ["researcher"]);

        AddAgents(services, CreateAgent("researcher"), CreateAgent("summarizer"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        var tool = Assert.Single(result.Tools);

        Assert.Equal("researcher", tool.Name);
        Assert.Equal("The researcher agent.", tool.Description);
        Assert.True(tool.InputSchema.TryGetProperty("properties", out var properties));
        Assert.True(properties.TryGetProperty("prompt", out _));
    }

    /// <summary>
    /// Verifies that <c>ExposeAllAgents</c> lists every agent, and that an agent missing a description is
    /// skipped because a client would have no way to tell what it is for.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_ExposeAllAgents_ListsEveryDescribedAgent()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllAgents = true);

        AddAgents(
            services,
            CreateAgent("researcher"),
            CreateAgent("summarizer"),
            CreateAgent("undescribed", description: null));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["researcher", "summarizer"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that exposing all agents leaves out an agent built into the application, which works on the documents of
    /// a chat, and that naming it exposes it.
    /// </summary>
    [Theory]
    [InlineData(true, "researcher")]
    [InlineData(false, "pdf-agent")]
    public async Task ListToolsHandler_ListsABuiltInAgent_OnlyWhenItIsNamed(bool exposeAllAgents, string expected)
    {
        var services = CreateServices(configureOptions: options =>
        {
            options.ExposeAllAgents = exposeAllAgents;
            options.Agents = ["pdf-agent"];
        });
        var builtIn = CreateAgent("pdf-agent");
        builtIn.Put(new AgentMetadata { IsSystem = true });

        AddAgents(services, CreateAgent("researcher"), builtIn);

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([expected], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that an agent sharing a name with an exposed tool is dropped from the listing, so the listed
    /// name matches what the call handler — which resolves tools first — will actually invoke.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_AgentNameCollidingWithTool_KeepsTheTool()
    {
        var services = CreateServices(configureOptions: options =>
        {
            options.ExposeAllTools = true;
            options.ExposeAllAgents = true;
        });

        AddLocalTool(services, "researcher-key", new TestAIFunction("researcher", "The registered tool."));
        AddAgents(services, CreateAgent("researcher"));

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        var tool = Assert.Single(result.Tools);

        Assert.Equal("researcher", tool.Name);
        Assert.Equal("The registered tool.", tool.Description);
    }

    /// <summary>
    /// Verifies that availability is irrelevant to MCP exposure. <c>AlwaysAvailable</c> versus
    /// <c>OnDemand</c> governs a completion's token budget, not who may reach an agent from outside, so the
    /// allow-list stays the only gate.
    /// </summary>
    [Fact]
    public async Task ListToolsHandler_AgentAvailability_DoesNotAffectExposure()
    {
        var onDemand = CreateAgent("on-demand");
        var alwaysAvailable = CreateAgent("always-available");
        alwaysAvailable.Put(new AgentMetadata { Availability = AgentAvailability.AlwaysAvailable });

        var services = CreateServices(configureOptions: options => options.Agents = ["on-demand"]);

        AddAgents(services, onDemand, alwaysAvailable);

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["on-demand"], result.Tools.Select(tool => tool.Name));
    }

    /// <summary>
    /// Verifies that an agent that was never allow-listed cannot be invoked by name, so the listing is the
    /// real boundary rather than merely a discovery hint.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_UnlistedAgent_Throws()
    {
        var services = CreateServices();

        AddAgents(services, CreateAgent("researcher"));

        using var serviceProvider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(
                serviceProvider,
                "researcher",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that the call handler establishes an AI invocation scope. Without one, an agent reached over
    /// MCP silently runs with its tools disabled, because the proxy treats an untrackable recursion depth as
    /// unsafe — a wrong answer rather than an error.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_EstablishesAnInvocationScope()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);
        var probe = new ScopeProbeFunction("probe");

        AddLocalTool(services, "probe-key", probe);

        using var serviceProvider = services.BuildServiceProvider();

        Assert.Null(AIInvocationScope.Current);

        await InvokeCallToolHandlerAsync(
            serviceProvider,
            "probe",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(probe.SawScope);

        // The scope is the call's own; it must not leak into whatever runs next on this flow.
        Assert.Null(AIInvocationScope.Current);
    }

    /// <summary>
    /// Verifies that the scope an MCP call establishes starts at depth zero, which is what lets an agent run
    /// its own configured tools rather than falling back to the tool-less path.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_InvocationScopeStartsAtTopLevelDepth()
    {
        var services = CreateServices(configureOptions: options => options.ExposeAllTools = true);
        var probe = new ScopeProbeFunction("probe");

        AddLocalTool(services, "probe-key", probe);

        using var serviceProvider = services.BuildServiceProvider();

        await InvokeCallToolHandlerAsync(
            serviceProvider,
            "probe",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, probe.ObservedAgentDepth);
    }

    /// <summary>
    /// Verifies the central contract of exposing an agent: the allow-list decides what a client may INVOKE,
    /// never what an agent uses internally. An allow-listed agent runs through the orchestrator with its own
    /// configured tools even though none of those tools is exposed over MCP — and those tools stay
    /// unreachable by name, so exposing the agent never exposes its internals.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_AllowedAgent_RunsItsOwnToolsWithoutExposingThem()
    {
        var agent = CreateAgent("researcher");
        agent.Put(new AgentMetadata { AllowToolInvocation = true });

        // Only the agent is allow-listed. The tool below stands in for one the agent uses internally.
        var services = CreateServices(configureOptions: options => options.Agents = ["researcher"]);
        var orchestrator = new RecordingOrchestrator("The agent used its own tools.");

        AddLocalTool(services, "internal-key", new TestAIFunction("internal-tool"));
        AddAgents(services, agent);
        AddOrchestration(services, orchestrator);

        using var serviceProvider = services.BuildServiceProvider();

        // The agent is listed; the tool it uses internally is not.
        var listed = await InvokeListToolsHandlerAsync(
            serviceProvider,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["researcher"], listed.Tools.Select(tool => tool.Name));

        var result = await InvokeCallToolHandlerAsync(
            serviceProvider,
            "researcher",
            AgentPrompt("Find the latest figures."),
            cancellationToken: TestContext.Current.CancellationToken);

        // Reaching the orchestrator at all is the proof: the tool-less path never builds an orchestration
        // context, so the agent ran with its profile's tools enabled.
        Assert.True(orchestrator.WasExecuted);
        Assert.Contains("The agent used its own tools.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);

        // The internal tool remains unreachable by name, which is the whole point of exposing the agent
        // instead of the tools it happens to use.
        await Assert.ThrowsAsync<McpException>(async () =>
            await InvokeCallToolHandlerAsync(
                serviceProvider,
                "internal-tool",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that an agent which has not opted into tool invocation still runs, taking the tool-less path
    /// rather than the orchestrator. Exposure over MCP does not silently grant an agent more than its own
    /// profile allows.
    /// </summary>
    [Fact]
    public async Task CallToolHandler_AgentWithoutToolInvocation_DoesNotRunTheOrchestrator()
    {
        var services = CreateServices(configureOptions: options => options.Agents = ["researcher"]);
        var orchestrator = new RecordingOrchestrator("Should not run.");

        // No AgentMetadata at all, so AllowToolInvocation is false.
        AddAgents(services, CreateAgent("researcher"));
        AddOrchestration(services, orchestrator);
        var completionService = AddToollessCompletion(services, "The agent answered without tools.");

        using var serviceProvider = services.BuildServiceProvider();

        var result = await InvokeCallToolHandlerAsync(
            serviceProvider,
            "researcher",
            AgentPrompt("Find the latest figures."),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(orchestrator.WasExecuted);
        Assert.Contains("The agent answered without tools.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);

        // The tool-less path disables tools on the agent's own context, which is what "did not opt in" means.
        Assert.True(completionService.LastContext?.DisableTools);
    }

    /// <summary>
    /// Registers the services the tool-less agent path needs, and returns the recording completion service.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="response">The assistant text the completion returns.</param>
    /// <returns>The recording completion service.</returns>
    private static RecordingCompletionService AddToollessCompletion(IServiceCollection services, string response)
    {
        var completionService = new RecordingCompletionService(response);

        var contextBuilder = new Mock<IAICompletionContextBuilder>();
        contextBuilder
            .Setup(value => value.BuildAsync(It.IsAny<object>(), It.IsAny<Action<AICompletionContext>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AICompletionContext());

        var deploymentManager = new Mock<IAIDeploymentManager>();
        deploymentManager
            .Setup(value => value.ResolveSlotAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AIDeployment { ItemId = "deployment", Name = "chat" });

        services.AddSingleton<IAICompletionService>(completionService);
        services.AddSingleton(contextBuilder.Object);
        services.AddSingleton(deploymentManager.Object);

        return completionService;
    }

    /// <summary>
    /// Registers the orchestration services an agent needs to run with its own tools.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="orchestrator">The orchestrator to resolve.</param>
    private static void AddOrchestration(IServiceCollection services, RecordingOrchestrator orchestrator)
    {
        var contextBuilder = new Mock<IOrchestrationContextBuilder>();
        contextBuilder
            .Setup(value => value.BuildAsync(It.IsAny<object>(), It.IsAny<Action<OrchestrationContext>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrchestrationContext());

        var resolver = new Mock<IOrchestratorResolver>();
        resolver
            .Setup(value => value.Resolve(It.IsAny<string>()))
            .Returns(orchestrator);

        services.AddSingleton(contextBuilder.Object);
        services.AddSingleton(resolver.Object);
    }

    /// <summary>
    /// Builds the argument dictionary an agent expects.
    /// </summary>
    /// <param name="prompt">The prompt to send to the agent.</param>
    /// <returns>The call arguments.</returns>
    private static Dictionary<string, JsonElement> AgentPrompt(string prompt)
    {
        return new Dictionary<string, JsonElement>
        {
            ["prompt"] = JsonSerializer.SerializeToElement(prompt),
        };
    }

    /// <summary>
    /// Creates an agent profile with a description, which exposure requires, that anyone may call.
    /// </summary>
    /// <param name="name">The agent name.</param>
    /// <param name="description">The description; by default one made from the name.</param>
    /// <returns>The agent profile.</returns>
    private static AIProfile CreateAgent(string name, string description = "")
    {
        var agent = new AIProfile
        {
            ItemId = name,
            Name = name,
            Description = description == string.Empty ? $"The {name} agent." : description,
            Type = AIProfileType.Agent,
        };

        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });

        return agent;
    }

    /// <summary>
    /// Registers a fake profile manager returning the supplied agents.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="agents">The agent profiles to return.</param>
    private static void AddAgents(IServiceCollection services, params AIProfile[] agents)
    {
        var manager = new Mock<IAIProfileManager>();
        manager
            .Setup(value => value.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(agents);

        services.AddSingleton(manager.Object);
    }

    /// <summary>
    /// Creates the MCP service collection and registers the CrestApps handlers.
    /// </summary>
    /// <param name="configureOptions">An optional delegate that configures the exposure settings.</param>
    /// <param name="signedIn">
    /// Whether the client is signed in. A visitor never gets a destructive or security tool through a permission, so a
    /// test about such tools signs in.
    /// </param>
    /// <returns>The configured service collection.</returns>
    private static ServiceCollection CreateServices(Action<ServerToolOptions> configureOptions = null, bool signedIn = false)
    {
        var services = new ServiceCollection();
        var builder = services.AddMcpServer();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddOptions<AIToolDefinitionOptions>();
        services.AddOptions<ServerToolOptions>();

        if (signedIn)
        {
            services.AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "client")], "test"))));
        }

        if (configureOptions is not null)
        {
            services.Configure(configureOptions);
        }

        builder.WithCrestAppsHandlers();

        return services;
    }

    /// <summary>
    /// Registers a fake tool instance catalog returning the supplied instances.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="instances">The instances to return.</param>
    private static void AddToolInstances(IServiceCollection services, params AIToolInstance[] instances)
    {
        foreach (var instance in instances)
        {
            // Unless a test says otherwise, an instance is open to anyone, so the tests are about the server's settings.
            if (!instance.TryGet<AIToolInstanceAccessMetadata>(out _))
            {
                instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone });
            }
        }

        // Each source reads data and may be open to anyone.
        foreach (var source in instances.Select(instance => instance.Source).Where(source => !string.IsNullOrEmpty(source)).Distinct())
        {
            services.Configure<AIOptions>(options => options.AddToolInstanceSource(source, entry => entry.Access = new AIToolInstanceSourceAccess
            {
                MinimumKind = AIToolKind.Read,
                AllowsAnyone = true,
            }));
        }

        var catalog = new Mock<INamedCatalog<AIToolInstance>>();
        catalog
            .Setup(value => value.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(instances);

        services.AddSingleton(catalog.Object);
    }

    /// <summary>
    /// Registers a keyed tool instance source that produces a function named after the instance.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="sourceName">The registered source name.</param>
    private static void AddToolInstanceSource(IServiceCollection services, string sourceName)
    {
        services.AddKeyedSingleton<IAIToolInstanceSource>(sourceName, (_, _) => new TestToolInstanceSource());
    }

    /// <summary>
    /// Registers a local tool definition and keyed tool instance.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="registrationName">The keyed registration name.</param>
    /// <param name="tool">The local AI function.</param>
    /// <param name="hidden">Whether the tool is hidden.</param>
    /// <param name="isSystemTool">Whether the tool is a system tool.</param>
    /// <param name="configure">An optional delegate that sets more of the definition, such as its kind or aliases.</param>
    private static void AddLocalTool(
        IServiceCollection services,
        string registrationName,
        AIFunction tool,
        bool hidden = false,
        bool isSystemTool = false,
        Action<AIToolDefinitionEntry> configure = null)
    {
        AddLocalToolDefinition(services, registrationName, hidden, isSystemTool, configure);
        services.AddKeyedSingleton<AITool>(registrationName, tool);
    }

    /// <summary>
    /// Registers a local tool definition without registering its keyed implementation.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="registrationName">The keyed registration name.</param>
    /// <param name="hidden">Whether the tool is hidden.</param>
    /// <param name="isSystemTool">Whether the tool is a system tool.</param>
    /// <param name="configure">
    /// An optional delegate that sets more of the definition, such as its kind or aliases. The kind is
    /// <see cref="AIToolKind.Read"/> unless it sets another one, because a tool without a kind is exposed only when
    /// the allow-list names it.
    /// </param>
    private static void AddLocalToolDefinition(
        IServiceCollection services,
        string registrationName,
        bool hidden = false,
        bool isSystemTool = false,
        Action<AIToolDefinitionEntry> configure = null)
    {
        services.Configure<AIToolDefinitionOptions>(options =>
        {
            // Every caller may use the test tools unless a test says otherwise. A permission every caller has, rather
            // than anonymous-safe, lets a test make the tool destructive.
            var entry = new AIToolDefinitionEntry(typeof(TestAIFunction))
            {
                Hidden = hidden,
                IsSystemTool = isSystemTool,
                Kind = AIToolKind.Read,
                AccessRule = AIToolAccessRule.ForPermission(TestAccessSubjects.Everyone()),
            };

            configure?.Invoke(entry);

            options.SetTool(registrationName, entry);
        });
    }

    /// <summary>
    /// Invokes the registered CrestApps list-tools handler.
    /// </summary>
    /// <param name="serviceProvider">The provider containing the registered handler.</param>
    /// <param name="requestServices">Optional request-scoped services.</param>
    /// <param name="cancellationToken">The cancellation token passed to the handler.</param>
    /// <returns>The list-tools result.</returns>
    private static async ValueTask<ListToolsResult> InvokeListToolsHandlerAsync(
        IServiceProvider serviceProvider,
        IServiceProvider requestServices = null,
        CancellationToken cancellationToken = default)
    {
        requestServices ??= serviceProvider;

        var options = serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        var handler = options.Handlers.ListToolsHandler;
        var server = new Mock<McpServer>();

        Assert.NotNull(handler);
        server.SetupGet(instance => instance.Services).Returns(requestServices);

        var request = new RequestContext<ListToolsRequestParams>(
            server.Object,
            new JsonRpcRequest
            {
                Method = RequestMethods.ToolsList,
                Id = new RequestId("1"),
            },
            new ListToolsRequestParams())
        {
            Services = requestServices,
        };

        return await handler(request, cancellationToken);
    }

    /// <summary>
    /// Invokes the registered CrestApps call-tool handler.
    /// </summary>
    /// <param name="serviceProvider">The provider containing the registered handler.</param>
    /// <param name="toolName">The name of the tool to invoke.</param>
    /// <param name="arguments">The arguments supplied with the call.</param>
    /// <param name="cancellationToken">The cancellation token passed to the handler.</param>
    /// <returns>The call-tool result.</returns>
    private static async ValueTask<CallToolResult> InvokeCallToolHandlerAsync(
        IServiceProvider serviceProvider,
        string toolName,
        IDictionary<string, JsonElement> arguments = null,
        CancellationToken cancellationToken = default)
    {
        var options = serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        var handler = options.Handlers.CallToolHandler;
        var server = new Mock<McpServer>();

        Assert.NotNull(handler);
        server.SetupGet(instance => instance.Services).Returns(serviceProvider);

        var request = new RequestContext<CallToolRequestParams>(
            server.Object,
            new JsonRpcRequest
            {
                Method = RequestMethods.ToolsCall,
                Id = new RequestId("1"),
            },
            new CallToolRequestParams
            {
                Name = toolName,
                Arguments = arguments,
            })
        {
            Services = serviceProvider,
        };

        return await handler(request, cancellationToken);
    }

    /// <summary>
    /// A completion service that records the context it was given and returns a fixed assistant reply.
    /// </summary>
    private sealed class RecordingCompletionService : IAICompletionService
    {
        private readonly string _response;

        public RecordingCompletionService(string response)
        {
            _response = response;
        }

        public AICompletionContext LastContext { get; private set; }

        public Task<ChatResponse> CompleteAsync(
            AIDeployment deployment,
            IEnumerable<ChatMessage> messages,
            AICompletionContext context,
            CancellationToken cancellationToken = default)
        {
            LastContext = context;

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _response)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> CompleteStreamingAsync(
            AIDeployment deployment,
            IEnumerable<ChatMessage> messages,
            AICompletionContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// An orchestrator that records whether it ran and streams a fixed response.
    /// </summary>
    private sealed class RecordingOrchestrator : IOrchestrator
    {
        private readonly string _response;

        public RecordingOrchestrator(string response)
        {
            _response = response;
        }

        public bool WasExecuted { get; private set; }

        public string Name => "recording";

        public async IAsyncEnumerable<ChatResponseUpdate> ExecuteStreamingAsync(
            OrchestrationContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;

            WasExecuted = true;

            yield return new ChatResponseUpdate(ChatRole.Assistant, _response);
        }
    }

    /// <summary>
    /// A tool that records the ambient invocation scope it observed while running.
    /// </summary>
    private sealed class ScopeProbeFunction : AIFunction
    {
        private static readonly JsonElement _schema = JsonSerializer.Deserialize<JsonElement>(
        """
        {
          "type": "object"
        }
        """);

        private readonly string _name;

        public ScopeProbeFunction(string name)
        {
            _name = name;
        }

        public bool SawScope { get; private set; }

        public int? ObservedAgentDepth { get; private set; }

        public override string Name => _name;

        public override string Description => "Records the ambient invocation scope.";

        public override JsonElement JsonSchema => _schema;

        protected override ValueTask<object> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            var context = AIInvocationScope.Current;

            SawScope = context is not null;
            ObservedAgentDepth = context?.AgentInvocationDepth;

            return ValueTask.FromResult<object>(string.Empty);
        }
    }

    private sealed class TestToolInstanceSource : IAIToolInstanceSource
    {
        /// <summary>
        /// Creates a function whose name mirrors the instance name so tests can assert on it.
        /// </summary>
        /// <param name="instance">The configured instance.</param>
        /// <returns>The produced function.</returns>
        public AITool CreateTool(AIToolInstance instance)
        {
            return new TestAIFunction(instance.Name);
        }
    }

    private sealed class FunctionNameToolInstanceSource : IAIToolInstanceSource
    {
        /// <summary>
        /// Creates a function named the way the real sources name it, from the instance's function name.
        /// </summary>
        /// <param name="instance">The configured instance.</param>
        /// <returns>The produced function.</returns>
        public AITool CreateTool(AIToolInstance instance)
        {
            return new TestAIFunction(instance.GetFunctionName());
        }
    }

    private sealed class CountingAIFunction : AIFunction
    {
        private readonly string _name;
        private int _callCount;

        public CountingAIFunction(string name)
        {
            _name = name;
        }

        public int CallCount => _callCount;

        public override string Name => _name;

        public override string Description => "Counts its calls.";

        public override JsonElement JsonSchema { get; } = JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}""");

        protected override ValueTask<object> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);

            return ValueTask.FromResult<object>("ran");
        }
    }

    private sealed class TestAIFunction : AIFunction
    {
        private static readonly JsonElement _defaultSchema = JsonSerializer.Deserialize<JsonElement>(
        """
        {
          "type": "object"
        }
        """);

        private readonly string _description;
        private readonly JsonElement _jsonSchema;
        private readonly string _name;
        private readonly object _result;

        /// <summary>
        /// Initializes a test AI function.
        /// </summary>
        /// <param name="name">The protocol tool name.</param>
        /// <param name="description">The protocol tool description.</param>
        /// <param name="jsonSchema">The protocol input schema.</param>
        /// <param name="result">The value the invocation returns.</param>
        public TestAIFunction(
            string name,
            string description = "Test description",
            JsonElement? jsonSchema = null,
            object result = null)
        {
            _name = name;
            _description = description;
            _jsonSchema = jsonSchema ?? _defaultSchema;
            _result = result ?? string.Empty;
        }

        /// <summary>
        /// Gets the tool name.
        /// </summary>
        public override string Name => _name;

        /// <summary>
        /// Gets the tool description.
        /// </summary>
        public override string Description => _description;

        /// <summary>
        /// Gets the tool schema.
        /// </summary>
        public override JsonElement JsonSchema => _jsonSchema;

        /// <summary>
        /// Invokes the test tool.
        /// </summary>
        /// <param name="arguments">The function arguments.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The configured result.</returns>
        protected override ValueTask<object> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(_result);
        }
    }
}
