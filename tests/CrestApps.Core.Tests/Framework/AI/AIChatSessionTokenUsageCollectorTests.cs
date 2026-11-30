using CrestApps.Core.AI.Chat;

namespace CrestApps.Core.Tests.Framework.AI;

public sealed class AIChatSessionTokenUsageCollectorTests
{
    [Fact]
    public async Task TryAdd_SumsTheTokensOfEachSession()
    {
        var collector = await BeginInOwnContextAsync();

        Assert.True(collector.TryAdd("session-1", 4, 9));
        Assert.True(collector.TryAdd("session-1", 1, 2));
        Assert.True(collector.TryAdd("session-2", 7, 0));

        var usage = collector.Complete();

        Assert.Equal(
            [
                new AIChatSessionTokenUsage("session-1", 5, 11),
                new AIChatSessionTokenUsage("session-2", 7, 0),
            ],
            usage.OrderBy(entry => entry.SessionId));
    }

    [Fact]
    public async Task TryAdd_AfterComplete_RefusesTheTokens()
    {
        var collector = await BeginInOwnContextAsync();
        collector.TryAdd("session-1", 1, 1);

        collector.Complete();

        Assert.False(collector.TryAdd("session-1", 3, 3));
        Assert.Equal(new AIChatSessionTokenUsage("session-1", 1, 1), Assert.Single(collector.Complete()));
    }

    [Fact]
    public async Task TryAdd_FromSeveralThreadsAtOnce_KeepsEveryToken()
    {
        var collector = await BeginInOwnContextAsync();

        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ =>
            Task.Run(() => collector.TryAdd("session-1", 1, 2), TestContext.Current.CancellationToken)));

        Assert.Equal(new AIChatSessionTokenUsage("session-1", 64, 128), Assert.Single(collector.Complete()));
    }

    [Fact]
    public async Task Current_FlowsToTheWorkOfTheTurnOnly()
    {
        Assert.Null(AIChatSessionTokenUsageCollector.Current);

        AIChatSessionTokenUsageCollector seenInTurn = null;
        AIChatSessionTokenUsageCollector begun = null;

        await RunTurnAsync();

        Assert.NotNull(begun);
        Assert.Same(begun, seenInTurn);
        Assert.Null(AIChatSessionTokenUsageCollector.Current);

        async Task RunTurnAsync()
        {
            begun = AIChatSessionTokenUsageCollector.Begin();
            await Task.Yield();
            seenInTurn = await Task.Run(() => AIChatSessionTokenUsageCollector.Current, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Begins a collector in a copy of the async context, so the test's own context keeps no collector.
    /// </summary>
    private static Task<AIChatSessionTokenUsageCollector> BeginInOwnContextAsync()
    {
        return Task.Run(AIChatSessionTokenUsageCollector.Begin, TestContext.Current.CancellationToken);
    }
}
