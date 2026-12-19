using Microsoft.AspNetCore.Authorization;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// A base for a tool policy that declares the permission behind its tool: the tool is offered to every caller who holds
/// the permission without a record, people and service identities alike, and each call is decided by
/// <see cref="AuthorizeAsync"/>, usually for the record the arguments name.
/// </summary>
/// <remarks>
/// A visitor is refused before the policy runs unless <see cref="DecidesForVisitors"/> is <see langword="true"/>.
/// Override <see cref="CanOfferAsync"/> when holding the permission on some records is enough to be offered the tool.
/// The permission is checked with the <see cref="IAuthorizationService"/> the policy is given, not through the gate: a
/// host that overrides <c>DefaultAIToolAccessGate.AuthorizePermissionAsync</c> to check permissions differently must
/// override <see cref="CanOfferAsync"/> here too (or register an <see cref="IAuthorizationService"/> that decides the
/// same way), or the two can disagree.
/// </remarks>
public abstract class AIToolPermissionPolicyBase : IAIToolAccessPolicy
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolPermissionPolicyBase"/> class.
    /// </summary>
    /// <param name="authorizationService">The authorization service that checks the permission.</param>
    protected AIToolPermissionPolicyBase(IAuthorizationService authorizationService)
    {
        ArgumentNullException.ThrowIfNull(authorizationService);

        AuthorizationService = authorizationService;
    }

    /// <summary>
    /// Gets the requirement of the permission behind the tool.
    /// </summary>
    public abstract IAuthorizationRequirement Requirement { get; }

    /// <inheritdoc />
    public virtual bool DecidesForVisitors => false;

    /// <summary>
    /// Gets the authorization service that checks the permission.
    /// </summary>
    protected IAuthorizationService AuthorizationService { get; }

    /// <summary>
    /// Decides whether the tool may be offered: the caller holds <see cref="Requirement"/> without a record.
    /// </summary>
    /// <param name="context">The tool and the caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the tool may be offered.</returns>
    public virtual async ValueTask<bool> CanOfferAsync(AIToolOfferContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var result = await AuthorizationService.AuthorizeAsync(context.Caller.Principal, resource: null, Requirement);

        return result.Succeeded;
    }

    /// <summary>
    /// Decides whether the call may run. An exception refuses the call.
    /// </summary>
    /// <param name="context">The call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decision.</returns>
    public abstract ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default);
}
