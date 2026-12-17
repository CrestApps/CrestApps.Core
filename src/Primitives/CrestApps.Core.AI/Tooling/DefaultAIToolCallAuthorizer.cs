using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIToolCallAuthorizer"/>: the caller must be signed in, and must meet the tool's
/// requirement or pass its policy.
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

        if (!context.IsAuthenticated)
        {
            return AIToolAccessDecision.Refuse();
        }

        if (rule.PolicyType is not null)
        {
            var policy = (IAIToolAccessPolicy)ActivatorUtilities.GetServiceOrCreateInstance(context.Services, rule.PolicyType);

            return await policy.AuthorizeAsync(context, cancellationToken);
        }

        var authorizationService = context.Services.GetRequiredService<IAuthorizationService>();
        var result = await authorizationService.AuthorizeAsync(context.User, resource: null, rule.Requirement);

        return result.Succeeded
            ? AIToolAccessDecision.Allow()
            : AIToolAccessDecision.Refuse();
    }
}
