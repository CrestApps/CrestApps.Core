namespace CrestApps.Core.AI.Connections;

/// <summary>
/// The kinds of connection a chat interaction can select, as given to an <see cref="IAIConnectionSelectionFilter"/>.
/// </summary>
public static class AIConnectionSelectionTypes
{
    /// <summary>
    /// A Model Context Protocol (MCP) client connection.
    /// </summary>
    public const string Mcp = "mcp";

    /// <summary>
    /// An Agent-to-Agent (A2A) connection.
    /// </summary>
    public const string A2A = "a2a";
}
