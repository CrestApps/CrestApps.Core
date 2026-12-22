using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Gives a tool the completion context it was offered for, so a tool that reaches what the request selected (its MCP
/// or A2A connections, its agents) checks a call against that selection: the same one that decided to offer it.
/// </summary>
/// <remarks>
/// <para>
/// The ambient <c>AIInvocationScope.Current.CompletionContext</c> is not that context everywhere: inside an agent it
/// is the caller's, and a caller that runs a completion without a chat may have none.
/// </para>
/// <para>
/// Only some tools get a binding: the system tools that <c>SystemToolRegistryProvider</c> offers for the
/// <see cref="AIToolPurposes.McpInvoke"/> and <see cref="AIToolPurposes.AgentDiscovery"/> purposes (<c>mcp_invoke</c>,
/// <c>listAvailableAgents</c>, <c>findAgentForTask</c> and <c>findToolsForTask</c>). There is no way yet for another
/// tool to ask for one; every other tool reads <see langword="null"/>. The binding lasts for one call.
/// </para>
/// </remarks>
public static class AIToolOfferedContextExtensions
{
    private static readonly object _contextKey = new();

    /// <summary>
    /// Gets the completion context the tool was offered for.
    /// </summary>
    /// <param name="arguments">The arguments the tool was invoked with.</param>
    /// <returns>
    /// The context, or <see langword="null"/> when the tool was not offered through a tool registry that binds it to
    /// one, which today is only the case for the tools of the <see cref="AIToolPurposes.McpInvoke"/> and
    /// <see cref="AIToolPurposes.AgentDiscovery"/> purposes. A tool that needs the selection of its request refuses the
    /// call then.
    /// </returns>
    public static AICompletionContext GetOfferedCompletionContext(this AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        return arguments.Context is { } context && context.TryGetValue(_contextKey, out var value)
            ? value as AICompletionContext
            : null;
    }

    /// <summary>
    /// Sets the completion context the tool was offered for. The rest of <see cref="AIFunctionArguments.Context"/> is
    /// kept.
    /// </summary>
    /// <param name="arguments">The arguments the tool is invoked with.</param>
    /// <param name="completionContext">The context the tool was offered for.</param>
    internal static void SetOfferedCompletionContext(this AIFunctionArguments arguments, AICompletionContext completionContext)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (arguments.Context is null)
        {
            arguments.Context = new Dictionary<object, object>();
        }
        else if (arguments.Context.IsReadOnly)
        {
            arguments.Context = new Dictionary<object, object>(arguments.Context);
        }

        arguments.Context[_contextKey] = completionContext;
    }

    /// <summary>
    /// Removes the completion context the tool was offered for, keeping the rest of
    /// <see cref="AIFunctionArguments.Context"/>.
    /// </summary>
    /// <param name="arguments">The arguments the tool was invoked with.</param>
    internal static void RemoveOfferedCompletionContext(this AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (arguments.Context is { IsReadOnly: false } context)
        {
            context.Remove(_contextKey);
        }
    }
}
