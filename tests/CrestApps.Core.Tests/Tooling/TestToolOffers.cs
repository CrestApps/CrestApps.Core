using CrestApps.Core.AI;
using CrestApps.Core.AI.Tooling;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Services of a request whose caller is, or is not, offered some tools, for tests of code that names tools to the
/// model outside the tool registry, such as instructions in the system prompt.
/// </summary>
internal static class TestToolOffers
{
    /// <summary>
    /// Creates the services: a signed-in caller, the access gate, and the tools registered in code.
    /// </summary>
    /// <param name="offered">
    /// Whether the caller is offered the tools. When <see langword="false"/>, each tool needs a permission the caller does
    /// not hold, as a host would declare for a tool it guards.
    /// </param>
    /// <param name="toolNames">The names of the tools.</param>
    /// <returns>The services.</returns>
    public static ServiceProvider CreateServices(bool offered, params string[] toolNames)
    {
        var services = new ServiceCollection();

        services.AddTestCaller(signedIn: true);
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();

        foreach (var toolName in toolNames)
        {
            var tool = services.AddCoreAITool<AccessRuleTestTool>(toolName);

            if (offered)
            {
                tool.AnonymousSafe();
            }
            else
            {
                tool.RequirePermission(new AssertionRequirement(_ => false));
            }
        }

        return services.BuildServiceProvider();
    }
}
