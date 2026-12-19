using CrestApps.Core.AI.A2A.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Startup.Shared.Services;

public sealed class A2AHostAuthorizationHandler : AuthorizationHandler<A2AHostAuthorizationRequirement>
{
    private readonly IOptionsMonitor<A2AHostOptions> _optionsMonitor;

    public A2AHostAuthorizationHandler(IOptionsMonitor<A2AHostOptions> optionsMonitor)
    {
        _optionsMonitor = optionsMonitor;
    }

    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        A2AHostAuthorizationRequirement requirement)
    {
        var options = _optionsMonitor.CurrentValue;

        switch (options.AuthenticationType)
        {
            case A2AHostAuthenticationType.None:
                context.Succeed(requirement);
                break;

            case A2AHostAuthenticationType.ApiKey:
                // The authentication handler marks a request that carries the host's key. Its principal is a
                // visitor's unless the application maps the key to a service identity, so it cannot say so itself.
                if (context.Resource is HttpContext httpContext &&
                    httpContext.Items.ContainsKey(A2AApiKeyAuthenticationDefaults.KeyAcceptedItemKey))
                {
                    context.Succeed(requirement);
                }

                break;

            case A2AHostAuthenticationType.OpenId:
            default:
                if (context.User.Identity?.IsAuthenticated == true &&
                    (!options.RequireAccessPermission || context.User.IsInRole("Administrator")))
                {
                    context.Succeed(requirement);
                }

                break;
        }

        return Task.CompletedTask;
    }
}
