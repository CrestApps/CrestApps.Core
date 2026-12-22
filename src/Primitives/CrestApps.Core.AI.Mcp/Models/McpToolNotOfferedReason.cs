namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// Why a remote tool is not offered to a model even once it is accepted, for a review page to show beside it.
/// </summary>
public enum McpToolNotOfferedReason
{
    /// <summary>
    /// Nothing keeps the tool from being offered once it is accepted.
    /// </summary>
    None,

    /// <summary>
    /// A name, an enum or const value, or a pattern in the tool's input schema has characters a person cannot see (see
    /// <see cref="CrestApps.Core.AI.Tooling.RemoteToolText.HasHiddenContractText"/>). Such text is sent to a model as the
    /// server wrote it, so the tool is never offered.
    /// </summary>
    HiddenSchemaText,

    /// <summary>
    /// The server lists more than <see cref="Services.DefaultMcpToolPinService.MaxToolsPerListing"/> tools, so the
    /// connection offers none of them.
    /// </summary>
    TooManyTools,
}
