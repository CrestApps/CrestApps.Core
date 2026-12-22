using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Tools;

internal static class AIMemoryToolHelpers
{
    /// <summary>
    /// Gets the id of the signed-in user whose memories the tools may use. A visitor and a service identity have none,
    /// even when a signed-in staff member's request started the work.
    /// </summary>
    /// <param name="services">The services of the call.</param>
    /// <returns>The user's id, or <see langword="null"/>.</returns>
    public static string GetCurrentUserId(IServiceProvider services = null)
    {
        // The caller of this call decides first: the turn's user was read before the work took another identity.
        if (services?.GetService<IUserAccessor>()?.User is { } caller &&
            AIToolCaller.FromPrincipal(caller).Trust != AIToolCallerTrust.User)
        {
            return null;
        }

        var invocationContext = AIInvocationScope.Current;

        if (invocationContext?.Items.TryGetValue(MemoryConstants.CompletionContextKeys.UserId, out var userId) == true)
        {
            return userId as string;
        }

        return AICurrentUser.GetId(AICurrentUser.Get(services));
    }
}
