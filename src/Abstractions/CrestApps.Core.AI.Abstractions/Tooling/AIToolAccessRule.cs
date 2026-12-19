using Microsoft.AspNetCore.Authorization;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Says who may call an AI tool. A tool registered in code declares one rule when it is registered, with
/// <see cref="AIToolBuilder{TTool}.AnonymousSafe"/>, <see cref="AIToolBuilder{TTool}.RequireSignedInUser"/>,
/// <see cref="AIToolBuilder{TTool}.RequirePermission"/> or <see cref="AIToolBuilder{TTool}.RequirePolicy{TPolicy}"/>.
/// The <see cref="IAIToolAccessGate"/> reads the rule to decide which tools a caller is offered and whether each call
/// runs, whichever way the call came in. The tool itself does not check who is calling.
/// </summary>
public sealed class AIToolAccessRule
{
    private AIToolAccessRule(
        IAuthorizationRequirement requirement,
        Type policyType,
        bool requiresSignedInUser)
    {
        Requirement = requirement;
        PolicyType = policyType;
        RequiresSignedInUser = requiresSignedInUser;
    }

    /// <summary>
    /// Gets the rule of a tool that anyone may call, signed in or not. It fits a tool that only reads public data or
    /// acts on the caller's own session.
    /// </summary>
    public static AIToolAccessRule AnonymousSafe { get; } = new(null, null, false);

    /// <summary>
    /// Gets the rule of a tool that any signed-in person may call. A visitor and a service identity (see
    /// <see cref="AIServiceIdentity"/>) may not: a service identity is not a person.
    /// </summary>
    public static AIToolAccessRule SignedInUser { get; } = new(null, null, true);

    /// <summary>
    /// Gets a value indicating whether anyone may call the tool. No check runs for such a tool.
    /// </summary>
    public bool IsAnonymousSafe => Requirement is null && PolicyType is null && !RequiresSignedInUser;

    /// <summary>
    /// Gets a value indicating whether only a signed-in person may call the tool (see <see cref="SignedInUser"/>).
    /// </summary>
    public bool RequiresSignedInUser { get; }

    /// <summary>
    /// Gets the requirement the caller must meet, or <see langword="null"/> when the rule is not a permission.
    /// </summary>
    public IAuthorizationRequirement Requirement { get; }

    /// <summary>
    /// Gets the type of the <see cref="IAIToolAccessPolicy"/> that decides each call, or <see langword="null"/> when
    /// the rule is not a policy.
    /// </summary>
    public Type PolicyType { get; }

    /// <summary>
    /// Creates the rule of a tool that needs one fixed permission.
    /// </summary>
    /// <param name="requirement">The requirement the caller must meet.</param>
    /// <returns>The rule.</returns>
    public static AIToolAccessRule ForPermission(IAuthorizationRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(requirement);

        return new AIToolAccessRule(requirement, null, false);
    }

    /// <summary>
    /// Creates the rule of a tool whose access depends on the record or the arguments of the call.
    /// </summary>
    /// <typeparam name="TPolicy">The policy that decides each call.</typeparam>
    /// <returns>The rule.</returns>
    public static AIToolAccessRule ForPolicy<TPolicy>()
        where TPolicy : class, IAIToolAccessPolicy
    {
        return new AIToolAccessRule(null, typeof(TPolicy), false);
    }
}
