namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Reads the access rules of tool instances with what their sources require, from <see cref="AIOptions"/>.
/// </summary>
public static class AIToolInstanceAccessExtensions
{
    /// <summary>
    /// Gets what a tool instance source requires of its instances. An unknown source requires what a source that declares
    /// nothing requires: instances that write data and that cannot be opened to anyone.
    /// </summary>
    /// <param name="options">The AI options.</param>
    /// <param name="source">The name of the source.</param>
    /// <returns>What the source requires.</returns>
    public static AIToolInstanceSourceAccess GetToolInstanceSourceAccess(this AIOptions options, string source)
    {
        if (options is not null &&
            !string.IsNullOrEmpty(source) &&
            options.ToolInstanceSources.TryGetValue(source, out var entry) &&
            entry.Access is not null)
        {
            return entry.Access;
        }

        return new AIToolInstanceSourceAccess();
    }

    /// <summary>
    /// Gets the access rules that apply to a tool instance.
    /// </summary>
    /// <param name="options">The AI options.</param>
    /// <param name="instance">The instance.</param>
    /// <returns>The rules.</returns>
    public static AIToolInstanceEffectiveAccess GetEffectiveAccess(this AIOptions options, AIToolInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);

        return AIToolInstanceEffectiveAccess.Resolve(instance, options.GetToolInstanceSourceAccess(instance.Source));
    }

    /// <summary>
    /// Creates the access subject of a tool instance, with the rules that apply to it.
    /// </summary>
    /// <param name="options">The AI options.</param>
    /// <param name="instance">The instance.</param>
    /// <param name="functionName">The function name the model sees, or <see langword="null"/> for the instance's own.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject CreateToolInstanceSubject(this AIOptions options, AIToolInstance instance, string functionName = null)
    {
        ArgumentNullException.ThrowIfNull(instance);

        return AIToolAccessSubject.ForToolInstance(
            instance,
            functionName ?? instance.GetFunctionName(),
            options.GetToolInstanceSourceAccess(instance.Source));
    }
}
