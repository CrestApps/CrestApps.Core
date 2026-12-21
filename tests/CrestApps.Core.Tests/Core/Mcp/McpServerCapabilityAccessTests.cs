using System.Security.Claims;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// Verifies that the prompts and resources the MCP server keeps from a caller are recorded: a listing that leaves one
/// out as not offered, a read or get of one as a refused call, both on the MCP path.
/// </summary>
public sealed class McpServerCapabilityAccessTests
{
    [Fact]
    public async Task APromptLeftOutOfAListing_IsRecordedAsNotOffered()
    {
        // Arrange
        var (sink, services) = CreateServices();
        var subject = McpServerCapabilityAccess.CreateCodeAccessSubject(AIToolAccessSubjectType.McpPrompt, "summarize");

        // Act
        var allowed = await McpServerCapabilityAccess.IsAllowedAsync(services, subject, use: false, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(allowed);
        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.NotOffered, record.Outcome);
        Assert.Equal(["summarize"], record.DeniedTools);
        Assert.Equal(AIToolCallPath.Mcp, record.Path);
    }

    [Fact]
    public async Task AResourceReadByACallerItIsNotOfferedTo_IsRecordedAsDenied()
    {
        // Arrange
        var (sink, services) = CreateServices();
        var subject = McpServerCapabilityAccess.CreateCodeAccessSubject(AIToolAccessSubjectType.McpResource, "file://notes.md");

        // Act
        var allowed = await McpServerCapabilityAccess.IsAllowedAsync(services, subject, use: true, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(allowed);
        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal("not_offered", record.Reason);
        Assert.Equal(AIToolCallPath.Mcp, record.Path);
    }

    [Fact]
    public async Task AResourceTheGateRefusesToRead_IsRecordedWithTheGatesReason()
    {
        // Arrange
        var sink = new RecordingAIToolAuditSink();
        var gate = new Mock<IAIToolAccessGate>();
        gate.Setup(instance => instance.CanOfferAsync(It.IsAny<AIToolAccessSubject>(), It.IsAny<AIToolCaller>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        gate.Setup(instance => instance.CanCallAsync(It.IsAny<AIToolAccessSubject>(), It.IsAny<AIToolCaller>(), It.IsAny<Microsoft.Extensions.AI.AIFunctionArguments>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AIToolAccessDecision.Refuse("Outside office hours."));

        // The rule's own reason is kept where argument values are.
        using var services = new ServiceCollection().AddLogging().Configure<AIToolAuditOptions>(options => options.LogArgumentValues = true).AddSingleton(gate.Object).AddSingleton<IAIToolAuditSink>(sink).BuildServiceProvider();
        var subject = McpServerCapabilityAccess.CreateCodeAccessSubject(AIToolAccessSubjectType.McpResource, "file://notes.md");

        // Act
        var allowed = await McpServerCapabilityAccess.IsAllowedAsync(services, subject, use: true, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(allowed);
        Assert.Equal("call_access: Outside office hours.", Assert.Single(sink.Records).Reason);
    }

    private static (RecordingAIToolAuditSink Sink, ServiceProvider Services) CreateServices()
    {
        var sink = new RecordingAIToolAuditSink();
        var services = new ServiceCollection()
            .AddLogging()
            .AddAuthorizationCore()
            .AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>()
            .AddSingleton<IAIToolAuditSink>(sink)
            .AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity())))
            .BuildServiceProvider();

        return (sink, services);
    }
}
