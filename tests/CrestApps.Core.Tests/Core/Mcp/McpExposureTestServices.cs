using System.Security.Claims;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.DependencyInjection;
using ServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// Builds the services an MCP prompt or resource service reads its exposure settings and the caller's access from.
/// </summary>
internal static class McpExposureTestServices
{
    /// <summary>
    /// Creates the services.
    /// </summary>
    /// <param name="configure">Sets the server's exposure settings; by default every prompt and resource is exposed.</param>
    /// <param name="signedIn">Whether the caller is signed in, or a visitor.</param>
    /// <returns>The services.</returns>
    public static ServiceProvider Create(Action<ServerOptions> configure = null, bool signedIn = false)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddSingleton<IUserAccessor>(new Caller(new ClaimsPrincipal(signedIn ? new ClaimsIdentity("test") : new ClaimsIdentity())));
        services.Configure(configure ?? (options =>
        {
            options.ExposeAllPrompts = true;
            options.ExposeAllResources = true;
        }));

        return services.BuildServiceProvider();
    }

    private sealed class Caller : IUserAccessor
    {
        public Caller(ClaimsPrincipal user)
        {
            User = user;
        }

        public ClaimsPrincipal User { get; set; }
    }
}
