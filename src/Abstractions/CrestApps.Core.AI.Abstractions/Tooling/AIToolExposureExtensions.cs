namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The rule that decides whether a registered tool is given to a client that calls tools directly, such as an MCP
/// client of the site's MCP server or a browser agent over WebMCP. Both use the same rule.
/// </summary>
public static class AIToolExposureExtensions
{
    /// <summary>
    /// Determines whether a client that calls tools directly may list and call the tool.
    /// </summary>
    /// <remarks>
    /// A tool that requires an approval is never given, even when <paramref name="namedTools"/> names it: the client
    /// calls it directly and nobody can be asked to approve the call. Any other tool is given when
    /// <paramref name="namedTools"/> names it (by its name or one of its aliases), or when every tool is exposed and the
    /// tool declares a kind that is not destructive or security. A tool that declares no kind is given only when it is
    /// named, because nothing says what it does.
    /// </remarks>
    /// <param name="definition">The definition of the tool.</param>
    /// <param name="name">The name the tool is registered under.</param>
    /// <param name="exposeAll">Whether the setting exposes every tool.</param>
    /// <param name="namedTools">The tool names the setting lists. Use a set that compares names without regard to case.</param>
    /// <returns><see langword="true"/> when the client may list and call the tool.</returns>
    public static bool IsExposedToDirectClients(
        this AIToolDefinitionEntry definition,
        string name,
        bool exposeAll,
        ISet<string> namedTools)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(namedTools);

        if (definition.RequiresApproval)
        {
            return false;
        }

        if ((name is not null && namedTools.Contains(name)) || definition.IsNamedIn(namedTools))
        {
            return true;
        }

        return exposeAll &&
            definition.Kind != AIToolKind.Unspecified &&
            definition.Kind.IsExposedWithAllTools();
    }

    /// <summary>
    /// Determines whether a tool instance is listed and callable by a client that calls tools directly (an MCP or WebMCP
    /// client): the instance is exposed on that channel (<see cref="AIToolInstanceEffectiveAccess.ExposeToMcp"/> or
    /// <see cref="AIToolInstanceEffectiveAccess.ExposeToWebMcp"/>), needs no approval (nobody can approve a direct
    /// client's call), and the settings name it or expose every tool of a kind they may expose that way. Whether the
    /// client may use it is asked of <see cref="IAIToolAccessGate"/> next.
    /// </summary>
    /// <param name="access">The effective access of the instance.</param>
    /// <param name="exposedOnChannel">Whether the instance is exposed on the client's channel.</param>
    /// <param name="exposeAll">Whether the settings expose every tool.</param>
    /// <param name="namedTools">The names the settings list.</param>
    /// <param name="names">The names the instance goes by: its function name and its own name.</param>
    /// <returns><see langword="true"/> when the instance is listed and callable.</returns>
    public static bool IsExposedToDirectClients(
        this AIToolInstanceEffectiveAccess access,
        bool exposedOnChannel,
        bool exposeAll,
        ISet<string> namedTools,
        params string[] names)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(namedTools);

        if (!exposedOnChannel || access.RequiresApproval)
        {
            return false;
        }

        foreach (var name in names)
        {
            if (!string.IsNullOrEmpty(name) && namedTools.Contains(name))
            {
                return true;
            }
        }

        return exposeAll &&
            access.Kind != AIToolKind.Unspecified &&
            access.Kind.IsExposedWithAllTools();
    }
}
