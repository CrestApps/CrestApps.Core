using System.Security.Claims;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.Parameters;
using CrestApps.Core.AI.Tools;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// AI work that runs as a visitor or as a service identity inside a staff member's request must not reach what belongs
/// to that staff member: their memories, or their identity as a tool's parameter.
/// </summary>
public sealed class AICurrentUserTests
{
    [Fact]
    public void TheSignedInUser_IsTheirOwnCaller()
    {
        using var services = CreateServices();
        var userAccessor = services.GetRequiredService<IUserAccessor>();
        var httpContextAccessor = services.GetRequiredService<IHttpContextAccessor>();

        Assert.Equal("staff-1", AIMemoryToolHelpers.GetCurrentUserId(services));
        Assert.Equal("staff-1", AIMemoryOrchestrationContextHelper.GetAuthenticatedUserId(userAccessor, httpContextAccessor));
        Assert.True(new DefaultAIToolParameterContextResolver().TryResolve(AIToolParameterContextKeys.UserId, services, out var userId));
        Assert.Equal("staff-1", userId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AVisitorOrAServiceIdentity_NeverReachesTheStaffMemberOfTheRequest(bool isService)
    {
        using var services = CreateServices();
        var userAccessor = services.GetRequiredService<IUserAccessor>();
        var httpContextAccessor = services.GetRequiredService<IHttpContextAccessor>();

        // The turn noted the staff member before the work took another identity.
        using var invocation = AIInvocationScope.Begin();
        AIInvocationScope.Current.Items[MemoryConstants.CompletionContextKeys.UserId] = "staff-1";

        using var scope = userAccessor.BeginScope(isService ? AIServiceIdentity.CreatePrincipal("post-session") : new ClaimsPrincipal(new ClaimsIdentity()));

        Assert.Equal(isService ? AIToolCallerTrust.Service : AIToolCallerTrust.Visitor, AIToolCaller.From(userAccessor).Trust);
        Assert.Null(AIMemoryToolHelpers.GetCurrentUserId(services));
        Assert.Null(AIMemoryOrchestrationContextHelper.GetAuthenticatedUserId(userAccessor, httpContextAccessor));
        Assert.False(new DefaultAIToolParameterContextResolver().TryResolve(AIToolParameterContextKeys.UserId, services, out _));
    }

    private static ServiceProvider CreateServices()
    {
        return new ServiceCollection()
            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "staff-1")], "Cookies")),
                },
            })
            .AddSingleton<IUserAccessor, UserAccessor>()
            .BuildServiceProvider();
    }
}
