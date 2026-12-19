namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Decided whether a call of a tool that declares a permission or a policy may run.
/// </summary>
/// <remarks>
/// The framework no longer asks it: the <see cref="IAIToolAccessGate"/> decides both what a caller is offered and
/// whether each call runs, so the two can never disagree. A host that registered its own authorizer registers its own
/// <see cref="IAIToolAccessGate"/> instead, or derives from the default gate. The default implementation that is still
/// registered hands each call to the gate.
/// </remarks>
[Obsolete("The framework decides through IAIToolAccessGate, which covers both offering and calling a tool. Register an IAIToolAccessGate instead.")]
public interface IAIToolCallAuthorizer
{
    /// <summary>
    /// Decides whether the call may run. An exception refuses the call.
    /// </summary>
    /// <param name="context">The call, with the tool's rule in <see cref="AIToolAccessContext.Rule"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decision.</returns>
    ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default);
}
