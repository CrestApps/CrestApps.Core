namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Turns the permissions a tool configured as data names into checks the application's authorization service runs.
/// Tool instances, MCP and A2A connections, agent profiles and the MCP server's prompts and resources store who may call
/// them as permission names (see <see cref="AIToolCallerSettings"/>), or as the record's default permission, because the
/// permissions belong to the application, not to the framework.
/// </summary>
/// <remarks>
/// The default implementation treats a permission name as the name of an ASP.NET Core authorization policy and the
/// default permission as the policy named in <c>AIToolPermissionOptions.DefaultPolicyName</c>; it refuses any name it
/// does not know. A host such as Orchard Core implements it to map names to its own permissions and to give each kind of
/// record its own permission (for example <c>AccessAITool_{name}</c> for a tool instance).
/// </remarks>
public interface IAIToolPermissionResolver
{
    /// <summary>
    /// Turns a permission name into the check the application runs.
    /// </summary>
    /// <param name="permissionName">The permission name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The check, or <see langword="null"/> when the name is unknown: then nobody holds it.</returns>
    ValueTask<AIToolPermissionCheck> ResolveAsync(string permissionName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the check of the permission a record has when its rule is <see cref="AIToolCallers.Default"/>.
    /// </summary>
    /// <param name="resource">The record.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The check, or <see langword="null"/> when the application gives such records no permission: then nobody may call it.</returns>
    ValueTask<AIToolPermissionCheck> ResolveDefaultAsync(AIToolAccessResource resource, CancellationToken cancellationToken = default);
}
