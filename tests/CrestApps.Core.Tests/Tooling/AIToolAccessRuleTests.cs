using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

public sealed class AIToolAccessRuleTests
{
    private const string ToolName = "test_tool";

    public enum Caller
    {
        Nobody,
        Visitor,
        SignedIn,
        Editor,
    }

    [Fact]
    public void TheBuilderMethods_SetTheRule()
    {
        var requirement = new RoleRequirement("Editor");
        var options = CreateOptions(services =>
        {
            services.AddCoreAITool<RecordingTool>("safe").AnonymousSafe();
            services.AddCoreAITool<RecordingTool>("permission").RequirePermission(requirement);
            services.AddCoreAITool<RecordingTool>("policy").RequirePolicy<InvoicePolicy>();
            services.AddCoreAITool<RecordingTool>("none");
        });

        Assert.True(options.Tools["safe"].AccessRule.IsAnonymousSafe);

        Assert.Same(requirement, options.Tools["permission"].AccessRule.Requirement);
        Assert.False(options.Tools["permission"].AccessRule.IsAnonymousSafe);

        Assert.Equal(typeof(InvoicePolicy), options.Tools["policy"].AccessRule.PolicyType);
        Assert.False(options.Tools["policy"].AccessRule.IsAnonymousSafe);

        Assert.Null(options.Tools["none"].AccessRule);
    }

