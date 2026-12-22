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
        => Create(new ClaimsPrincipal(signedIn ? new ClaimsIdentity("test") : new ClaimsIdentity()), configure);

    /// <summary>
    /// Creates the services for a given caller: a visitor, a person or a service identity.
    /// </summary>
    /// <param name="caller">The principal of the caller.</param>
    /// <param name="configure">Sets the server's exposure settings; by default every prompt and resource is exposed.</param>
    /// <param name="auditSink">The audit sink, or <see langword="null"/> for none.</param>
    /// <returns>The services.</returns>
    public static ServiceProvider Create(ClaimsPrincipal caller, Action<ServerOptions> configure = null, IAIToolAuditSink auditSink = null)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddSingleton<IUserAccessor>(new Caller(caller));

        if (auditSink is not null)
        {
            services.AddSingleton(auditSink);
        }
        services.Configure(configure ?? (options =>
        {
            options.ExposeAllPrompts = true;
            options.ExposeAllResources = true;
        }));

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Creates the principal of a visitor, a signed-in person or a service identity, by name.
    /// </summary>
    /// <param name="kind">"visitor", "user" or "service".</param>
    /// <returns>The principal.</returns>
    public static ClaimsPrincipal Principal(string kind)
        => kind switch
        {
            "visitor" => new ClaimsPrincipal(new ClaimsIdentity()),
            "user" => new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")),
            "service" => AIServiceIdentity.CreatePrincipal("mcp-client"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    private sealed class Caller : IUserAccessor
    {
        public Caller(ClaimsPrincipal user)
        {
            User = user;
        }

        public ClaimsPrincipal User { get; set; }
    }
}
