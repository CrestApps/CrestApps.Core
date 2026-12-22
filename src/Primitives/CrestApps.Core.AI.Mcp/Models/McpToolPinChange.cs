namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// How one remote tool compares with the tools accepted on its MCP connection, for an editor that shows the changes to
/// accept. Pass the changes the administrator accepted back to <see cref="IMcpToolPinService.AcceptChangesAsync"/>, so
/// what is pinned is what they reviewed, even if the server changed the tool since.
/// </summary>
/// <param name="Name">The name of the tool on the remote server.</param>
/// <param name="State">How it compares.</param>
/// <param name="Tool">The tool as the remote server lists it now, or <see langword="null"/> when it was removed.</param>
/// <param name="Hash">The hash of the tool as it is listed now (see <see cref="McpToolPinning"/>), or
/// <see langword="null"/> when it was removed.</param>
public sealed record McpToolPinChange(string Name, McpToolPinState State, McpServerCapability Tool, string Hash);
