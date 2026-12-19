using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;

namespace CrestApps.Core.Tests.Core.Orchestration;

/// <summary>
/// Keeps the rules that decide which agents a request offers in one place, including that an agent never calls another.
/// </summary>
public sealed class AgentOfferExtensionsTests
{
    [Fact]
    public void OffersAgent_AnAgentTheRequestNames_IsOffered()
    {
        var context = new AICompletionContext { AgentNames = ["research-agent"] };

        Assert.True(context.OffersAgents());
        Assert.True(context.OffersAgent(CreateAgent("research-agent")));
    }

    [Fact]
    public void OffersAgent_InsideAnAgent_OffersNone()
    {
        var context = new AICompletionContext { AgentNames = ["research-agent"] };
        using var scope = AIInvocationScope.Begin();
        scope.Context.AgentInvocationDepth = 1;

        Assert.False(context.OffersAgents());
        Assert.False(context.OffersAgent(CreateAgent("research-agent")));
    }

    private static AIProfile CreateAgent(string name)
    {
        return new AIProfile
        {
            ItemId = $"{name}-id",
            Name = name,
            DisplayText = name,
            Description = "An agent.",
            Type = AIProfileType.Agent,
        };
    }
}
