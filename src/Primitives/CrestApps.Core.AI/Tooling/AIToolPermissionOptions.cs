namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Configures how <see cref="DefaultAIToolPermissionResolver"/> resolves the permissions tools configured as data name.
/// </summary>
public sealed class AIToolPermissionOptions
{
    /// <summary>
    /// Gets or sets the name of the authorization policy that stands for the default permission of every tool configured as
    /// data whose rule is <see cref="AIToolCallers.Default"/> (tool instances, MCP and A2A connections, agent profiles,
    /// MCP prompts and resources), such as a policy that requires an administrator. The default, <see langword="null"/>,
    /// lets nobody call such a tool until it is given a rule of its own.
    /// </summary>
    public string DefaultPolicyName { get; set; }
}
