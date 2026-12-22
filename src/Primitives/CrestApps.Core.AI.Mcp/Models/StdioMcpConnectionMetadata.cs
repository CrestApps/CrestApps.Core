namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// Represents the stdio MCP Connection Metadata.
/// </summary>
public sealed class StdioMcpConnectionMetadata
{
    /// <summary>
    /// Gets or sets the command.
    /// </summary>
    public string Command { get; set; }

    /// <summary>
    /// Gets or sets the arguments.
    /// </summary>
    public string[] Arguments { get; set; }

    /// <summary>
    /// Gets or sets the working Directory.
    /// </summary>
    public string WorkingDirectory { get; set; }

    /// <summary>
    /// Gets or sets the environment Variables.
    /// </summary>
    public Dictionary<string, string> EnvironmentVariables { get; set; }

    /// <summary>
    /// Determines whether other settings start the same program the same way: the same command, arguments in the same
    /// order, working directory and environment variables. The environment counts because it can decide what runs, such
    /// as through <c>PATH</c> or <c>NODE_OPTIONS</c>. Tools accepted from one program do not hold for another.
    /// </summary>
    /// <param name="other">The settings to compare with.</param>
    /// <returns><see langword="true"/> when both start the same program the same way.</returns>
    public bool StartsSameProgram(StdioMcpConnectionMetadata other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return IsSameText(Command, other.Command) &&
            IsSameText(WorkingDirectory, other.WorkingDirectory) &&
            (Arguments ?? []).SequenceEqual(other.Arguments ?? [], StringComparer.Ordinal) &&
            HasSameEnvironment(EnvironmentVariables ?? [], other.EnvironmentVariables ?? []);
    }

    private static bool IsSameText(string current, string next)
    {
        return string.Equals(current?.Trim() ?? string.Empty, next?.Trim() ?? string.Empty, StringComparison.Ordinal);
    }

    private static bool HasSameEnvironment(Dictionary<string, string> current, Dictionary<string, string> next)
    {
        return current.Count == next.Count &&
            current.All(variable =>
                next.TryGetValue(variable.Key, out var value) &&
                string.Equals(variable.Value ?? string.Empty, value ?? string.Empty, StringComparison.Ordinal));
    }
}
