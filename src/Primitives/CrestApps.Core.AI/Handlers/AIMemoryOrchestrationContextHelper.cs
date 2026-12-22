using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.AspNetCore.Http;

namespace CrestApps.Core.AI.Handlers;

internal static class AIMemoryOrchestrationContextHelper
{
    /// <summary>
    /// Gets the id of the signed-in user the work runs for. A visitor and a service identity have no memory, even when a
    /// signed-in staff member's request started the work.
    /// </summary>
    /// <param name="userAccessor">The accessor of the caller, or <see langword="null"/>.</param>
    /// <param name="httpContextAccessor">The http context accessor.</param>
    public static string GetAuthenticatedUserId(IUserAccessor userAccessor, IHttpContextAccessor httpContextAccessor)
    {
        return AICurrentUser.GetId(AICurrentUser.Get(userAccessor, httpContextAccessor));
    }

    /// <summary>
    /// Determines whether enabled.
    /// </summary>
    /// <param name="resource">The resource.</param>
    /// <param name="chatInteractionMemoryOptions">The chat interaction memory options.</param>
    public static bool IsEnabled(object resource, ChatInteractionMemoryOptions chatInteractionMemoryOptions)
    {
        if (resource is AIProfile profile)
        {
            return profile.TryGet<MemoryMetadata>(out var metadata) && metadata.EnableUserMemory == true;
        }

        if (resource is ChatInteraction)
        {
            return chatInteractionMemoryOptions.EnableUserMemory;
        }

        return false;
    }
}
