using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Tooling;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Tests.Tooling;

public sealed class AIToolAccessGateTests
{
    public enum Caller
    {
        Nobody,
        Visitor,
        SignedIn,
        Editor,
        Service,
        EditorService,
    }

    [Theory]
    [InlineData(Caller.Nobody, AIToolCallerTrust.Visitor)]
    [InlineData(Caller.Visitor, AIToolCallerTrust.Visitor)]
    [InlineData(Caller.SignedIn, AIToolCallerTrust.User)]
    [InlineData(Caller.Service, AIToolCallerTrust.Service)]
    public void FromPrincipal_GivesEachPrincipalItsTrust(Caller caller, AIToolCallerTrust trust)
    {
        var toolCaller = AIToolCaller.FromPrincipal(CreateUser(caller));

        Assert.Equal(trust, toolCaller.Trust);
        Assert.NotNull(toolCaller.Principal);
    }

    [Fact]
    public void EnsureServicePrincipal_MarksAPrincipalAndKeepsItsClaims()
    {
        var editor = CreateUser(Caller.Editor);
        var marked = AIServiceIdentity.EnsureServicePrincipal(editor, "Analysts");

        Assert.False(AIServiceIdentity.IsServicePrincipal(editor));
        Assert.True(AIServiceIdentity.IsServicePrincipal(marked));
        Assert.True(marked.IsInRole("Editor"));
        Assert.Equal(AIToolCallerTrust.Service, AIToolCaller.FromPrincipal(marked).Trust);

        var service = AIServiceIdentity.CreatePrincipal("Analysts");

        Assert.Same(service, AIServiceIdentity.EnsureServicePrincipal(service, "Other"));
        Assert.True(service.Identity.IsAuthenticated);
    }

    [Theory]
    [InlineData(Caller.Nobody)]
    [InlineData(Caller.Editor)]
    [InlineData(Caller.Service)]
    public async Task AToolWithoutARule_IsNeitherOfferedNorCalled(Caller caller)
    {
        var (offered, called) = await DecideAsync(Subject(null), caller);

        Assert.False(offered);
        Assert.False(called);
    }

    [Theory]
    [InlineData(Caller.Nobody)]
    [InlineData(Caller.Visitor)]
    [InlineData(Caller.SignedIn)]
    [InlineData(Caller.Service)]
    public async Task AnAnonymousSafeTool_IsOfferedToAndCalledByEveryone(Caller caller)
    {
        var (offered, called) = await DecideAsync(Subject(AIToolAccessRule.AnonymousSafe), caller);

        Assert.True(offered);
        Assert.True(called);
    }

    [Theory]
    [InlineData(Caller.Nobody, false)]
    [InlineData(Caller.Visitor, false)]
    [InlineData(Caller.SignedIn, true)]
    [InlineData(Caller.Service, false)]
    [InlineData(Caller.EditorService, false)]
    public async Task AToolForSignedInUsers_IsOnlyForAPerson(Caller caller, bool allowed)
    {
        var (offered, called) = await DecideAsync(Subject(AIToolAccessRule.SignedInUser), caller);

        Assert.Equal(allowed, offered);
        Assert.Equal(allowed, called);
    }

    [Theory]
    [InlineData(Caller.Nobody, false)]
    [InlineData(Caller.SignedIn, false)]
    [InlineData(Caller.Editor, true)]
    [InlineData(Caller.Service, false)]
    [InlineData(Caller.EditorService, true)]
    public async Task APermission_IsDecidedByTheAuthorizationService_ForAServiceOnItsOwnGrants(Caller caller, bool allowed)
    {
        var (offered, called) = await DecideAsync(Subject(AIToolAccessRule.ForPermission(new RoleRequirement("Editor"))), caller);

        Assert.Equal(allowed, offered);
        Assert.Equal(allowed, called);
    }

    /// <summary>
    /// Verifies that a permission granted to visitors never opens a tool that destroys data or changes security settings
    /// to them, whether the rule names a requirement or permissions configured as data, while a signed-in holder still
    /// gets it and a tool of another kind stays open to visitors.
    /// </summary>
    [Theory]
    [InlineData(AIToolKind.Destructive, Caller.Visitor, false)]
    [InlineData(AIToolKind.Security, Caller.Nobody, false)]
    [InlineData(AIToolKind.Destructive, Caller.SignedIn, true)]
    [InlineData(AIToolKind.Write, Caller.Visitor, true)]
    public async Task APermissionGrantedToVisitors_NeverOpensADestructiveOrSecurityToolToThem(AIToolKind kind, Caller caller, bool allowed)
    {
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, "test_tool", null, AIToolAccessRule.ForPermission(new VisitorRequirement()), kind);

