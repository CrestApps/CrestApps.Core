namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Decides whether a caller may make one call of a tool, when the answer depends on the record or the arguments, such
/// as "only the caller's own invoice". A tool names its policy with
/// <see cref="AIToolBuilder{TTool}.RequirePolicy{TPolicy}"/>.
/// </summary>
/// <remarks>
/// The policy is resolved from the services of the call. A policy that is not registered is created with its
/// constructor arguments taken from those services, so register it only to choose its lifetime. One class can serve
/// several tools.
/// </remarks>
public interface IAIToolAccessPolicy
{
    /// <summary>
    /// Decides whether the call may run. An exception refuses the call.
    /// </summary>
    /// <param name="context">The call: who makes it, which tool it is for and the arguments the model chose.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The decision. Pass the record the policy loaded to <see cref="AIToolAccessDecision.Allow"/>, so the tool does
    /// not load it again.
    /// </returns>
    ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default);
}
