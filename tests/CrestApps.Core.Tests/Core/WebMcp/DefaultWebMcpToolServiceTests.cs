using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.WebMcp;
using CrestApps.Core.AI.WebMcp.Models;
using CrestApps.Core.AI.WebMcp.Services;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.WebMcp;

public sealed class DefaultWebMcpToolServiceTests
{
    private static readonly ClaimsPrincipal _user = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "Test"));

    [Fact]
    public async Task GetToolsAsync_ListsNothingByDefault()
    {
        var service = CreateService(new WebMcpOptions());

        var tools = await service.GetToolsAsync(_user, TestContext.Current.CancellationToken);

        Assert.Empty(tools);
    }

    [Fact]
    public async Task GetToolsAsync_ListsTheAllowedTools()
    {
        var service = CreateService(new WebMcpOptions
        {
            Tools = [EchoTestTool.TheName],
        });

        var tools = await service.GetToolsAsync(_user, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        Assert.Equal(EchoTestTool.TheName, tool.Name);
        Assert.Equal("Echo", tool.Title);
        Assert.Equal("Answers the text it receives.", tool.Description);
        Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
    }

    [Fact]
    public async Task GetToolsAsync_MatchesTheAllowListWithoutCaringForCase()
    {
        var service = CreateService(new WebMcpOptions
        {
            Tools = ["ECHO_TOOL", "  ", null],
        });

        var tools = await service.GetToolsAsync(_user, TestContext.Current.CancellationToken);

        Assert.Equal([EchoTestTool.TheName], tools.Select(tool => tool.Name));
    }

    [Fact]
    public async Task GetToolsAsync_NeverListsSystemOrHiddenTools_EvenWhenExposingAll()
    {
        var service = CreateService(new WebMcpOptions
        {
            ExposeAllTools = true,

            // The test tools declare no kind, so they are named to be given.
            Tools = [SystemTestTool.TheName, HiddenTestTool.TheName, EchoTestTool.TheName, FailingTestTool.TheName, ServicesProbeTestTool.TheName],
        });

        var tools = await service.GetToolsAsync(_user, TestContext.Current.CancellationToken);

        Assert.Equal(
            [EchoTestTool.TheName, FailingTestTool.TheName, ServicesProbeTestTool.TheName],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task GetToolsAsync_LeavesOutToolsTheUserMayNotUse()
    {
        var visitor = new ClaimsPrincipal(new ClaimsIdentity());
        var service = CreateService(
            new WebMcpOptions
            {
                ExposeAllTools = true,
                Tools = [EchoTestTool.TheName, FailingTestTool.TheName],
            },
            configure: services => services.AddCoreAITool<FailingTestTool>(FailingTestTool.TheName).WithTitle("Fails").RequireSignedInUser().Selectable());

        var tools = await service.GetToolsAsync(visitor, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(tools, tool => tool.Name == FailingTestTool.TheName);
        Assert.Contains(tools, tool => tool.Name == EchoTestTool.TheName);
    }

    [Fact]
    public async Task GetToolsAsync_ListsAllowedToolInstances()
    {
        var instance = CreateInstance();
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = ["docs"],
            },
            configure: services => AddToolInstance(services, instance));

        var tools = await service.GetToolsAsync(_user, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        Assert.Equal(instance.GetFunctionName(), tool.Name);
        Assert.Equal("docs", tool.Title);
    }

    [Fact]
    public async Task InvokeAsync_CallsAnAllowedToolWithTheArguments()
    {
        var service = CreateService(new WebMcpOptions
        {
            Tools = [EchoTestTool.TheName],
        });

        var result = await service.InvokeAsync(
            _user,
            EchoTestTool.TheName,
            new Dictionary<string, object>
            {
                ["text"] = "hi",
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(WebMcpToolInvocationStatus.Succeeded, result.Status);
        Assert.False(result.IsError);
        Assert.Equal("echo: hi", result.Text);
    }

    [Fact]
    public async Task InvokeAsync_GivesTheToolTheRequestServices()
    {
        var service = CreateService(new WebMcpOptions
        {
            Tools = [ServicesProbeTestTool.TheName],
        });

        var result = await service.InvokeAsync(_user, ServicesProbeTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Equal("services", result.Text);
    }

    [Fact]
    public async Task GetToolsAsync_LeavesOutAToolWithoutAnAccessRule()
    {
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = [EchoTestTool.TheName, AccessRuleTestTool.TheName],
            },
            services =>
            {
                services.PostConfigure<AIToolDefinitionOptions>(definitions => definitions.Tools[EchoTestTool.TheName].AccessRule = null);
                services.AddAccessRuleTestTool(signedIn: true).Selectable();
            });

        var tools = await service.GetToolsAsync(_user, TestContext.Current.CancellationToken);
        var result = await service.InvokeAsync(_user, EchoTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Equal([AccessRuleTestTool.TheName], tools.Select(tool => tool.Name));
        Assert.Equal(WebMcpToolInvocationResult.NotFound().Status, result.Status);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task InvokeAsync_ChecksTheAccessRuleOfTheTool(bool signedIn, int runs)
    {
        var tool = new AccessRuleTestTool();
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = [AccessRuleTestTool.TheName],
            },
            services =>
            {
                services.AddAccessRuleTestTool(signedIn).Selectable();
                services.AddSingleton(tool);
            });

        // The call is decided for the user it is given, who is also the caller the tool reads.
        var caller = signedIn ? _user : new ClaimsPrincipal(new ClaimsIdentity());

        await service.InvokeAsync(caller, AccessRuleTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Equal(runs, tool.CallCount);
    }

    [Fact]
    public async Task GetToolsAsync_AndInvokeAsync_LeaveOutAToolTheGateDoesNotOfferToTheUser()
    {
        var tool = new AccessRuleTestTool();
        var visitor = new ClaimsPrincipal(new ClaimsIdentity());
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = [AccessRuleTestTool.TheName],
            },
            services =>
            {
                services.AddAccessRuleTestTool(signedIn: false).Selectable();
                services.AddSingleton(tool);
            });

        var tools = await service.GetToolsAsync(visitor, TestContext.Current.CancellationToken);
        var result = await service.InvokeAsync(visitor, AccessRuleTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Empty(tools);
        Assert.Equal(WebMcpToolInvocationStatus.NotFound, result.Status);
        Assert.Equal(0, tool.CallCount);
    }

    [Theory]
    [InlineData("missing_tool")]
    [InlineData(SystemTestTool.TheName)]
    [InlineData(HiddenTestTool.TheName)]
    [InlineData(FailingTestTool.TheName)]
    [InlineData("")]
    [InlineData(null)]
    public async Task InvokeAsync_AnswersNotFoundForToolsThatAreNotGiven(string name)
    {
        var service = CreateService(new WebMcpOptions
        {
            Tools = [EchoTestTool.TheName, SystemTestTool.TheName, HiddenTestTool.TheName],
        });

        var result = await service.InvokeAsync(_user, name, null, TestContext.Current.CancellationToken);

        Assert.Equal(WebMcpToolInvocationStatus.NotFound, result.Status);
        Assert.True(result.IsError);
    }

    [Fact]
    public async Task InvokeAsync_AnswersNotFoundWhenTheUserMayNotUseTheTool()
    {
        var visitor = new ClaimsPrincipal(new ClaimsIdentity());
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = [EchoTestTool.TheName],
            },
            configure: services => services.AddCoreAITool<EchoTestTool>(EchoTestTool.TheName).WithTitle("Echo").RequireSignedInUser().Selectable());

        var result = await service.InvokeAsync(visitor, EchoTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Equal(WebMcpToolInvocationStatus.NotFound, result.Status);
    }

    /// <summary>
    /// Verifies that WebMCP gives and calls the tools the access gate lets the user use, as the MCP server does: the
    /// rules for picking a tool in an editor (<see cref="IAIToolAccessEvaluator"/>) do not decide at run time.
    /// </summary>
    [Fact]
    public async Task GetToolsAsync_AndInvokeAsync_AreDecidedByTheGate_NotByThePickingRules()
    {
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = [EchoTestTool.TheName],
            },
            authorize: _ => false);

        var tools = await service.GetToolsAsync(_user, TestContext.Current.CancellationToken);
        var result = await service.InvokeAsync(_user, EchoTestTool.TheName, new Dictionary<string, object> { ["text"] = "hi" }, TestContext.Current.CancellationToken);

        Assert.Contains(tools, tool => tool.Name == EchoTestTool.TheName);
        Assert.Equal(WebMcpToolInvocationStatus.Succeeded, result.Status);
    }

    [Fact]
    public async Task InvokeAsync_HidesTheDetailsOfAFailure()
    {
        var service = CreateService(new WebMcpOptions
        {
            Tools = [FailingTestTool.TheName],
        });

        var result = await service.InvokeAsync(_user, FailingTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Equal(WebMcpToolInvocationStatus.Failed, result.Status);
        Assert.True(result.IsError);
        Assert.DoesNotContain("Secret", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_CallsAnAllowedToolInstance()
    {
        var instance = CreateInstance();
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = ["docs"],
            },
            configure: services => AddToolInstance(services, instance));

        var result = await service.InvokeAsync(_user, instance.GetFunctionName(), null, TestContext.Current.CancellationToken);

        Assert.Equal(WebMcpToolInvocationStatus.Succeeded, result.Status);
        Assert.Equal("instance answer", result.Text);
    }

    [Fact]
    public async Task Methods_RequireAUser()
    {
        var service = CreateService(new WebMcpOptions());

        await Assert.ThrowsAsync<ArgumentNullException>(() => service.InvokeAsync(null, EchoTestTool.TheName, null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => service.GetToolsAsync(null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetToolsAsync_ExposingAllTools_LeavesOutDestructiveSecurityAndKindlessToolsUnlessNamed()
    {
        var service = CreateService(
            new WebMcpOptions
            {
                ExposeAllTools = true,
                Tools = [SecurityKindTestTool.TheName],
            },
            configure: services =>
            {
                // They opt out of approvals, so only their kind decides whether ExposeAllTools gives them.
                services.AddCoreAITool<DestructiveKindTestTool>(DestructiveKindTestTool.TheName).AsDestructive().RequireApproval(false).RequirePermission(TestAccessSubjects.Everyone()).Selectable();
                services.AddCoreAITool<SecurityKindTestTool>(SecurityKindTestTool.TheName).AsSecurity().RequireApproval(false).RequirePermission(TestAccessSubjects.Everyone()).Selectable();
                services.AddCoreAITool<ReadKindTestTool>(ReadKindTestTool.TheName).AsRead().AnonymousSafe().Selectable();
            });

        var tools = await service.GetToolsAsync(_user, TestContext.Current.CancellationToken);
        var names = tools.Select(tool => tool.Name).ToList();

        Assert.DoesNotContain(DestructiveKindTestTool.TheName, names);
        Assert.Contains(SecurityKindTestTool.TheName, names);
        Assert.Contains(ReadKindTestTool.TheName, names);

        // A tool that declares no kind is given only when it is named, because nothing says what it does.
        Assert.DoesNotContain(EchoTestTool.TheName, names);

        var notGiven = await service.InvokeAsync(_user, DestructiveKindTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Equal(WebMcpToolInvocationStatus.NotFound, notGiven.Status);
    }

    [Fact]
    public async Task ATool_ThatRequiresAnApproval_IsNeverGiven_EvenWhenNamed()
    {
        // A browser agent calls the tool directly and cannot be asked for an approval.
        var service = CreateService(
            new WebMcpOptions
            {
                ExposeAllTools = true,
                Tools = [ReadKindTestTool.TheName],
            },
            configure: services => services.AddCoreAITool<ReadKindTestTool>(ReadKindTestTool.TheName).AsRead().RequireApproval().AnonymousSafe().Selectable());

        var names = (await service.GetToolsAsync(_user, TestContext.Current.CancellationToken)).Select(tool => tool.Name).ToList();
        var call = await service.InvokeAsync(_user, ReadKindTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(ReadKindTestTool.TheName, names);
        Assert.Equal(WebMcpToolInvocationStatus.NotFound, call.Status);
    }

    /// <summary>
    /// Verifies that a call is decided for the user it is given: a visitor is not offered a tool for signed-in users, so
    /// the call does not reach it and the agent is told the tool is not found, an error.
    /// </summary>
    [Theory]
    [InlineData(false, WebMcpToolInvocationStatus.NotFound)]
    [InlineData(true, WebMcpToolInvocationStatus.Succeeded)]
    public async Task InvokeAsync_IsDecidedForTheUserItIsGiven(bool signedIn, WebMcpToolInvocationStatus status)
    {
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = [AccessRuleTestTool.TheName],
            },
            services => services.AddAccessRuleTestTool(signedIn).Selectable());

        var caller = signedIn ? _user : new ClaimsPrincipal(new ClaimsIdentity());
        var result = await service.InvokeAsync(caller, AccessRuleTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Equal(status, result.Status);
        Assert.Equal(!signedIn, result.IsError);
    }

    [Fact]
    public async Task GetToolsAsync_DescribesTheKindOfATool()
    {
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = [EchoTestTool.TheName, DestructiveKindTestTool.TheName, ReadKindTestTool.TheName],
            },
            configure: services =>
            {
                services.AddCoreAITool<DestructiveKindTestTool>(DestructiveKindTestTool.TheName).AsDestructive().RequireApproval(false).RequirePermission(TestAccessSubjects.Everyone()).Selectable();
                services.AddCoreAITool<ReadKindTestTool>(ReadKindTestTool.TheName).AsRead().AnonymousSafe().Selectable();
            });

        var tools = (await service.GetToolsAsync(_user, TestContext.Current.CancellationToken)).ToDictionary(tool => tool.Name);

        Assert.Null(tools[EchoTestTool.TheName].Kind);
        Assert.Equal("destructive", tools[DestructiveKindTestTool.TheName].Kind);
        Assert.Equal("read", tools[ReadKindTestTool.TheName].Kind);
    }

    [Fact]
    public async Task GetToolsAsync_GivesARenamedToolWhenTheSettingsStillUseItsEarlierName()
    {
        var service = CreateService(
            new WebMcpOptions
            {
                Tools = ["old_read_tool"],
            },
            configure: services => services.AddCoreAITool<ReadKindTestTool>(ReadKindTestTool.TheName).WithAlias("old_read_tool", grantsAccess: true).AnonymousSafe().Selectable());

        var tool = Assert.Single(await service.GetToolsAsync(_user, TestContext.Current.CancellationToken));

        Assert.Equal(ReadKindTestTool.TheName, tool.Name);
    }

    [Fact]
    public async Task AToolInstance_IsNotGiven_UntilTheSettingsNameIt()
    {
        var instance = CreateInstance();
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone });

        var service = CreateService(new WebMcpOptions { Tools = ["another-tool"] }, configure: services => AddToolInstance(services, instance));

        Assert.Empty(await service.GetToolsAsync(_user, TestContext.Current.CancellationToken));
        Assert.Equal(WebMcpToolInvocationStatus.NotFound, (await service.InvokeAsync(_user, instance.GetFunctionName(), null, TestContext.Current.CancellationToken)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AToolInstance_IsGivenOnlyToTheUsersItsRuleLetsIn(bool signedIn)
    {
        var instance = CreateInstance();
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        var user = signedIn ? _user : new ClaimsPrincipal(new ClaimsIdentity());
        var service = CreateService(new WebMcpOptions { ExposeAllTools = true }, configure: services => AddToolInstance(services, instance));

        var tools = await service.GetToolsAsync(user, TestContext.Current.CancellationToken);

        Assert.Equal(signedIn, tools.Any(tool => tool.Name == instance.GetFunctionName()));

        if (signedIn)
        {
            Assert.Equal("read", tools.Single(tool => tool.Name == instance.GetFunctionName()).Kind);
        }
        else
        {
            Assert.Equal(WebMcpToolInvocationStatus.NotFound, (await service.InvokeAsync(user, instance.GetFunctionName(), null, TestContext.Current.CancellationToken)).Status);
        }
    }

    [Fact]
    public async Task TheToolsAUserMayNotUse_AreAuditedOnListAndCall()
    {
        var instance = CreateInstance();
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        var sink = new RecordingAIToolAuditSink();
        var visitor = new ClaimsPrincipal(new ClaimsIdentity());
        var service = CreateService(new WebMcpOptions { Tools = ["docs"] }, configure: services =>
        {
            AddToolInstance(services, instance);
            services.AddSingleton<IAIToolAuditSink>(sink);
        });

        await service.GetToolsAsync(visitor, TestContext.Current.CancellationToken);

        var offer = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.NotOffered, offer.Outcome);
        Assert.Equal(AIToolCallPath.WebMcp, offer.Path);
        Assert.Contains(instance.GetFunctionName(), offer.DeniedTools);

        await service.InvokeAsync(visitor, instance.GetFunctionName(), new Dictionary<string, object> { ["query"] = "cats" }, TestContext.Current.CancellationToken);

        // The refused call is recorded on the WebMCP path, with the arguments it was sent.
        var call = sink.Records[^1];
        Assert.Equal(AIToolAuditOutcome.Denied, call.Outcome);
        Assert.Equal(AIToolCallPath.WebMcp, call.Path);
        Assert.Equal(AIToolCallPath.WebMcp, call.EntryPath);
        Assert.Equal("cats", call.Arguments["query"]);
    }

    [Fact]
    public async Task AToolInstance_ThatNeedsAnApproval_OrHasNoRules_IsNeverGiven()
    {
        var instance = CreateInstance();
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone, RequiresApproval = true });

        var withoutRules = new AIToolInstance { ItemId = "instance-2", Name = "old-docs", Source = "test-source" };
        withoutRules.Put(new AIToolInstanceAccessMetadata());

        var service = CreateService(new WebMcpOptions { Tools = ["docs", "old-docs"] }, configure: services => AddToolInstance(services, instance, withoutRules));

        Assert.Empty(await service.GetToolsAsync(_user, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Verifies that a WebMCP call runs as the user it was offered to, not as whoever the request's user accessor
    /// holds, so the tool's own access check decides for the same principal as the offer.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_RunsTheToolAsTheUserItWasOfferedTo()
    {
        var accessor = TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "someone-else")], "Test")));
        var service = CreateService(
            new WebMcpOptions { Tools = [UserProbeTestTool.TheName] },
            services =>
            {
                services.AddSingleton(accessor);
                services.AddCoreAITool<UserProbeTestTool>(UserProbeTestTool.TheName).AnonymousSafe().Selectable();
            });

        var result = await service.InvokeAsync(_user, UserProbeTestTool.TheName, null, TestContext.Current.CancellationToken);

        Assert.Equal("user-1", result.Text);
        Assert.Equal("someone-else", accessor.User.FindFirst(ClaimTypes.NameIdentifier)?.Value);
    }

    private static AIToolInstance CreateInstance()
    {
        return new AIToolInstance
        {
            ItemId = "instance-1",
            Name = "docs",
            Source = "test-source",
        };
    }

    private static void AddToolInstance(IServiceCollection services, params AIToolInstance[] instances)
    {
        foreach (var instance in instances)
        {
            // Unless a test says otherwise, the instance is open to anyone, and its source reads data.
            if (!instance.TryGet<AIToolInstanceAccessMetadata>(out _))
            {
                instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone });
            }
        }

        foreach (var sourceName in instances.Select(instance => instance.Source).Distinct())
        {
            services.Configure<AIOptions>(options => options.AddToolInstanceSource(sourceName, entry => entry.Access = new AIToolInstanceSourceAccess
            {
                MinimumKind = AIToolKind.Read,
                AllowsAnyone = true,
            }));

            var source = new Mock<IAIToolInstanceSource>();

            source
                .Setup(s => s.CreateTool(It.IsAny<AIToolInstance>()))
                .Returns((AIToolInstance instance) => AIFunctionFactory.Create(() => "instance answer", instance.GetFunctionName(), "Searches the docs."));

            services.AddKeyedSingleton(sourceName, source.Object);
        }

        var catalog = new Mock<INamedCatalog<AIToolInstance>>();

        catalog
            .Setup(c => c.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(instances.ToList());

        services.AddSingleton(catalog.Object);
    }

    private static DefaultWebMcpToolService CreateService(
        WebMcpOptions options,
        Action<IServiceCollection> configure = null,
        Func<string, bool> authorize = null)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();

        // Every caller may use the test tools. A test of the rule itself takes it away in its configure delegate.
        services.AddCoreAITool<EchoTestTool>(EchoTestTool.TheName)
            .WithTitle("Echo")
            .AnonymousSafe()
            .Selectable();
        services.AddCoreAITool<FailingTestTool>(FailingTestTool.TheName)
            .WithTitle("Fails")
            .AnonymousSafe()
            .Selectable();
        services.AddCoreAITool<ServicesProbeTestTool>(ServicesProbeTestTool.TheName)
            .WithTitle("Services probe")
            .AnonymousSafe()
            .Selectable();
        services.AddCoreAITool<SystemTestTool>(SystemTestTool.TheName).AnonymousSafe();
        services.AddCoreAITool<HiddenTestTool>(HiddenTestTool.TheName)
            .AnonymousSafe()
            .Selectable()
            .Hidden();

        configure?.Invoke(services);

        // The application's picking rules are registered, as in a host, so a test can show that WebMCP does not ask them.
        var evaluator = new Mock<IAIToolAccessEvaluator>();

        evaluator
            .Setup(e => e.IsAuthorizedAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<string>()))
            .ReturnsAsync((ClaimsPrincipal _, string name) => authorize?.Invoke(name) ?? true);

        services.AddSingleton(evaluator.Object);

        var provider = services.BuildServiceProvider();

        var monitor = new Mock<IOptionsMonitor<WebMcpOptions>>();

        monitor
            .SetupGet(m => m.CurrentValue)
            .Returns(options);

        return new DefaultWebMcpToolService(
            provider,
            provider.GetRequiredService<IOptions<AIToolDefinitionOptions>>(),
            monitor.Object,
            NullLogger<DefaultWebMcpToolService>.Instance);
    }
}
