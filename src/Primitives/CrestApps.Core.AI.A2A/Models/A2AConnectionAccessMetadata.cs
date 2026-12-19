using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.A2A.Models;

/// <summary>
/// Who may call the agent of an A2A connection, what it does and whether each call needs an approval, stored in the
/// connection's <see cref="ExtensibleEntity.Properties"/>. A connection saved without it needs its default permission, is
/// <see cref="AIToolKind.External"/> and needs an approval.
/// </summary>
public sealed class A2AConnectionAccessMetadata : AIToolConnectionAccessSettings
{
}
