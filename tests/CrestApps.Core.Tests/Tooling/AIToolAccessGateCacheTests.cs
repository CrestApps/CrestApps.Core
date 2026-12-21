using System.Security.Claims;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Verifies what the gate remembers within a scope, and that a check that fails refuses the call instead of letting it
/// through: the offer decisions are kept per caller and capped, a checked call stands only for its own tool, and a
/// check that throws refuses.
/// </summary>
public sealed class AIToolAccessGateCacheTests
{
    private static readonly AIToolAccessSubject _subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, "lookup", null, AIToolAccessRule.ForPolicy<NamedCallerPolicy>());

    /// <summary>
    /// Verifies that what the gate decided for one caller is never reused for another in the same scope, as a realtime
    /// session or a Blazor circuit that serves two people would otherwise do.
    /// </summary>
    [Fact]
    public async Task AnOfferDecidedForOneCaller_IsNotReusedForAnother_InTheSameScope()
    {
        // Arrange
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var gate = scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>();

        // Act
        var ana = await gate.CanOfferAsync(_subject, Caller("ana"), TestContext.Current.CancellationToken);
        var bob = await gate.CanOfferAsync(_subject, Caller("bob"), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(ana);
        Assert.False(bob);
    }

    [Fact]
    public async Task TheOffersRemembered_AreCapped_AndDecidedAgainPastTheCap()
    {
        // Arrange
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var gate = scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>();
        var policy = provider.GetRequiredService<NamedCallerPolicy>();
        var caller = Caller("ana");

        // Act
        for (var index = 0; index <= DefaultAIToolAccessGate.MaxRememberedOffers; index++)
        {
            await gate.CanOfferAsync(AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, $"tool_{index}", null, _subject.Rule), caller, TestContext.Current.CancellationToken);
        }

        var before = policy.Offers;
        await gate.CanOfferAsync(AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, "tool_0", null, _subject.Rule), caller, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(DefaultAIToolAccessGate.MaxRememberedOffers + 1, before);
        Assert.Equal(before + 1, policy.Offers);
    }

    /// <summary>
    /// Verifies that a tool that hands its arguments to another tool does not pass on the mark that its own call was
    /// checked: the other tool is checked against its own rule.
    /// </summary>
    [Fact]
    public async Task ACheckedCallOfOneTool_DoesNotSkipTheCheckOfAnother()
    {
        // Arrange
        var innerRan = false;
        var inner = AIFunctionFactory.Create(() => innerRan = true, "tool_b")
            .WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "tool_b", null, AIToolAccessRule.SignedInUser, AIToolKind.Write));
        var outer = AIFunctionFactory.Create(
            async (AIFunctionArguments arguments, CancellationToken cancellationToken) => await inner.InvokeAsync(arguments, cancellationToken),
            "tool_a")
            .WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "tool_a", null, AIToolAccessRule.AnonymousSafe, AIToolKind.Read));
        using var services = new ServiceCollection()
            .AddLogging()
            .AddAuthorizationCore()
            .AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>()
            .AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity())))
            .BuildServiceProvider();

        // Act
        await outer.InvokeAsync(new AIFunctionArguments { Services = services }, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(innerRan);
    }

    [Fact]
    public async Task ACheckBeforeAnApprovalThatThrows_RefusesTheCall_AndIsRecordedAsAnAccessError()
    {
        // Arrange
        var gate = new Mock<IAIToolAccessGate>();
        gate.Setup(instance => instance.CanCallAsync(It.IsAny<AIToolAccessSubject>(), It.IsAny<AIToolCaller>(), It.IsAny<AIFunctionArguments>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));
        var sink = new RecordingAIToolAuditSink();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(gate.Object)
            .AddSingleton<IAIToolAuditSink>(sink)
            .AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test"))))
            .BuildServiceProvider();
        var tool = AIFunctionFactory.Create(() => "done", "delete_item")
            .WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "delete_item", null, AIToolAccessRule.SignedInUser, AIToolKind.Destructive, requiresApproval: true));

        // Act
        var refused = await ToolApprovalAccessCheckChatClient.IsRefusedAsync(services, new FunctionCallContent("c1", "delete_item"), [tool], TestContext.Current.CancellationToken);

        // Assert
        Assert.True(refused);
        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal("access_error", record.Reason);
    }

    private static AIToolCaller Caller(string name)
        => AIToolCaller.FromPrincipal(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "test")));

    private static ServiceProvider CreateProvider()
        => new ServiceCollection()
            .AddLogging()
            .AddAuthorizationCore()
            .AddSingleton<NamedCallerPolicy>()
            .AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>()
            .BuildServiceProvider(validateScopes: true);

    // Offers its tools to "ana" only, and counts the offer checks it makes.
    private sealed class NamedCallerPolicy : IAIToolAccessPolicy
    {
        private int _offers;

        public int Offers => _offers;

        public ValueTask<bool> CanOfferAsync(AIToolOfferContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _offers);

            return ValueTask.FromResult(context.Caller.Principal.Identity?.Name == "ana");
        }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(AIToolAccessDecision.Allow());
    }
}
