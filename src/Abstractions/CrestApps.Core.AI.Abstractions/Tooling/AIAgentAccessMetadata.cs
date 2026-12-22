namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Who may call an agent profile, stored in the profile's <see cref="ExtensibleEntity.Properties"/>. The gate checks it
/// when the agent is offered (ticked on a profile or always available) and when it is called. A profile saved without it
/// needs its default permission (the application's <see cref="IAIToolPermissionResolver.ResolveDefaultAsync"/> for an
/// <see cref="AIToolAccessResourceType.AgentProfile"/>), such as Orchard Core's <c>AccessAIAgent_{name}</c>.
/// </summary>
public sealed class AIAgentAccessMetadata : AIToolCallerSettings
{
}
