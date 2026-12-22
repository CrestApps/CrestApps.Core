using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// Who may list and read a prompt or a resource the MCP server exposes from its catalog, stored in the entry's
/// <see cref="ExtensibleEntity.Properties"/>. An entry saved without it needs its default permission (the application's
/// <see cref="IAIToolPermissionResolver.ResolveDefaultAsync"/> for an <see cref="AIToolAccessResourceType.McpPrompt"/> or
/// <see cref="AIToolAccessResourceType.McpResource"/>).
/// </summary>
public sealed class McpCapabilityAccessMetadata : AIToolCallerSettings
{
}
