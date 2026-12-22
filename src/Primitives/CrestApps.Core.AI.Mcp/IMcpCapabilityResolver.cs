using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Resolves which MCP capabilities are semantically relevant to a user prompt
/// using in-memory vector similarity search over cached capability embeddings.
/// This runs before intent detection to provide the intent model with relevant
/// capability context for more accurate routing decisions.
/// </summary>
/// <remarks>
/// A connection is resolved only for a caller who may use it: the access gate offers the caller the connection's own rule
/// or the per-tool override of one of its tools. A caller a single tool override opens the connection to gets all of its
/// prompts and resources here, not just that tool's. Tools are still offered one by one by the tool registry, so a host
/// that shows prompts or resources to such callers decides what they may see.
/// </remarks>
public interface IMcpCapabilityResolver
{
    /// <summary>
    /// Resolves MCP capabilities that are semantically relevant to the given user prompt.
    /// </summary>
    /// <param name="prompt">The user's input prompt.</param>
    /// <param name="clientName">The AI client name for embedding generation.</param>
    /// <param name="mcpConnectionIds">The MCP connection IDs configured for the current profile.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>
    /// A <see cref="McpCapabilityResolutionResult"/> containing the top matching capabilities,
    /// or an empty result if no capabilities match above the configured threshold.
    /// </returns>
    Task<McpCapabilityResolutionResult> ResolveAsync(
        string prompt,
        string clientName,
        string[] mcpConnectionIds,
        CancellationToken cancellationToken = default);
}
