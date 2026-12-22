using System.Security.Claims;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Gives test registry entries the access subject every provider sets, and the gate and caller the registry and the
/// materializer ask.
/// </summary>
internal static class TestAccessSubjects
{
    /// <summary>
    /// Creates a subject every caller may use, for a tool that is not registered in code.
    /// </summary>
    /// <param name="name">The function name of the tool.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject Open(string name)
    {
        return AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, name, "test", AIToolAccessRule.AnonymousSafe);
    }

    /// <summary>
    /// Creates a subject that only callers with the given role may use, for a tool that is not registered in code.
    /// </summary>
    /// <param name="name">The function name of the tool.</param>
    /// <param name="role">The role.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject ForRole(string name, string role)
    {
        return AIToolAccessSubject.Create(
            AIToolAccessSubjectType.ToolInstance,
            name,
            "test",
            AIToolAccessRule.ForPermission(new Microsoft.AspNetCore.Authorization.Infrastructure.RolesAuthorizationRequirement([role])));
    }

    /// <summary>
    /// Creates a permission every caller has, visitors included, for a destructive or security tool that cannot be
    /// declared anonymous-safe.
    /// </summary>
    /// <returns>The requirement.</returns>
    public static Microsoft.AspNetCore.Authorization.IAuthorizationRequirement Everyone()
    {
        return new Microsoft.AspNetCore.Authorization.Infrastructure.AssertionRequirement(_ => true);
    }

    /// <summary>
    /// Sets the open subject on an entry that has none and returns it.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The entry.</returns>
    public static ToolRegistryEntry Opened(this ToolRegistryEntry entry)
    {
        entry.AccessSubject ??= Open(entry.Name);

        return entry;
    }

    /// <summary>
    /// Creates a gate that offers and allows exactly what the given subject rules say for the caller, without an
    /// authorization service: anonymous-safe tools to everyone, other rules to nobody unless <paramref name="allowAll"/>.
    /// </summary>
    /// <param name="allowAll">Whether every tool with a rule is allowed.</param>
    /// <returns>The gate.</returns>
    public static IAIToolAccessGate Gate(bool allowAll = false)
    {
        return new RuleGate(allowAll);
    }

    /// <summary>
    /// Creates a user accessor for a principal.
    /// </summary>
    /// <param name="user">The principal, or <see langword="null"/>.</param>
    /// <returns>The accessor.</returns>
    public static IUserAccessor Caller(ClaimsPrincipal user)
    {
        return new FixedUserAccessor { User = user };
    }

    /// <summary>
    /// Creates a materializer that asks <paramref name="gate"/>.
    /// </summary>
    /// <param name="gate">The gate, or <see langword="null"/> for one that offers every tool with a rule.</param>
    /// <param name="services">The services given to the tool factories.</param>
    /// <param name="user">The caller.</param>
    /// <returns>The materializer.</returns>
    public static DefaultToolMaterializer Materializer(IAIToolAccessGate gate = null, IServiceProvider services = null, ClaimsPrincipal user = null)
    {
        return new DefaultToolMaterializer(
            gate ?? Gate(allowAll: true),
            services ?? new EmptyServiceProvider(),
            NullLogger<DefaultToolMaterializer>.Instance,
            Caller(user));
    }

    /// <summary>
    /// Creates the services of a visitor's request that has one agent, always available and open to anyone.
    /// </summary>
    /// <param name="agentName">The name of the agent.</param>
    /// <returns>The services.</returns>
    public static IServiceProvider ServicesWithOpenAgent(string agentName)
    {
        var agent = new AIProfile
        {
            Type = AIProfileType.Agent,
            Name = agentName,
            Description = "A test agent.",
        };

        agent.Put(new AgentMetadata { Availability = AgentAvailability.AlwaysAvailable });
        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });

        var manager = new Mock<IAIProfileManager>();

        manager
            .Setup(service => service.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<IEnumerable<AIProfile>>([agent]));

        return new ServiceCollection()
            .AddSingleton(Gate())
            .AddSingleton(Caller(null))
            .AddSingleton(manager.Object)
            .BuildServiceProvider();
    }

    private sealed class FixedUserAccessor : IUserAccessor
    {
        public ClaimsPrincipal User { get; set; }
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object GetService(Type serviceType) => null;
    }

    private sealed class RuleGate : IAIToolAccessGate
    {
        private readonly bool _allowAll;

        public RuleGate(bool allowAll)
        {
            _allowAll = allowAll;
        }

        public ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(tool.Rule is not null && (tool.Rule.IsAnonymousSafe || _allowAll));
        }

        public ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(tool.Rule is not null && (tool.Rule.IsAnonymousSafe || _allowAll)
                ? AIToolAccessDecision.Allow()
                : AIToolAccessDecision.Refuse());
        }
    }
}
