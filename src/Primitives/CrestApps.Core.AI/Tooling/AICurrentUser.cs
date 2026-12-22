using System.Security.Claims;
using CrestApps.Core.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Finds the signed-in person the current AI work runs for. Work that runs as a visitor or as a service identity has
/// none, even inside the request of the staff member who started it, so nothing personal of that staff member is read,
/// changed or sent on.
/// </summary>
internal static class AICurrentUser
{
    /// <summary>
    /// Gets the principal of the signed-in person.
    /// </summary>
    /// <param name="userAccessor">The accessor of the caller, or <see langword="null"/> when the host has none.</param>
    /// <param name="httpContextAccessor">The accessor of the request, read only when there is no <paramref name="userAccessor"/>.</param>
    /// <returns>The principal, or <see langword="null"/> when the caller is a visitor, a service identity or nobody.</returns>
    public static ClaimsPrincipal Get(IUserAccessor userAccessor, IHttpContextAccessor httpContextAccessor)
    {
        var principal = userAccessor is not null
            ? userAccessor.User
            : httpContextAccessor?.HttpContext?.User;

        return AIToolCaller.FromPrincipal(principal).Trust == AIToolCallerTrust.User
            ? principal
            : null;
    }

    /// <summary>
    /// Gets the principal of the signed-in person.
    /// </summary>
    /// <param name="services">The services of the work.</param>
    /// <returns>The principal, or <see langword="null"/> when the caller is a visitor, a service identity or nobody.</returns>
    public static ClaimsPrincipal Get(IServiceProvider services)
    {
        return Get(services?.GetService<IUserAccessor>(), services?.GetService<IHttpContextAccessor>());
    }

    /// <summary>
    /// Gets the identifier of a person: the name identifier, or the name when there is none.
    /// </summary>
    /// <param name="principal">The principal, or <see langword="null"/>.</param>
    /// <returns>The identifier, or <see langword="null"/>.</returns>
    public static string GetId(ClaimsPrincipal principal)
    {
        return principal?.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal?.FindFirstValue(ClaimTypes.Name);
    }
}
