using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIToolCallAuthorizer"/>. The application's authorization service decides about a
/// permission, also for a visitor who is not signed in. Only a signed-in caller gets to a policy. A call nobody makes
/// is refused.
/// </summary>
internal sealed class DefaultAIToolCallAuthorizer : IAIToolCallAuthorizer
{
    /// <summary>
    /// Decides whether the call may run.
    /// </summary>
    /// <param name="context">The call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decision.</returns>
    public async ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var rule = context.Rule;

        if (rule is null)
        {
            return AIToolAccessDecision.Refuse();
        }

        if (rule.IsAnonymousSafe)
        {
            return AIToolAccessDecision.Allow();
        }

        // Nobody makes the call, as in background work, so there is nobody to check.
        if (context.User is null)
        {
            return AIToolAccessDecision.Refuse();
        }

        if (rule.PolicyType is not null)
        {
            // A policy that forgets to look at the caller must not open its tool to visitors.
            if (!context.IsAuthenticated)
            {
                return AIToolAccessDecision.Refuse();
            }

            var policy = (IAIToolAccessPolicy)ActivatorUtilities.GetServiceOrCreateInstance(context.Services, rule.PolicyType);

            return await policy.AuthorizeAsync(context, cancellationToken);
        }

        // A visitor is checked too: an application can grant a permission to callers who are not signed in.
        var authorizationService = context.Services.GetRequiredService<IAuthorizationService>();
        var result = await authorizationService.AuthorizeAsync(context.User, resource: null, rule.Requirement);

        return result.Succeeded
            ? AIToolAccessDecision.Allow()
            : AIToolAccessDecision.Refuse();
    }
}
