using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// A tool only a signed-in caller may use, which counts how often it ran. The tests of each way a tool is called use
/// it to show that the call goes through the check of the tool's access rule.
/// </summary>
internal sealed class AccessRuleTestTool : AIFunction
{
    public const string TheName = "access_rule_tool";

    private int _callCount;

    public int CallCount => _callCount;

    public override string Name => TheName;

    public override string Description => "Needs a signed-in caller.";

    // An MCP listing accepts only an object schema.
    public override System.Text.Json.JsonElement JsonSchema { get; } = System.Text.Json.JsonElement.Parse("""{"type":"object","properties":{}}""");

    protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _callCount);

        return ValueTask.FromResult<object>("ran");
    }
}

/// <summary>
/// Registers the <see cref="AccessRuleTestTool"/> and the caller of a test.
/// </summary>
internal static class AccessRuleTestToolExtensions
{
    /// <summary>
    /// Adds the tool with its access rule.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="signedIn">Whether the caller of the test is signed in, or a visitor.</param>
    /// <returns>The builder of the tool.</returns>
    public static AIToolBuilder<AccessRuleTestTool> AddAccessRuleTestTool(this IServiceCollection services, bool signedIn)
    {
        services.AddTestCaller(signedIn);

        return services.AddCoreAITool<AccessRuleTestTool>(AccessRuleTestTool.TheName)
            .RequirePermission(new DenyAnonymousAuthorizationRequirement());
    }

    /// <summary>
    /// Adds the caller of the test, and the authorization service that checks them.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="signedIn">
    /// Whether the caller is signed in, or a visitor. Pass <see langword="null"/> when nobody makes the call, as in
    /// background work.
    /// </param>
    public static void AddTestCaller(this IServiceCollection services, bool? signedIn)
    {
        services.AddLogging();
        services.AddAuthorizationCore();

        var user = signedIn is null
            ? null
            : new ClaimsPrincipal(signedIn.Value ? new ClaimsIdentity("test") : new ClaimsIdentity());

        services.AddSingleton<IUserAccessor>(new TestUserAccessor { User = user });
    }

    private sealed class TestUserAccessor : IUserAccessor
    {
        public ClaimsPrincipal User { get; set; }
    }
}
