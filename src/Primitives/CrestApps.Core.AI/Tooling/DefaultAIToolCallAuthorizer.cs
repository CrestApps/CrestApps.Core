using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Tooling;

#pragma warning disable CS0618 // IAIToolCallAuthorizer is obsolete; this keeps it working for code that still resolves it.
/// <summary>
/// The default <see cref="IAIToolCallAuthorizer"/>, kept for code that still resolves it. It hands each call to the
/// <see cref="IAIToolAccessGate"/> of the call's services, so it decides exactly as the framework does.
/// </summary>
internal sealed class DefaultAIToolCallAuthorizer : IAIToolCallAuthorizer
{
    /// <summary>
    /// Decides whether the call may run.
    /// </summary>
    /// <param name="context">The call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decision.</returns>
    public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Services.GetRequiredService<IAIToolAccessGate>()
            .CanCallAsync(context.Subject, context.Caller, context.Arguments, cancellationToken);
    }
}
#pragma warning restore CS0618
