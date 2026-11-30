using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;

namespace CrestApps.Core.Tests.Core;

public sealed class AICompletionContextIsRunningAgentTests
{
    [Theory]
    [InlineData("research-agent", "research-agent", true)]
    [InlineData("research-agent", "Research-Agent", true)]
    [InlineData("research-agent", "email-agent", false)]
    [InlineData("research-agent", null, false)]
    [InlineData(null, "research-agent", false)]
    [InlineData(null, null, false)]
    [InlineData("", "", false)]
    public void IsRunningAgent_ComparesNamesIgnoringCase(string runningAgentName, string agentName, bool expected)
    {
        var context = new AICompletionContext { RunningAgentName = runningAgentName };

        Assert.Equal(expected, context.IsRunningAgent(agentName));
    }

    [Fact]
    public void IsRunningAgent_NoContext_ReturnsFalse()
    {
        AICompletionContext context = null;

        Assert.False(context.IsRunningAgent("research-agent"));
    }
}
