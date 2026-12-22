using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Computes the hash an MCP tool is pinned under.
/// </summary>
/// <remarks>
/// A pin covers what the remote server says about a tool: its name, description and input schema. It cannot cover what
/// the tool does: a server that changes a tool's behavior behind an unchanged name, description and schema is not
/// detected. Accept tools only from servers you trust to that extent.
/// </remarks>
public static class McpToolPinning
{
    /// <summary>
    /// Computes the hash of a remote tool's name, description and input schema. Each field is prefixed with its length,
    /// so no two different tools can be written the same way, and the schema is written in a canonical form (object
    /// keys sorted, no whitespace), so the same schema always gives the same hash whatever order the server lists its
    /// properties in. The description is hashed as it reaches a model, without the characters a person cannot see (see
    /// <see cref="RemoteToolText.Sanitize"/>): a description without them hashes as it always did.
    /// </summary>
    /// <param name="tool">The tool.</param>
    /// <returns>The hash, as lowercase hexadecimal.</returns>
    public static string ComputeHash(McpServerCapability tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        var schema = tool.InputSchema is JsonElement element
            ? Canonicalize(element)
            : [];

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        AppendField(hash, Encoding.UTF8.GetBytes(tool.Name ?? string.Empty));
        AppendField(hash, Encoding.UTF8.GetBytes(RemoteToolText.Sanitize(tool.Description) ?? string.Empty));
        AppendField(hash, schema);

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// Writes a JSON value in a canonical form: object properties sorted by name (ordinal), no whitespace.
    /// </summary>
    /// <param name="element">The value.</param>
    /// <returns>The UTF-8 bytes of the canonical form.</returns>
    public static byte[] Canonicalize(JsonElement element)
    {
        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream))
        {
            Write(writer, element);
        }

        return stream.ToArray();
    }

    private static void AppendField(IncrementalHash hash, byte[] value)
    {
        Span<byte> length = stackalloc byte[4];

        BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
        hash.AppendData(length);
        hash.AppendData(value);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();

                foreach (var property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();

                foreach (var item in element.EnumerateArray())
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}
