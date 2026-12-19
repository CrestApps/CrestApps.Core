using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Generates a structured system prompt describing MCP server capabilities.
/// The generated prompt is injected into the model context so the AI can reason
/// about when to invoke MCP capabilities via the unified mcp-invoke tool.
/// </summary>
/// <remarks>
/// Pass only the tools the connection offers: filter each connection's capabilities with
/// <see cref="McpToolPinServiceExtensions.GetOfferedCapabilitiesAsync"/> first, so a tool an administrator has not
/// accepted, or that changed since, is not described. Remote names, URIs and descriptions are cut and marked as
/// untrusted text in the prompt.
/// </remarks>
public interface IMcpMetadataPromptGenerator
{
    /// <summary>
    /// Generates a system prompt describing the given MCP server capabilities.
    /// </summary>
    /// <param name="capabilities">The capabilities of all active MCP connections.</param>
    /// <returns>
    /// A structured text prompt suitable for inclusion in the system message,
    /// or <c>null</c> if there are no capabilities to describe.
    /// </returns>
    string Generate(IReadOnlyList<McpServerCapabilities> capabilities);
}
