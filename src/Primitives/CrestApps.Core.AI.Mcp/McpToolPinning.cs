using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Computes the hash an MCP tool is pinned under.
/// </summary>
public static class McpToolPinning
{
    /// <summary>
    /// Computes the hash of a remote tool's name, description and input schema. The schema is written without whitespace
    /// so the same schema always gives the same hash.
    /// </summary>
    /// <param name="tool">The tool.</param>
    /// <returns>The hash, as lowercase hexadecimal.</returns>
    public static string ComputeHash(McpServerCapability tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        var schema = tool.InputSchema is JsonElement element
            ? JsonSerializer.Serialize(element)
            : string.Empty;

        var text = string.Concat(tool.Name, "\n", tool.Description, "\n", schema);

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
