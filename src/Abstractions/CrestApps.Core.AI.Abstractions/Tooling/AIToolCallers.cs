namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Says who may call a tool that is configured as data, such as a tool instance, the tools of an MCP or A2A connection,
/// or an agent profile.
/// </summary>
public enum AIToolCallers
{
    /// <summary>
    /// The holders of the permission the application gives the tool by default (see
    /// <see cref="IAIToolPermissionResolver.ResolveDefaultAsync"/>), such as Orchard Core's per-tool permission. It is
    /// the value of a record saved before it had a rule, so such a record is never open to everyone.
    /// </summary>
    Default,

    /// <summary>
    /// Anyone who reaches a resource that offers the tool, signed in or not.
    /// </summary>
    Anyone,

    /// <summary>
    /// Any signed-in person. A visitor and a service identity may not.
    /// </summary>
    SignedInUsers,

    /// <summary>
    /// The holders of any of the permissions named in <see cref="AIToolCallerSettings.Permissions"/>.
    /// </summary>
    Permissions,
}
