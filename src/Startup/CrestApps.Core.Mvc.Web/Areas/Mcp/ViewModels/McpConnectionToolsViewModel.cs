using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.Mvc.Web.Areas.Mcp.ViewModels;

/// <summary>
/// The tools page of an MCP connection: what its server lists now, compared with the tools an administrator accepted.
/// </summary>
public sealed class McpConnectionToolsViewModel
{
    public string ItemId { get; set; }

    public string DisplayText { get; set; }

    public McpToolReview Review { get; set; } = new();
}
