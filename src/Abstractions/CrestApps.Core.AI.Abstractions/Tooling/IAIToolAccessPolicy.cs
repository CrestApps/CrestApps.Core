namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Decides whether a caller may make one call of a tool, when the answer depends on the record or the arguments, such
/// as "only the caller's own invoice". A tool names its policy with
/// <see cref="AIToolBuilder{TTool}.RequirePolicy{TPolicy}"/>.
/// </summary>
/// <remarks>
/// <para>
/// The policy is resolved from the services of the request. A policy that is not registered is created with its
/// constructor arguments taken from those services, so register it only to choose its lifetime. One class can serve
/// several tools.
/// </para>
/// <para>
/// The <see cref="IAIToolAccessGate"/> asks the policy twice: <see cref="CanOfferAsync"/> before the tool is offered,
/// and <see cref="AuthorizeAsync"/> before each call. A visitor who is not signed in is refused before either runs,
/// unless <see cref="DecidesForVisitors"/> is <see langword="true"/>.
/// </para>
/// </remarks>
public interface IAIToolAccessPolicy
{
    /// <summary>
    /// Gets a value indicating whether the policy also decides for a visitor who is not signed in, such as a phone or
    /// text message customer the policy recognizes from the conversation. The default is <see langword="false"/>: a
    /// visitor is refused before the policy runs, so a policy that forgets to look at the caller does not open its tool
    /// to everyone.
    /// </summary>
    bool DecidesForVisitors => false;

    /// <summary>
    /// Decides whether the tool may be offered to a caller before there is a call: whether the caller could call it for
    /// some record. The checks of one record stay in <see cref="AuthorizeAsync"/>.
    /// </summary>
    /// <remarks>
    /// The default offers the tool to a signed-in caller, a person or a service identity, and to a visitor when the
    /// policy decides for visitors. Override it when a permission without a record says who could ever call the tool, so
    /// a caller who never could is not offered it.
    /// </remarks>
    /// <param name="context">The tool and the caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the tool may be offered.</returns>
    ValueTask<bool> CanOfferAsync(AIToolOfferContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return ValueTask.FromResult(!context.Caller.IsVisitor || DecidesForVisitors);
    }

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
