namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Who may call a tool that is configured as data, as it is stored on the record (a tool instance, an MCP or A2A
/// connection, an agent profile, an MCP prompt or resource). The default, <see cref="AIToolCallers.Default"/>, is what a
/// record saved before it had a rule reads as.
/// </summary>
public class AIToolCallerSettings
{
    /// <summary>
    /// Gets or sets who may call the tool.
    /// </summary>
    public AIToolCallers Callers { get; set; }

    /// <summary>
    /// Gets or sets the names of the permissions that let a caller call the tool, any of which is enough, when
    /// <see cref="Callers"/> is <see cref="AIToolCallers.Permissions"/>. The application resolves each name (see
    /// <see cref="IAIToolPermissionResolver"/>); a name it does not know lets nobody in.
    /// </summary>
    public List<string> Permissions { get; set; } = [];

    /// <summary>
    /// Gets the permission names, trimmed, without empty names and duplicates.
    /// </summary>
    /// <returns>The permission names.</returns>
    public IReadOnlyList<string> GetPermissionNames()
    {
        if (Permissions is null || Permissions.Count == 0)
        {
            return [];
        }

        return Permissions
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Creates the rule the <see cref="IAIToolAccessGate"/> reads from these settings. <see cref="AIToolCallers.Permissions"/>
    /// without a permission name falls back to the record's default permission, never to everyone.
    /// </summary>
    /// <param name="resource">The record the settings belong to.</param>
    /// <returns>The rule.</returns>
    public AIToolAccessRule ToAccessRule(AIToolAccessResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        return Callers switch
        {
            AIToolCallers.Anyone => AIToolAccessRule.AnonymousSafe,
            AIToolCallers.SignedInUsers => AIToolAccessRule.SignedInUser,
            AIToolCallers.Permissions when GetPermissionNames() is { Count: > 0 } names => AIToolAccessRule.ForPermissionNames(names),
            _ => AIToolAccessRule.ForDefaultPermission(resource),
        };
    }
}
