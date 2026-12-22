using System.Security.Claims;
using CrestApps.Core.AI.Tooling;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Verifies the gate's extension points: one permission hook decides every permission check, and an offer check that
/// fails is not remembered.
/// </summary>
public sealed class AIToolAccessGateHookTests
{
    /// <summary>
    /// Verifies that a host that overrides the gate's permission hook decides the permissions configured as data too:
    /// permission names and a record's default permission, which tool instances, MCP and A2A connections and agents use.
    /// </summary>
    [Fact]
    public async Task APermissionHookOverride_DecidesPermissionsConfiguredAsData()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();

        var gate = new RefusingGate(scope.ServiceProvider);
        var editor = AIToolCaller.FromPrincipal(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Editor")], "test")));
        var arguments = new AIFunctionArguments { Services = scope.ServiceProvider };

        var rules = new[]
        {
            AIToolAccessRule.ForPermission(new RoleRequirement("Editor")),
            AIToolAccessRule.ForPermissionNames(["EditContent"]),
            AIToolAccessRule.ForDefaultPermission(new AIToolAccessResource(AIToolAccessResourceType.ToolInstance, "instance-1", "lookup")),
        };

        foreach (var rule in rules)
        {
            var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "lookup", "instance-1", rule);

            Assert.False(await gate.CanOfferAsync(subject, editor, TestContext.Current.CancellationToken));
            Assert.False((await gate.CanCallAsync(subject, editor, arguments, TestContext.Current.CancellationToken)).IsAllowed);
        }

        // Each configured check reached the hook with the resource the resolver gave it.
        Assert.Contains(gate.Resources, resource => Equals(resource, "EditContent"));
        Assert.Contains(gate.Resources, resource => resource is AIToolAccessResource { Id: "instance-1" });

        // The default gate, without the override, lets the editor in through each rule.
        var defaultGate = new DefaultAIToolAccessGate(scope.ServiceProvider, NullLogger<DefaultAIToolAccessGate>.Instance);

        foreach (var rule in rules)
        {
            var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "lookup", "instance-1", rule);

            Assert.True(await defaultGate.CanOfferAsync(subject, editor, TestContext.Current.CancellationToken));
        }
    }

    /// <summary>
    /// Verifies that an offer check that throws leaves the tool out of that offer only: the next offer in the same scope,
    /// such as the next turn of a Blazor circuit or a voice session, checks again.
    /// </summary>
    [Fact]
    public async Task AnOfferCheckThatFails_IsNotRemembered()
    {
        var policy = new FailingOncePolicy();

        using var provider = CreateProvider(services => services.AddSingleton(policy));
        using var scope = provider.CreateScope();

        var gate = scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>();
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, "lookup", null, AIToolAccessRule.ForPolicy<FailingOncePolicy>());
        var caller = AIToolCaller.FromPrincipal(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")));

        Assert.False(await gate.CanOfferAsync(subject, caller, TestContext.Current.CancellationToken));
        Assert.True(await gate.CanOfferAsync(subject, caller, TestContext.Current.CancellationToken));
        Assert.True(await gate.CanOfferAsync(subject, caller, TestContext.Current.CancellationToken));
        Assert.Equal(2, policy.Offers);
    }

    private static ServiceProvider CreateProvider(Action<IServiceCollection> configure = null)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton<IAuthorizationHandler, RoleHandler>();
        services.AddSingleton<IAIToolPermissionResolver, EditorPermissionResolver>();
        services.AddScoped<IAIToolAccessGate>(sp => new DefaultAIToolAccessGate(sp, sp.GetRequiredService<ILogger<DefaultAIToolAccessGate>>()));

        configure?.Invoke(services);

        return services.BuildServiceProvider(validateScopes: true);
    }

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

    // Resolves every permission name, and every record's default, to the Editor role, with a resource to see.
    private sealed class EditorPermissionResolver : IAIToolPermissionResolver
    {
        public ValueTask<AIToolPermissionCheck> ResolveAsync(string permissionName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AIToolPermissionCheck(new RoleRequirement("Editor"), permissionName));

        public ValueTask<AIToolPermissionCheck> ResolveDefaultAsync(AIToolAccessResource resource, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AIToolPermissionCheck(new RoleRequirement("Editor"), resource));
    }

    // A host's gate that refuses every permission, such as one that checks a tenant first.
    private sealed class RefusingGate : DefaultAIToolAccessGate
    {
        public RefusingGate(IServiceProvider services)
            : base(services, NullLogger<DefaultAIToolAccessGate>.Instance)
        {
        }

        public List<object> Resources { get; } = [];

        protected override ValueTask<bool> AuthorizePermissionAsync(
            AIToolCaller caller,
            object resource,
            IEnumerable<IAuthorizationRequirement> requirements,
            IServiceProvider services,
            CancellationToken cancellationToken)
        {
            Resources.Add(resource);

            return ValueTask.FromResult(false);
        }
    }

    private sealed class FailingOncePolicy : IAIToolAccessPolicy
    {
        public int Offers { get; private set; }

        public ValueTask<bool> CanOfferAsync(AIToolOfferContext context, CancellationToken cancellationToken = default)
        {
            Offers++;

            if (Offers == 1)
            {
                throw new InvalidOperationException("The store is down for a moment.");
            }

            return ValueTask.FromResult(true);
        }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(AIToolAccessDecision.Allow());
    }
}
