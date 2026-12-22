using System.Security.Claims;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Startup.Shared.Services;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Startup;

public sealed class A2AHostAgentsTests
{
    /// <summary>
    /// Verifies that a request that names an agent gets that agent or none: a name the caller may not call, or that
    /// does not exist, is never answered by another agent. Only a request that names no agent gets the default.
    /// </summary>
    /// <param name="queryAgentName">The agent the URL names.</param>
    /// <param name="metadataAgentName">The agent the message's metadata names.</param>
    /// <param name="exposeAgentsAsSkill">Whether the host exposes its agents as skills of one card.</param>
    /// <param name="expected">The agent the request gets, or <see langword="null"/> for none.</param>
    [Theory]
    [InlineData("staff-agent", null, false, null)]
    [InlineData("missing-agent", null, false, null)]
    [InlineData("built-in-agent", null, false, null)]
    [InlineData(null, "staff-agent", false, null)]
    [InlineData(null, "missing-agent", true, null)]
    [InlineData("missing-agent", "open-agent", false, null)]
    [InlineData("OPEN-AGENT", null, false, "open-agent")]
    [InlineData(null, "second-agent", true, "second-agent")]
    [InlineData(null, null, false, "open-agent")]
    [InlineData("second-agent", null, true, "open-agent")]
    public async Task ResolveTargetAsync_AnswersANamedAgentOnlyWithThatAgent(string queryAgentName, string metadataAgentName, bool exposeAgentsAsSkill, string expected)
    {
        using var services = CreateServices(new StubGate(offer: true, call: true), signedIn: false);

        var (agent, requestedName) = await A2AHostAgents.ResolveTargetAsync(services, queryAgentName, metadataAgentName, exposeAgentsAsSkill, TestContext.Current.CancellationToken);

        Assert.Equal(expected, agent?.Name);

        if (expected is null)
        {
            Assert.False(string.IsNullOrEmpty(requestedName));
        }
    }