        var (offered, called) = await DecideAsync(subject, caller);

        Assert.Equal(allowed, offered);
        Assert.Equal(allowed, called);
    }

    /// <summary>
    /// Verifies the same for the two rules configured as data: permission names stored on the record, and the record's
    /// default permission. Both resolve to a permission visitors hold, yet a visitor never gets a destructive or security
    /// tool through them.
    /// </summary>
    [Theory]
    [InlineData("names", AIToolKind.Destructive, Caller.Visitor, false)]
    [InlineData("names", AIToolKind.Security, Caller.Visitor, false)]
    [InlineData("names", AIToolKind.Destructive, Caller.SignedIn, true)]
    [InlineData("names", AIToolKind.Read, Caller.Visitor, true)]
    [InlineData("default", AIToolKind.Destructive, Caller.Visitor, false)]
    [InlineData("default", AIToolKind.Security, Caller.Nobody, false)]
    [InlineData("default", AIToolKind.Security, Caller.SignedIn, true)]
    [InlineData("default", AIToolKind.Write, Caller.Visitor, true)]
    public async Task APermissionConfiguredAsDataAndGrantedToVisitors_NeverOpensADestructiveOrSecurityToolToThem(string source, AIToolKind kind, Caller caller, bool allowed)
    {
        var rule = source == "names"
            ? AIToolAccessRule.ForPermissionNames(["ViewContent"])
            : AIToolAccessRule.ForDefaultPermission(new AIToolAccessResource(AIToolAccessResourceType.ToolInstance, "instance1", "Instance"));
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "instance1", "instance1", rule, kind);

        var (offered, called) = await DecideAsync(subject, caller, services => services.AddSingleton<IAIToolPermissionResolver, VisitorPermissionResolver>());

        Assert.Equal(allowed, offered);
        Assert.Equal(allowed, called);
    }

    [Theory]
    [InlineData(Caller.Nobody)]
    [InlineData(Caller.Visitor)]
    public async Task APermissionGrantedToVisitors_LetsAVisitorAndANullPrincipalIn(Caller caller)
    {
        var (offered, called) = await DecideAsync(Subject(AIToolAccessRule.ForPermission(new VisitorRequirement())), caller);

        Assert.True(offered);
        Assert.True(called);
    }

    [Theory]
    [InlineData(Caller.Nobody, false, false)]
    [InlineData(Caller.Visitor, false, false)]
    [InlineData(Caller.SignedIn, true, true)]
    [InlineData(Caller.Service, false, false)]
    public async Task APolicy_IsOfferedOnlyToSignedInPeopleByDefault_AndNeverRunsForAVisitor(Caller caller, bool offeredByDefault, bool called)
    {
        // A policy that declares nothing cannot say what a service identity may do, so it is not offered to one, and a
        // call that still comes is refused before the policy runs: offer and call never disagree.
        var policy = new CountingPolicy();
        var (offered, allowed) = await DecideAsync(Subject(AIToolAccessRule.ForPolicy<CountingPolicy>()), caller, services => services.AddSingleton(policy));

        Assert.Equal(offeredByDefault, offered);
        Assert.Equal(called, allowed);
        Assert.Equal(called ? 1 : 0, policy.Calls);
    }

    [Theory]
    [InlineData(Caller.SignedIn, false)]
    [InlineData(Caller.Editor, true)]
    [InlineData(Caller.Service, false)]
    [InlineData(Caller.EditorService, true)]
    public async Task APermissionPolicy_IsOfferedToEveryCallerWithItsPermission(Caller caller, bool offered)
    {
        var (isOffered, _) = await DecideAsync(Subject(AIToolAccessRule.ForPolicy<EditorPermissionPolicy>()), caller);

        Assert.Equal(offered, isOffered);
    }

    [Theory]
    [InlineData(Caller.Nobody)]
    [InlineData(Caller.Visitor)]
    public async Task APolicyThatDecidesForVisitors_IsAskedAboutAVisitor(Caller caller)
    {
        var policy = new VisitorPolicy();
        var (offered, called) = await DecideAsync(Subject(AIToolAccessRule.ForPolicy<VisitorPolicy>()), caller, services => services.AddSingleton(policy));

        Assert.True(offered);
        Assert.True(called);
        Assert.Equal(1, policy.Calls);
        Assert.True(policy.SawVisitor);
    }

    [Fact]
    public async Task APolicyThatRefusesToOffer_KeepsItsToolOutOfTheList_ButStillDecidesACall()
    {
        var (offered, called) = await DecideAsync(Subject(AIToolAccessRule.ForPolicy<NeverOfferedPolicy>()), Caller.Editor);

        Assert.False(offered);
        Assert.True(called);
    }

    [Fact]
    public async Task AnOfferThatFails_LeavesTheToolOut()
    {
        var (offered, _) = await DecideAsync(Subject(AIToolAccessRule.ForPolicy<FailingOfferPolicy>()), Caller.Editor);

        Assert.False(offered);
    }

    [Fact]
    public async Task OfferDecisions_AreCachedPerRequest()
    {
        var policy = new CountingOfferPolicy();

        using var provider = CreateProvider(services => services.AddSingleton(policy));
        var subject = Subject(AIToolAccessRule.ForPolicy<CountingOfferPolicy>());
        var caller = AIToolCaller.FromPrincipal(CreateUser(Caller.SignedIn));

        using (var scope = provider.CreateScope())
        {
            var gate = scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>();

            Assert.True(await gate.CanOfferAsync(subject, caller, TestContext.Current.CancellationToken));
            Assert.True(await gate.CanOfferAsync(subject, caller, TestContext.Current.CancellationToken));
        }

        Assert.Equal(1, policy.Offers);

        using (var scope = provider.CreateScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>().CanOfferAsync(subject, caller, TestContext.Current.CancellationToken));
        }

        Assert.Equal(2, policy.Offers);
    }

    [Fact]
    public async Task ACallWithoutServices_IsRefusedWithAnException()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();

        var gate = scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await gate.CanCallAsync(
            Subject(AIToolAccessRule.ForPermission(new RoleRequirement("Editor"))),
            AIToolCaller.FromPrincipal(CreateUser(Caller.Editor)),
            new AIFunctionArguments(),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheCallContext_CarriesTheSubjectAndTheCaller()
    {
        var policy = new CountingPolicy();
        var subject = Subject(AIToolAccessRule.ForPolicy<CountingPolicy>());

        await DecideAsync(subject, Caller.SignedIn, services => services.AddSingleton(policy));

        Assert.Same(subject, policy.LastContext.Subject);
        Assert.Equal(AIToolCallerTrust.User, policy.LastContext.Caller.Trust);
        Assert.Equal("ana", policy.LastContext.User.Identity.Name);
    }

    [Fact]
    public void TheBuilder_DeclaresTheRuleForSignedInUsers()
    {
        var services = new ServiceCollection();

        services.AddCoreAITool<NamedTool>("mine").RequireSignedInUser();

        using var provider = services.BuildServiceProvider();
        var rule = provider.GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value.Tools["mine"].AccessRule;

        Assert.Same(AIToolAccessRule.SignedInUser, rule);
        Assert.True(rule.RequiresSignedInUser);
        Assert.False(rule.IsAnonymousSafe);
    }

    [Fact]
    public async Task AHostAuthorizerThatAsksTheGate_IsAskedOnce_AndDoesNotRecurse()
    {
#pragma warning disable CS0618 // The obsolete authorizer is what this test registers.
        var authorizer = new GateAskingAuthorizer();
        var subject = Subject(AIToolAccessRule.ForPermission(new RoleRequirement("Editor")));

        var (_, called) = await DecideAsync(subject, Caller.Editor, services => services.AddSingleton<IAIToolCallAuthorizer>(authorizer));
#pragma warning restore CS0618

        Assert.True(called);
        Assert.Equal(1, authorizer.Calls);
    }

    /// <summary>
    /// Verifies that a host's obsolete call authorizer, written for tool calls, is asked about a tool call but not about
    /// getting an MCP prompt or reading an MCP resource, which the gate also checks as a call.
    /// </summary>
    [Theory]
    [InlineData(AIToolAccessSubjectType.CodeTool, 1)]
    [InlineData(AIToolAccessSubjectType.McpPrompt, 0)]
    [InlineData(AIToolAccessSubjectType.McpResource, 0)]
    public async Task TheObsoleteCallAuthorizer_IsAskedAboutToolCallsOnly(AIToolAccessSubjectType type, int calls)
    {
#pragma warning disable CS0618 // The obsolete authorizer is what a host may still register.
        var authorizer = new GateAskingAuthorizer();
        var subject = AIToolAccessSubject.Create(type, "capability", null, AIToolAccessRule.ForPermission(new RoleRequirement("Editor")));

        var (_, called) = await DecideAsync(subject, Caller.Editor, services => services.AddSingleton<IAIToolCallAuthorizer>(authorizer));
#pragma warning restore CS0618

        Assert.True(called);
        Assert.Equal(calls, authorizer.Calls);
    }

    private static async Task<(bool Offered, bool Called)> DecideAsync(AIToolAccessSubject subject, Caller caller, Action<IServiceCollection> configure = null)
    {
        using var provider = CreateProvider(configure);
        using var scope = provider.CreateScope();

        var gate = scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>();
        var toolCaller = AIToolCaller.FromPrincipal(CreateUser(caller));
        var offered = await gate.CanOfferAsync(subject, toolCaller, TestContext.Current.CancellationToken);
        var decision = await gate.CanCallAsync(subject, toolCaller, new AIFunctionArguments { Services = scope.ServiceProvider }, TestContext.Current.CancellationToken);

        return (offered, decision.IsAllowed);
    }

    private static AIToolAccessSubject Subject(AIToolAccessRule rule)
    {
        return AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, "test_tool", null, rule);
    }

    private static ServiceProvider CreateProvider(Action<IServiceCollection> configure = null)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton<IAuthorizationHandler, RoleHandler>();
        services.AddSingleton<IAuthorizationHandler, VisitorHandler>();
        services.AddCoreAIToolServices<NamedTool>("named");

        configure?.Invoke(services);

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static ClaimsPrincipal CreateUser(Caller caller)
    {
        return caller switch
        {
            Caller.Nobody => null,
            Caller.Visitor => new ClaimsPrincipal(new ClaimsIdentity()),
            Caller.SignedIn => new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")),
            Caller.Editor => new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ed"), new Claim(ClaimTypes.Role, "Editor")], "test")),
            Caller.Service => AIServiceIdentity.CreatePrincipal("Reporting"),
            Caller.EditorService => AIServiceIdentity.CreatePrincipal("Editors", [new Claim(ClaimTypes.Role, "Editor")]),
            _ => throw new ArgumentOutOfRangeException(nameof(caller)),
        };
    }

    private sealed record RoleRequirement(string Role) : IAuthorizationRequirement;

    private sealed record VisitorRequirement : IAuthorizationRequirement;

    // Resolves every permission name, and every record's default, to a permission visitors hold.
    private sealed class VisitorPermissionResolver : IAIToolPermissionResolver
    {
        public ValueTask<AIToolPermissionCheck> ResolveAsync(string permissionName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AIToolPermissionCheck(new VisitorRequirement()));

        public ValueTask<AIToolPermissionCheck> ResolveDefaultAsync(AIToolAccessResource resource, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AIToolPermissionCheck(new VisitorRequirement()));
    }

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

    private sealed class VisitorHandler : AuthorizationHandler<VisitorRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, VisitorRequirement requirement)
        {
            // Granted to every caller, as an application grants a permission to the role of every visitor.
            context.Succeed(requirement);

            return Task.CompletedTask;
        }
    }

    private sealed class EditorPermissionPolicy : AIToolPermissionPolicyBase
    {
        public EditorPermissionPolicy(IAuthorizationService authorizationService)
            : base(authorizationService)
        {
        }

        public override IAuthorizationRequirement Requirement { get; } = new RoleRequirement("Editor");

        public override ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(AIToolAccessDecision.Allow());
    }

