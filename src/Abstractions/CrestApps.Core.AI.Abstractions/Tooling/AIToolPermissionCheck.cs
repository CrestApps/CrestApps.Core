using Microsoft.AspNetCore.Authorization;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// A permission as the application's authorization service checks it: the requirements, all of which the caller must
/// meet, and the resource they are checked against, if any. <see cref="IAIToolPermissionResolver"/> turns a permission
/// name, or the default permission of a record, into one.
/// </summary>
public sealed class AIToolPermissionCheck
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolPermissionCheck"/> class with one requirement.
    /// </summary>
    /// <param name="requirement">The requirement.</param>
    /// <param name="resource">The resource the requirement is checked against, or <see langword="null"/>.</param>
    public AIToolPermissionCheck(IAuthorizationRequirement requirement, object resource = null)
        : this([requirement], resource)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolPermissionCheck"/> class.
    /// </summary>
    /// <param name="requirements">The requirements, all of which the caller must meet. There must be at least one.</param>
    /// <param name="resource">The resource the requirements are checked against, or <see langword="null"/>.</param>
    public AIToolPermissionCheck(IEnumerable<IAuthorizationRequirement> requirements, object resource = null)
    {
        ArgumentNullException.ThrowIfNull(requirements);

        Requirements = requirements.Where(requirement => requirement is not null).ToArray();

        if (Requirements.Count == 0)
        {
            throw new ArgumentException("A permission check needs at least one requirement.", nameof(requirements));
        }

        Resource = resource;
    }

    /// <summary>
    /// Gets the requirements, all of which the caller must meet.
    /// </summary>
    public IReadOnlyList<IAuthorizationRequirement> Requirements { get; }

    /// <summary>
    /// Gets the resource the requirements are checked against, or <see langword="null"/>.
    /// </summary>
    public object Resource { get; }
}
