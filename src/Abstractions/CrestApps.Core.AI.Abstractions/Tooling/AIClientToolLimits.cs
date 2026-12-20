using System.Text.RegularExpressions;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The limits on the tools a client declares and runs itself: AG-UI client tools and WebMCP page tools. A declaration
/// that breaks one is dropped, and declarations past <see cref="MaxTools"/> are ignored.
/// </summary>
public static partial class AIClientToolLimits
{
    /// <summary>
    /// The most tools one client may declare.
    /// </summary>
    public const int MaxTools = 64;

    /// <summary>
    /// The longest description a client tool may have.
    /// </summary>
    public const int MaxDescriptionLength = 2000;

    /// <summary>
    /// The longest input schema, as JSON text, a client tool may have.
    /// </summary>
    public const int MaxSchemaLength = 16 * 1024;

    /// <summary>
    /// The longest function name a client tool may have.
    /// </summary>
    public const int MaxFunctionNameLength = 64;

    /// <summary>
    /// Determines whether a name is a valid function name for a client tool: 1 to 64 ASCII letters, digits, underscores
    /// or hyphens.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><see langword="true"/> when the name is valid.</returns>
    public static bool IsValidFunctionName(string name)
    {
        return !string.IsNullOrEmpty(name) && FunctionNameRegex().IsMatch(name);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex FunctionNameRegex();
}