#pragma warning disable CS0618 // The obsolete authorizer is what a test registers.
    private sealed class GateAskingAuthorizer : IAIToolCallAuthorizer
    {
        public int Calls { get; private set; }

        public async ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            Calls++;

            if (Calls > 5)
            {
                throw new InvalidOperationException("The gate called the authorizer again from inside it.");
            }

            // A host authorizer that decorates the gate asks it about the same call.
            var gate = context.Services.GetRequiredService<IAIToolAccessGate>();

            return await gate.CanCallAsync(context.Subject, context.Caller, context.Arguments, cancellationToken);
        }
    }
#pragma warning restore CS0618

    private sealed class CountingPolicy : IAIToolAccessPolicy
    {
        public int Calls { get; private set; }

        public AIToolAccessContext LastContext { get; private set; }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastContext = context;

            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    private sealed class VisitorPolicy : IAIToolAccessPolicy
    {
        public bool DecidesForVisitors => true;

        public int Calls { get; private set; }

        public bool SawVisitor { get; private set; }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            SawVisitor = context.Caller.IsVisitor && !context.IsAuthenticated;

            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    private sealed class NeverOfferedPolicy : IAIToolAccessPolicy
    {
        public ValueTask<bool> CanOfferAsync(AIToolOfferContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(false);
        }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    private sealed class FailingOfferPolicy : IAIToolAccessPolicy
    {
        public ValueTask<bool> CanOfferAsync(AIToolOfferContext context, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("The store is down.");
        }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    private sealed class CountingOfferPolicy : IAIToolAccessPolicy
    {
        public int Offers { get; private set; }

        public ValueTask<bool> CanOfferAsync(AIToolOfferContext context, CancellationToken cancellationToken = default)
        {
            Offers++;

            return ValueTask.FromResult(true);
        }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    private sealed class NamedTool : AIFunction
    {
        public override string Name => "named";

        protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<object>("ran");
        }
    }
}