    /// <summary>
    /// Verifies that an agent the caller is offered still does not run when the call check refuses the call, and that
    /// the refusal is audited as an MCP agent call's is.
    /// </summary>
    [Fact]
    public async Task RunAsync_ACallTheGateRefuses_DoesNotRunTheAgent_AndIsAudited()
    {
        using var services = CreateServices(new StubGate(offer: true, call: false), signedIn: true);
        var ran = false;

        using var path = AIToolCallPath.Begin(AIToolCallPath.A2A);

        var (agentRan, text) = await A2AHostAgents.RunAsync(
            services,
            CreateAgent("staff-agent", AIToolCallers.SignedInUsers),
            _ =>
            {
                ran = true;

                return Task.FromResult("answer");
            },
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        Assert.False(ran);
        Assert.False(agentRan);

        // The A2A client is not a model: it gets a neutral answer, not the instructions written for one. It is the
        // answer of an agent that does not exist, so the client cannot learn that this one does.
        Assert.Equal(A2AHostAgents.AgentNotFoundText, text);
        Assert.Equal("The requested agent was not found.", text);
        Assert.DoesNotContain("Tell the user", text, StringComparison.OrdinalIgnoreCase);

        var record = Assert.Single(services.GetRequiredService<RecordingAIToolAuditSink>().Records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal(AIToolAccessSubjectType.AgentProfile, record.SubjectType);
        Assert.Equal("staff-agent", record.ToolName);
        Assert.Equal(AIToolCallPath.A2A, record.Path);
    }

    /// <summary>
    /// Verifies that a request naming an agent the caller is not offered is audited as a refused call of that agent, as
    /// an MCP client's call of a tool it is not offered is, while a name no agent has, or no name, is not audited.
    /// </summary>
    /// <param name="queryAgentName">The agent the URL names.</param>
    /// <param name="audited">Whether the request is audited.</param>
    [Theory]
    [InlineData("staff-agent", true)]
    [InlineData("STAFF-AGENT", true)]
    [InlineData("missing-agent", false)]
    [InlineData("open-agent", false)]
    [InlineData(null, false)]
    public async Task ResolveTargetAsync_NamingAnAgentTheCallerIsNotOffered_IsAudited(string queryAgentName, bool audited)
    {
        using var services = CreateServices(new StubGate(offer: true, call: true), signedIn: false);

        using var path = AIToolCallPath.Begin(AIToolCallPath.A2A);

        await A2AHostAgents.ResolveTargetAsync(services, queryAgentName, null, exposeAgentsAsSkill: false, TestContext.Current.CancellationToken);

        var records = services.GetRequiredService<RecordingAIToolAuditSink>().Records;

        if (!audited)
        {
            Assert.Empty(records);

            return;
        }

        var record = Assert.Single(records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal("not_offered", record.Reason);
        Assert.Equal(AIToolAccessSubjectType.AgentProfile, record.SubjectType);
        Assert.Equal("staff-agent", record.ToolName);
        Assert.Equal(AIToolCallPath.A2A, record.Path);
    }

    /// <summary>
    /// Verifies that an agent the call check lets run runs, and that its run is audited.
    /// </summary>
    [Fact]
    public async Task RunAsync_AnAllowedCall_RunsTheAgent_AndIsAudited()
    {
        using var services = CreateServices(new StubGate(offer: true, call: true), signedIn: true);

        using var path = AIToolCallPath.Begin(AIToolCallPath.A2A);

        var (agentRan, text) = await A2AHostAgents.RunAsync(
            services,
            CreateAgent("open-agent", AIToolCallers.Anyone),
            _ => Task.FromResult("answer"),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        Assert.True(agentRan);
        Assert.Equal("answer", text);

        var record = Assert.Single(services.GetRequiredService<RecordingAIToolAuditSink>().Records);
        Assert.Equal(AIToolAuditOutcome.Succeeded, record.Outcome);
        Assert.Equal(AIToolAccessSubjectType.AgentProfile, record.SubjectType);
        Assert.Equal(AIToolCallPath.A2A, record.Path);
    }

    private static ServiceProvider CreateServices(IAIToolAccessGate gate, bool signedIn)
    {
        // The host never answers with an agent built into the application, even when it comes first.
        var builtIn = CreateAgent("built-in-agent", AIToolCallers.Anyone);
        builtIn.Put(new AgentMetadata { IsSystem = true });

        var agents = new List<AIProfile>
        {
            builtIn,
            CreateAgent("open-agent", AIToolCallers.Anyone),
            CreateAgent("staff-agent", AIToolCallers.SignedInUsers),
            CreateAgent("second-agent", AIToolCallers.Anyone),
        };

        var profileManager = new Mock<IAIProfileManager>();
        profileManager
            .Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(agents);

        var sink = new RecordingAIToolAuditSink();
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton(profileManager.Object);
        services.AddSingleton(sink);
        services.AddSingleton<IAIToolAuditSink>(sink);
        services.AddSingleton(gate);
        services.AddSingleton<IUserAccessor>(new Caller
        {
            User = new ClaimsPrincipal(signedIn ? new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone")], "test") : new ClaimsIdentity()),
        });

        return services.BuildServiceProvider();
    }

    private static AIProfile CreateAgent(string name, AIToolCallers callers)
    {
        var agent = new AIProfile
        {
            ItemId = $"{name}-id",
            Name = name,
            Description = $"The {name}.",
            Type = AIProfileType.Agent,
        };

        agent.Put(new AIAgentAccessMetadata { Callers = callers });

        return agent;
    }

    /// <summary>
    /// A gate that offers to anyone the agents their rule lets in when it offers at all, and decides every call alike.
    /// </summary>
    private sealed class StubGate : IAIToolAccessGate
    {
        private readonly bool _offer;
        private readonly bool _call;

        public StubGate(bool offer, bool call)
        {
            _offer = offer;
            _call = call;
        }

        public ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(_offer && (tool.Rule?.IsAnonymousSafe == true || caller.Trust == AIToolCallerTrust.User));
        }

        public ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(_call ? AIToolAccessDecision.Allow() : AIToolAccessDecision.Refuse());
        }
    }

    private sealed class Caller : IUserAccessor
    {
        public ClaimsPrincipal User { get; set; }
    }
}
