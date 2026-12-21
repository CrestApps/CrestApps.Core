namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// The remote tools of an MCP connection an administrator accepted, as a hash of each tool's name, description and input
/// schema, stored in the connection's <see cref="ExtensibleEntity.Properties"/>. A tool whose hash differs from the
/// accepted one, or that is new, is not offered until it is accepted, so a remote server cannot change what a tool says or
/// takes after it was approved (a "rug pull").
/// </summary>
public sealed class McpConnectionToolPins
{
    /// <summary>
    /// Gets or sets the accepted tools: the hash of each, keyed by its name on the remote server.
    /// </summary>
    public Dictionary<string, string> Tools { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets when the tools were accepted, in UTC.
    /// </summary>
    public DateTime? AcceptedUtc { get; set; }

    /// <summary>
    /// Gets or sets the identity name of whoever last changed the pins, or <see langword="null"/> when nobody was named
    /// (a recipe, or pins stored before who changed them was kept).
    /// </summary>
    public string AcceptedBy { get; set; }

    /// <summary>
    /// Gets or sets the stable id (the name identifier claim) of whoever last changed the pins, or <see langword="null"/>.
    /// </summary>
    public string AcceptedById { get; set; }
}
