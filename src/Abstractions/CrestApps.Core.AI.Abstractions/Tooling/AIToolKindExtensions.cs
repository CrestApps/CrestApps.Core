namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Provides the rules that follow from an <see cref="AIToolKind"/>.
/// </summary>
public static class AIToolKindExtensions
{
    /// <summary>
    /// Determines whether a tool of this kind needs a person's approval before each call, unless its registration
    /// says otherwise.
    /// </summary>
    /// <param name="kind">The kind of the tool.</param>
    /// <returns><see langword="true"/> for <see cref="AIToolKind.Destructive"/>, <see cref="AIToolKind.External"/> and <see cref="AIToolKind.Security"/>.</returns>
    public static bool RequiresApproval(this AIToolKind kind)
    {
        return kind is AIToolKind.Destructive or AIToolKind.External or AIToolKind.Security;
    }

    /// <summary>
    /// Determines whether a setting that exposes every tool (such as <c>ExposeAllTools</c> of the MCP server and of
    /// WebMCP) includes a tool of this kind. A tool that is left out is still exposed when the setting names it.
    /// </summary>
    /// <param name="kind">The kind of the tool.</param>
    /// <returns><see langword="false"/> for <see cref="AIToolKind.Destructive"/> and <see cref="AIToolKind.Security"/>; otherwise <see langword="true"/>.</returns>
    public static bool IsExposedWithAllTools(this AIToolKind kind)
    {
        return kind is not (AIToolKind.Destructive or AIToolKind.Security);
    }

    /// <summary>
    /// Gets how much a tool of this kind can do, to compare two kinds: <see cref="AIToolKind.Unspecified"/> is the least,
    /// then <see cref="AIToolKind.Read"/>, <see cref="AIToolKind.Write"/>, <see cref="AIToolKind.External"/>,
    /// <see cref="AIToolKind.Destructive"/> and <see cref="AIToolKind.Security"/>.
    /// </summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The rank, from 0 to 5.</returns>
    public static int GetRank(this AIToolKind kind)
    {
        return kind switch
        {
            AIToolKind.Read => 1,
            AIToolKind.Write => 2,
            AIToolKind.External => 3,
            AIToolKind.Destructive => 4,
            AIToolKind.Security => 5,
            _ => 0,
        };
    }

    /// <summary>
    /// Gets the kind of the two that can do more (see <see cref="GetRank"/>), such as the kind a source requires at least
    /// and the kind a person chose.
    /// </summary>
    /// <param name="kind">The first kind.</param>
    /// <param name="other">The second kind.</param>
    /// <returns>The kind with the higher rank.</returns>
    public static AIToolKind Max(this AIToolKind kind, AIToolKind other)
    {
        return other.GetRank() > kind.GetRank() ? other : kind;
    }
}