    [Fact]
    public void DeclaringTwoRules_Throws()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddCoreAITool<RecordingTool>("a").AnonymousSafe().RequirePermission(new RoleRequirement("Editor")));
        Assert.Throws<InvalidOperationException>(() => services.AddCoreAITool<RecordingTool>("b").RequirePermission(new RoleRequirement("Editor")).RequirePolicy<InvoicePolicy>());

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddCoreAITool<RecordingTool>("c").AnonymousSafe().AnonymousSafe());

        Assert.Contains("'c'", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AIToolKind.Destructive)]
    [InlineData(AIToolKind.Security)]
    public void ADestructiveOrSecurityTool_CannotBeAnonymousSafe_WhicheverIsSetFirst(AIToolKind kind)
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddCoreAITool<RecordingTool>("kind_first").WithKind(kind).AnonymousSafe());

        Assert.Contains("'kind_first'", exception.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => services.AddCoreAITool<RecordingTool>("rule_first").AnonymousSafe().WithKind(kind));
    }

    [Fact]
    public void ADestructiveTool_MayNeedAPermissionOrAPolicy()
    {
        var options = CreateOptions(services =>
        {
            services.AddCoreAITool<RecordingTool>("permission").AsDestructive().RequirePermission(new RoleRequirement("Editor"));
            services.AddCoreAITool<RecordingTool>("policy").RequirePolicy<InvoicePolicy>().AsSecurity();
        });

        Assert.Empty(options.GetToolsWithoutAccessRule());
    }

    [Fact]
    public void GetToolsWithoutAccessRule_NamesTheToolsThatDeclareNothing()
    {
        var options = CreateOptions(services =>
        {
            services.AddCoreAITool<RecordingTool>("zebra");
            services.AddCoreAITool<RecordingTool>("safe").AnonymousSafe();
            services.AddCoreAITool<RecordingTool>("Apple");
        });

        Assert.Equal(["Apple", "zebra"], options.GetToolsWithoutAccessRule());
    }

    [Theory]
    [InlineData(Caller.Nobody)]
    [InlineData(Caller.Visitor)]
    [InlineData(Caller.SignedIn)]
    public async Task AnAnonymousSafeTool_RunsForEveryCaller(Caller caller)
    {
        var call = await InvokeAsync(services => services.AddCoreAITool<RecordingTool>(ToolName).AnonymousSafe(), caller);

        Assert.True(call.ToolRan);
        Assert.Equal("ran", call.Result);
    }

    [Theory]
    [InlineData(Caller.Nobody, false)]
    [InlineData(Caller.Visitor, false)]
    [InlineData(Caller.SignedIn, false)]
    [InlineData(Caller.Editor, true)]
    public async Task AToolThatNeedsAPermission_RunsOnlyForACallerWhoHasIt(Caller caller, bool runs)
    {
        var call = await InvokeAsync(services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePermission(new RoleRequirement("Editor")), caller);

        Assert.Equal(runs, call.ToolRan);

        if (!runs)
        {
            Assert.Contains("was not run", Assert.IsType<string>(call.Result), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(Caller.Nobody, true)]
    [InlineData(Caller.Visitor, true)]
    [InlineData(Caller.SignedIn, true)]
    public async Task APermissionTheApplicationGrantsToVisitors_LetsAVisitorCallTheTool_AndACallNobodyIsNamedForIsAVisitors(Caller caller, bool runs)
    {
        // The authorization service decides, as when a permission is granted to a role every visitor has.
        var call = await InvokeAsync(
            services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePermission(new AssertionRequirement(_ => true)),
            caller);

        Assert.Equal(runs, call.ToolRan);
    }

    [Theory]
    [InlineData(Caller.Nobody)]
    [InlineData(Caller.Visitor)]
    public async Task APolicyThatAllowsEveryCall_StillDoesNotOpenItsToolToACallerWhoIsNotSignedIn(Caller caller)
    {
        var call = await InvokeAsync(
            services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePolicy<AllowingPolicy>(),
            caller);

        Assert.False(call.ToolRan);
    }

    [Theory]
    [InlineData(Caller.Nobody, "mine", false, false)]
    [InlineData(Caller.Visitor, "mine", false, false)]
    [InlineData(Caller.SignedIn, "theirs", true, false)]
    [InlineData(Caller.SignedIn, "missing", true, false)]
    [InlineData(Caller.SignedIn, "mine", true, true)]
    public async Task AToolThatNeedsAPolicy_AsksItAboutEachCallOfASignedInCaller(Caller caller, string invoice, bool asked, bool runs)
    {
        var call = await InvokeAsync(
            services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePolicy<InvoicePolicy>(),
            caller,
            new AIFunctionArguments { ["invoice"] = invoice });

        Assert.Equal(asked, call.Invoices.WasAsked);
        Assert.Equal(runs, call.ToolRan);
    }

    [Fact]
    public async Task ARefusal_ReadsTheSameForARecordThatIsMissingAndOneTheCallerMayNotSee()
    {
        var theirs = await InvokeAsync(
            services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePolicy<InvoicePolicy>(),
            Caller.SignedIn,
            new AIFunctionArguments { ["invoice"] = "theirs" });
        var missing = await InvokeAsync(
            services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePolicy<InvoicePolicy>(),
            Caller.SignedIn,
            new AIFunctionArguments { ["invoice"] = "missing" });

        Assert.Equal(theirs.Result, missing.Result);
        Assert.Contains(InvoicePolicy.Reason, Assert.IsType<string>(theirs.Result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRecordThePolicyLoaded_ReachesTheTool_AndTheRestOfTheContextIsKept()
    {
        var arguments = new AIFunctionArguments
        {
            ["invoice"] = "mine",
            Context = new Dictionary<object, object> { [AIToolInvocation.CallIdContextKey] = "call-1" },
        };

        var call = await InvokeAsync(services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePolicy<InvoicePolicy>(), Caller.SignedIn, arguments);

        Assert.Same(call.Invoices.Mine, call.Record);
        Assert.Equal("call-1", call.CallId);
    }

    [Fact]
    public async Task ARecordAnotherToolWasAuthorizedFor_IsNotPassedOn()
    {
        var arguments = new AIFunctionArguments();

        arguments.SetAuthorizedRecord(new Invoice("someone else's"));

        var call = await InvokeAsync(services => services.AddCoreAITool<RecordingTool>(ToolName).AnonymousSafe(), Caller.Visitor, arguments);

        Assert.True(call.ToolRan);
        Assert.Null(call.Record);
    }

    [Fact]
    public void GetAuthorizedRecord_WithoutARecordOfThatType_IsNull()
    {
        var arguments = new AIFunctionArguments();

        Assert.Null(arguments.GetAuthorizedRecord<Invoice>());

        arguments.SetAuthorizedRecord("not an invoice");

        Assert.Null(arguments.GetAuthorizedRecord<Invoice>());
    }

    [Fact]
    public async Task CallsThatRunAtTheSameTime_EachGetTheirOwnRecord()
    {
        using var provider = CreateProvider(services => services.AddCoreAITool<WaitingTool>(WaitingTool.TheName).RequirePolicy<NamedInvoicePolicy>());
        using var scope = provider.CreateScope();

        provider.GetRequiredService<IUserAccessor>().User = CreateUser(Caller.SignedIn);

        var model = new Mock<IChatClient>();

        model
            .SetupSequence(client => client.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("call-1", WaitingTool.TheName, new Dictionary<string, object> { ["invoice"] = "first" }),
                new FunctionCallContent("call-2", WaitingTool.TheName, new Dictionary<string, object> { ["invoice"] = "second" }),
            ])))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));

        using var client = new ChatClientBuilder(model.Object)
            .UseFunctionInvocation(configure: invocation => invocation.AllowConcurrentInvocation = true)
            .Build(scope.ServiceProvider);

        var response = await client.GetResponseAsync(
            "Read both invoices.",
            new ChatOptions { Tools = [provider.GetRequiredKeyedService<AITool>(WaitingTool.TheName)] },
            TestContext.Current.CancellationToken);

        var results = response.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToList();

        // The tool answers only once both calls are inside it, so the two checks have both stored their record by then.
        Assert.Equal("first", results.Single(result => result.CallId == "call-1").Result?.ToString());
        Assert.Equal("second", results.Single(result => result.CallId == "call-2").Result?.ToString());
    }

    [Theory]
    [InlineData(Caller.Nobody)]
    [InlineData(Caller.Visitor)]
    [InlineData(Caller.Editor)]
    public async Task AToolWithoutARule_IsRefused_WhateverTheHostSets(Caller caller)
    {
        var byDefault = await InvokeAsync(services => services.AddCoreAITool<RecordingTool>(ToolName), caller);

        Assert.False(byDefault.ToolRan);
        Assert.Contains("was not run", Assert.IsType<string>(byDefault.Result), StringComparison.Ordinal);

        var optedOut = await InvokeAsync(
            services =>
            {
                services.AddCoreAITool<RecordingTool>(ToolName);
#pragma warning disable CS0618 // The obsolete switch no longer turns the rule requirement off.
                services.Configure<AIToolDefinitionOptions>(options => options.RequireAccessRules = false);
#pragma warning restore CS0618
            },
            caller);

        Assert.False(optedOut.ToolRan);
    }

    [Fact]
    public async Task AToolWithoutADefinition_IsRefused()
    {
        var call = await InvokeAsync(services => services.AddCoreAIToolServices<RecordingTool>(ToolName), Caller.Editor);

        Assert.False(call.ToolRan);
    }

    [Fact]
    public async Task AHost_CanReplaceTheRuleOfAToolAnotherLibraryRegistered()
    {
        var call = await InvokeAsync(
            services =>
            {
                // Post-configured, so it does not matter whether the library registers the tool before or after.
                services.PostConfigure<AIToolDefinitionOptions>(options =>
                    options.Tools[ToolName].AccessRule = AIToolAccessRule.ForPermission(new RoleRequirement("Editor")));
                services.AddCoreAITool<RecordingTool>(ToolName).AnonymousSafe();
            },
            Caller.SignedIn);

        Assert.False(call.ToolRan);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHost_CanReplaceTheDecision(bool registerFirst)
    {
        var call = await InvokeAsync(
            services =>
            {
                if (registerFirst)
                {
                    services.AddScoped<IAIToolAccessGate, AllowingGate>();
                }

                services.AddCoreAITool<RecordingTool>(ToolName).RequirePermission(new RoleRequirement("Editor"));

                if (!registerFirst)
                {
                    services.AddScoped<IAIToolAccessGate, AllowingGate>();
                }
            },
            Caller.Nobody);

        Assert.True(call.ToolRan);
    }

    [Fact]
    public async Task AnAuthorizerAHostStillRegisters_CannotLetThroughACallTheGateRefuses()
    {
        // The gate is the one decision for offering and calling; an obsolete authorizer cannot let a call through.
        var call = await InvokeAsync(
            services =>
            {
#pragma warning disable CS0618 // The obsolete authorizer is what this test registers.
                services.AddScoped<IAIToolCallAuthorizer, AllowingAuthorizer>();
#pragma warning restore CS0618
                services.AddCoreAITool<RecordingTool>(ToolName).RequirePermission(new RoleRequirement("Editor"));
            },
            Caller.SignedIn);

        Assert.False(call.ToolRan);
    }

    [Fact]
    public async Task ACallWithoutServices_IsRefused()
    {
        using var provider = CreateProvider(services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePermission(new RoleRequirement("Editor")));

        provider.GetRequiredService<IUserAccessor>().User = CreateUser(Caller.Editor);

        var tool = Assert.IsAssignableFrom<AIFunction>(provider.GetRequiredKeyedService<AITool>(ToolName));
        var result = await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Contains("was not run", Assert.IsType<string>(result), StringComparison.Ordinal);
        Assert.False(provider.GetRequiredService<RecordingTool>().Ran);
    }

    [Fact]
    public async Task AnAnonymousSafeTool_RunsWithoutServices()
    {
        using var provider = CreateProvider(services => services.AddCoreAITool<RecordingTool>(ToolName).AnonymousSafe());

        var tool = Assert.IsAssignableFrom<AIFunction>(provider.GetRequiredKeyedService<AITool>(ToolName));

        Assert.Equal("ran", await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task APolicyThatFails_RefusesTheCall_WithoutItsMessage()
    {
        var call = await InvokeAsync(services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePolicy<FailingPolicy>(), Caller.Editor);

        Assert.False(call.ToolRan);
        Assert.DoesNotContain(FailingPolicy.Secret, Assert.IsType<string>(call.Result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledCheck_StaysACancellation()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeAsync(
            services => services.AddCoreAITool<RecordingTool>(ToolName).RequirePolicy<CancelledPolicy>(),
            Caller.Editor,
            cancellationToken: source.Token));
    }

    [Fact]
    public void TheCheckedTool_LooksLikeTheToolToTheModel()
    {
        using var provider = CreateProvider(services => services.AddCoreAITool<RecordingTool>(ToolName).AnonymousSafe());

        var inner = provider.GetRequiredService<RecordingTool>();
        var tool = Assert.IsAssignableFrom<AIFunction>(provider.GetRequiredKeyedService<AITool>(ToolName));

        Assert.Equal(inner.Name, tool.Name);
        Assert.Equal(inner.Description, tool.Description);
        Assert.Equal(inner.JsonSchema.GetRawText(), tool.JsonSchema.GetRawText());
        Assert.Same(inner, tool.GetService<RecordingTool>());
        Assert.Same(tool, provider.GetRequiredKeyedService<AITool>(ToolName));
    }

    [Fact]
    public void AToolThatIsNotAFunction_IsLeftOut_WhenItNeedsACheck()
    {
        using var provider = CreateProvider(services =>
        {
            services.AddCoreAITool<HostedTool>("safe").AnonymousSafe();
            services.AddCoreAITool<HostedTool>("permission").RequirePermission(new RoleRequirement("Editor"));
            services.AddCoreAITool<HostedTool>("none");
        });

        Assert.IsType<HostedTool>(provider.GetKeyedService<AITool>("safe"));
        Assert.Null(provider.GetKeyedService<AITool>("none"));
        Assert.Null(provider.GetKeyedService<AITool>("permission"));
    }

    private static AIToolDefinitionOptions CreateOptions(Action<IServiceCollection> configure)
    {
        using var provider = CreateProvider(configure);

        return provider.GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value;
    }

    private static ServiceProvider CreateProvider(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton<IAuthorizationHandler, RoleHandler>();
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddSingleton<IUserAccessor, UserAccessor>();
        services.AddScoped<InvoiceStore>();

        configure(services);

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<Call> InvokeAsync(
        Action<IServiceCollection> configure,
        Caller caller,
        AIFunctionArguments arguments = null,
        CancellationToken? cancellationToken = null)
    {
        using var provider = CreateProvider(configure);
        using var scope = provider.CreateScope();

        provider.GetRequiredService<IUserAccessor>().User = CreateUser(caller);

        arguments ??= [];
        arguments.Services = scope.ServiceProvider;

        var tool = Assert.IsAssignableFrom<AIFunction>(scope.ServiceProvider.GetRequiredKeyedService<AITool>(ToolName));
        var result = await AIToolInvocation.InvokeAsync(tool, arguments, "test", cancellationToken ?? TestContext.Current.CancellationToken);
        var inner = provider.GetRequiredService<RecordingTool>();

        return new Call(inner.Ran, result, inner.Record, inner.CallId, scope.ServiceProvider.GetRequiredService<InvoiceStore>());
    }

    private static ClaimsPrincipal CreateUser(Caller caller)
    {
        return caller switch
        {
            Caller.Nobody => null,
            Caller.Visitor => new ClaimsPrincipal(new ClaimsIdentity()),
            Caller.SignedIn => new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")),
            Caller.Editor => new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ed"), new Claim(ClaimTypes.Role, "Editor")], "test")),
            _ => throw new ArgumentOutOfRangeException(nameof(caller)),
        };
    }

    private sealed record Call(bool ToolRan, object Result, Invoice Record, string CallId, InvoiceStore Invoices);

    private sealed record Invoice(string Name);

    private sealed record RoleRequirement(string Role) : IAuthorizationRequirement;

    private sealed class RoleHandler : AuthorizationHandler<RoleRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, RoleRequirement requirement)
        {
            if (context.User.IsInRole(requirement.Role))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class InvoiceStore
    {
        public Invoice Mine { get; } = new("mine");

        public bool WasAsked { get; private set; }

        public Invoice Find(string name)
        {
            WasAsked = true;

            return name switch
            {
                "mine" => Mine,
                "theirs" => new Invoice("theirs"),
                _ => null,
            };
        }
    }

    private sealed class InvoicePolicy : IAIToolAccessPolicy
    {
        public const string Reason = "The user has no invoice with that name.";

        private readonly InvoiceStore _store;

        public InvoicePolicy(InvoiceStore store)
        {
            _store = store;
        }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            var invoice = _store.Find(context.Arguments["invoice"] as string);

            return ValueTask.FromResult(invoice == _store.Mine
                ? AIToolAccessDecision.Allow(invoice)
                : AIToolAccessDecision.Refuse(Reason));
        }
    }

    private sealed class NamedInvoicePolicy : IAIToolAccessPolicy
    {
        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(AIToolAccessDecision.Allow(new Invoice(context.Arguments["invoice"]?.ToString())));
        }
    }

    private sealed class AllowingPolicy : IAIToolAccessPolicy
    {
        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    private sealed class FailingPolicy : IAIToolAccessPolicy
    {
        public const string Secret = "Secret connection string.";

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException(Secret);
        }
    }

    private sealed class CancelledPolicy : IAIToolAccessPolicy
    {
        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AnAuthorizerAHostStillRegisters_IsAskedAfterTheGate_AndBothMustAllow(bool authorizerAllows, bool runs)
    {
        // A host that registered its own authorizer meant to refuse some calls: ignoring it would let them through.
        var call = await InvokeAsync(
            services =>
            {
#pragma warning disable CS0618 // The obsolete authorizer is what this test registers.
                services.AddSingleton<IAIToolCallAuthorizer>(new FixedAuthorizer(authorizerAllows));
#pragma warning restore CS0618
                services.AddCoreAITool<RecordingTool>(ToolName).RequirePermission(new RoleRequirement("Editor"));
            },
            Caller.Editor);

        Assert.Equal(runs, call.ToolRan);
    }

#pragma warning disable CS0618 // The obsolete authorizer is what a test registers.
    private sealed class FixedAuthorizer : IAIToolCallAuthorizer
    {
        private readonly bool _allows;

        public FixedAuthorizer(bool allows)
        {
            _allows = allows;
        }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(_allows ? AIToolAccessDecision.Allow() : AIToolAccessDecision.Refuse());
        }
    }

    private sealed class AllowingAuthorizer : IAIToolCallAuthorizer
    {
        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }
#pragma warning restore CS0618

    private sealed class AllowingGate : IAIToolAccessGate
    {
        public ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(true);
        }

        public ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    private sealed class HostedTool : AITool;

    /// <summary>
    /// Answers the name of the record it was authorized for, once two calls of it are running.
    /// </summary>
    private sealed class WaitingTool : AIFunction
    {
        public const string TheName = "waiting_tool";

        private readonly TaskCompletionSource _bothRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;

        public override string Name => TheName;

        protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _running) == 2)
            {
                _bothRunning.SetResult();
            }

            await _bothRunning.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            return arguments.GetAuthorizedRecord<Invoice>()?.Name;
        }
    }

    private sealed class RecordingTool : AIFunction
    {
        public bool Ran { get; private set; }

        public Invoice Record { get; private set; }

        public string CallId { get; private set; }

        public override string Name => ToolName;

        public override string Description => "Records that it ran.";

        protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Ran = true;
            Record = arguments.GetAuthorizedRecord<Invoice>();
            CallId = AIToolInvocation.GetCallId(arguments);

            return ValueTask.FromResult<object>("ran");
        }
    }
}
