using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.A2A;

/// <summary>
/// Reads the access rules of an A2A connection.
/// </summary>
public static class A2AConnectionAccessExtensions
{
    /// <summary>
    /// Creates the access subject of a skill of the connection's agent.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="skillName">The function name the model sees for the skill.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject CreateAccessSubject(this A2AConnection connection, string skillName)
    {
        ArgumentNullException.ThrowIfNull(connection);

        connection.TryGet<A2AConnectionAccessMetadata>(out var access);

        return AIToolAccessSubject.ForA2AAgent(connection.ItemId, skillName, access, connection.DisplayText);
    }
}
