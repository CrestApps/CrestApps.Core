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
        bool requiresSignedInUser,
        IReadOnlyList<string> permissionNames = null,
        AIToolAccessResource defaultPermissionResource = null)
    {
        Requirement = requirement;
        PolicyType = policyType;
        RequiresSignedInUser = requiresSignedInUser;
        PermissionNames = permissionNames;
        DefaultPermissionResource = defaultPermissionResource;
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
    public bool IsAnonymousSafe => Requirement is null &&
        PolicyType is null &&
        !RequiresSignedInUser &&
        PermissionNames is null &&
        DefaultPermissionResource is null;

    /// <summary>
    /// Gets a value indicating whether the rule is decided by a permission: a fixed requirement, permission names or the
    /// default permission of a record.
    /// </summary>
    public bool IsPermission => Requirement is not null || PermissionNames is not null || DefaultPermissionResource is not null;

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
    /// Gets the names of the permissions any of which lets a caller call the tool, or <see langword="null"/> when the
    /// rule is not made of permission names. The application resolves each name with
    /// <see cref="IAIToolPermissionResolver.ResolveAsync"/>; a name it does not know lets nobody in.
    /// </summary>
    public IReadOnlyList<string> PermissionNames { get; }

    /// <summary>
    /// Gets the record whose default permission lets a caller call the tool, or <see langword="null"/> when the rule is
    /// not a default permission. The application resolves it with <see cref="IAIToolPermissionResolver.ResolveDefaultAsync"/>.
    /// </summary>
    public AIToolAccessResource DefaultPermissionResource { get; }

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

    /// <summary>
    /// Creates the rule of a tool configured as data that the holders of any of the named permissions may call.
    /// </summary>
    /// <param name="permissionNames">The permission names. There must be at least one.</param>
    /// <returns>The rule.</returns>
    public static AIToolAccessRule ForPermissionNames(IEnumerable<string> permissionNames)
    {
        ArgumentNullException.ThrowIfNull(permissionNames);

        var names = permissionNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (names.Length == 0)
        {
            throw new ArgumentException("At least one permission name is required.", nameof(permissionNames));
        }

        return new AIToolAccessRule(null, null, false, names);
    }

    /// <summary>
    /// Creates the rule of a tool configured as data that the holders of its record's default permission may call, such
    /// as a tool instance saved before it had a rule.
    /// </summary>
    /// <param name="resource">The record.</param>
    /// <returns>The rule.</returns>
    public static AIToolAccessRule ForDefaultPermission(AIToolAccessResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        return new AIToolAccessRule(null, null, false, defaultPermissionResource: resource);
    }
}
