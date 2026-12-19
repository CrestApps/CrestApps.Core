namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Decides, together with the <see cref="IAIToolAccessGate"/>, whether a call of a tool that declares a permission or a
/// policy may run.
/// </summary>
/// <remarks>
/// The <see cref="IAIToolAccessGate"/> decides both what a caller is offered and whether each call runs. An authorizer
/// a host still registers is asked about each call after the gate allowed it, and both must allow it, so a host that
/// meant to refuse calls with it still does. It is not asked about offers: move its logic into the gate (derive from
/// <c>DefaultAIToolAccessGate</c>) so a tool it refuses is not offered either. The default implementation hands each
/// call to the gate and is not asked.
/// </remarks>
[Obsolete("The framework decides through IAIToolAccessGate, which covers both offering and calling a tool. Derive from DefaultAIToolAccessGate and override AuthorizePermissionAsync or AuthorizePolicyAsync, or register an IAIToolAccessGate. An authorizer that is still registered is asked about each call of a tool that needs a permission or a policy, after the gate, and both must allow it; it does not decide offers.")]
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
