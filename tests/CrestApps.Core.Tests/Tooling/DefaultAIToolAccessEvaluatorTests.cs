using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Tooling;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Tooling;

public sealed class DefaultAIToolAccessEvaluatorTests
{
    [Theory]
    [InlineData("open", null, true)]
    [InlineData("guarded", null, false)]
    [InlineData("guarded", "Other", false)]
    [InlineData("guarded", "Admin", true)]
    [InlineData("bare", "Admin", false)]
    [InlineData("tool_instance_docs", null, true)]
    public async Task AUser_MayPickATool_WhenTheGateWouldOfferItToThem(string toolName, string role, bool mayPick)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddCoreAIOrchestration();
        services.AddCoreAITool<PickTestTool>("open").AnonymousSafe().Selectable();
        services.AddCoreAITool<PickTestTool>("guarded").RequirePermission(new RolesAuthorizationRequirement(["Admin"])).Selectable();
        services.AddCoreAITool<PickTestTool>("bare").Selectable();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var user = role is null
            ? null
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));

        var evaluator = scope.ServiceProvider.GetRequiredService<IAIToolAccessEvaluator>();

        Assert.Equal(mayPick, await evaluator.IsAuthorizedAsync(user, toolName));
    }

    private sealed class PickTestTool : AIFunction
    {
        public override string Name => "pick_test_tool";

        protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => ValueTask.FromResult<object>("ran");
    }
}
