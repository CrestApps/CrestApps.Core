using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The result of a tool-materialization pass.
/// </summary>
public sealed class ToolMaterializationResult
{
    /// <summary>
    /// Gets the materialized tools, de-duplicated by function name and ordered so local/system tools
    /// precede MCP tools.
    /// </summary>
    public IReadOnlyList<AITool> Tools { get; init; } = [];

    /// <summary>
    /// Gets an empty list. The tools the caller may not use are left out without a trace, by the registry and the
    /// materializer, so nothing reports their names.
    /// </summary>
    [Obsolete("The tools a caller may not use are left out without a trace. This list is always empty.")]
    public IReadOnlyList<string> DeniedToolNames { get; init; } = [];
}
