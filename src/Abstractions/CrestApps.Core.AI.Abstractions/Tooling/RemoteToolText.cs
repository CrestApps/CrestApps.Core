using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Keeps text a remote server wrote, such as the description of an MCP tool or of an A2A agent's skill, from taking over
/// a prompt: characters a person cannot see are removed, it is cut to a length and, where it is put among instructions,
/// marked as data from the remote server.
/// </summary>
/// <remarks>
/// The characters removed are those that can carry an instruction a person reviewing the text does not see: Unicode tag
/// characters (U+E0000 to U+E007F), zero-width characters (U+200B to U+200F, U+2060 to U+2064 and U+FEFF), bidirectional
/// controls (U+202A to U+202E and U+2066 to U+2069), variation selectors (U+FE00 to U+FE0F and U+E0100 to U+E01EF), the
/// soft hyphen (U+00AD), the Mongolian vowel separator (U+180E), the combining grapheme joiner (U+034F), the Hangul
/// fillers (U+115F, U+1160, U+3164 and U+FFA0) and the interlinear annotation characters (U+FFF9 to U+FFFB).
/// </remarks>
public static class RemoteToolText
{
    /// <summary>
    /// The most characters of a remote description that reach a model.
    /// </summary>
    public const int MaxDescriptionLength = 1024;

    /// <summary>
    /// The longest remote name or URI put in a prompt, in characters.
    /// </summary>
    public const int MaxNameLength = 256;

    /// <summary>
    /// The longest name a remote tool may be offered under, in characters.
    /// </summary>
    public const int MaxToolNameLength = 64;

    /// <summary>
    /// The longest name the MCP specification allows for a tool, in characters.
    /// </summary>
    public const int MaxMcpToolNameLength = 128;

    /// <summary>
    /// Determines whether a remote tool may be offered under a name: 1 to <see cref="MaxToolNameLength"/> ASCII letters,
    /// digits, underscores or hyphens (<c>^[a-zA-Z0-9_-]{1,64}$</c>), the names every model provider accepts. A tool
    /// under any other name would make the provider refuse the whole request, and a name of letters from other
    /// alphabets can look like the name of another tool.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><see langword="true"/> when the name may be offered.</returns>
    public static bool IsValidToolName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxToolNameLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Determines whether a name is one the MCP specification allows for a tool: 1 to
    /// <see cref="MaxMcpToolNameLength"/> ASCII letters, digits, underscores, hyphens or dots. It is the check for a
    /// remote tool named in an argument, as <c>mcp_invoke</c> takes it, where the name never becomes a function name of
    /// the model provider, so a dotted name such as <c>db.query</c> is allowed.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><see langword="true"/> when the name is a valid MCP tool name.</returns>
    public static bool IsValidMcpToolName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxMcpToolNameLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-' && c != '.')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Removes the characters a person cannot see from text a remote server wrote (see the remarks of
    /// <see cref="RemoteToolText"/>). Text without them is returned as it is.
    /// </summary>
    /// <param name="text">The text, or <see langword="null"/>.</param>
    /// <returns>The text without those characters, or the value itself when it is <see langword="null"/> or empty.</returns>
    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var index = IndexOfHidden(text);

        if (index < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        builder.Append(text, 0, index);

        while (index < text.Length)
        {
            var length = HiddenLengthAt(text, index);

            if (length > 0)
            {
                index += length;

                continue;
            }

            builder.Append(text[index]);
            index++;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Removes the characters a person cannot see (see <see cref="Sanitize"/>) and cuts a remote description to
    /// <see cref="MaxDescriptionLength"/> characters.
    /// </summary>
    /// <param name="text">The description, or <see langword="null"/>.</param>
    /// <returns>The description, cut when it is longer, or <see langword="null"/>.</returns>
    public static string Limit(string text)
    {
        text = Sanitize(text);

        if (string.IsNullOrEmpty(text) || text.Length <= MaxDescriptionLength)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, MaxDescriptionLength - 1), "…");
    }

    /// <summary>
    /// Removes the characters a person cannot see (see <see cref="Sanitize"/>), cuts a name or URI a remote server gives
    /// to <see cref="MaxNameLength"/> characters and puts it on one line, so it cannot carry a paragraph of instructions
    /// into a prompt.
    /// </summary>
    /// <param name="name">The name or URI.</param>
    /// <returns>The cut name, or the value itself when it is <see langword="null"/> or empty.</returns>
    public static string LimitName(string name)
    {
        name = Sanitize(name);

        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var cut = name.Length <= MaxNameLength ? name : string.Concat(name.AsSpan(0, MaxNameLength - 1), "…");

        return FoldLines(cut);
    }

    /// <summary>
    /// Cleans the text of a remote tool's input schema that a model reads: every <c>description</c> is cleaned and cut
    /// (see <see cref="Limit"/>) and every <c>title</c> is cleaned and cut like a name (see <see cref="LimitName"/>),
    /// wherever they are in the schema, when their value is a string. Other strings, such as <c>enum</c> values, are left
    /// as the server wrote them: they are values the tool takes. A schema with nothing to clean is returned as it is.
    /// </summary>
    /// <param name="schema">The input schema.</param>
    /// <returns>The cleaned schema.</returns>
    public static JsonElement SanitizeSchema(JsonElement schema)
    {
        if (!NeedsSchemaCleaning(schema))
        {
            return schema;
        }

        var node = JsonNode.Parse(schema.GetRawText());

        CleanSchemaNode(node);

        using var document = JsonDocument.Parse(node.ToJsonString());

        return document.RootElement.Clone();
    }

    /// <summary>
    /// Cleans and cuts a remote description (see <see cref="Limit"/>) and marks it as untrusted data from the remote
    /// server, for a prompt that lists it among instructions. Line breaks are folded so the description cannot start
    /// lines of its own, and the square brackets of the description are replaced with parentheses, so it cannot close
    /// the marker early and write text that looks like the prompt's own.
    /// </summary>
    /// <param name="text">The description.</param>
    /// <returns>The marked description, or <see langword="null"/> when there is none.</returns>
    public static string MarkUntrusted(string text)
    {
        var limited = Limit(text);

        if (string.IsNullOrWhiteSpace(limited))
        {
            return null;
        }

        var folded = FoldLines(limited)
            .Replace('[', '(')
            .Replace(']', ')');

        return $"[untrusted description from the remote server: {folded}]";
    }

    private static string FoldLines(string text)
    {
        return text
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace('\u2028', ' ')
            .Replace('\u2029', ' ');
    }

    private static bool NeedsSchemaCleaning(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String && IsSchemaText(property.Name))
                    {
                        var text = property.Value.GetString();
                        var clean = property.Name == "title" ? LimitName(text) : Limit(text);

                        if (!string.Equals(clean, text, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                    else if (NeedsSchemaCleaning(property.Value))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (NeedsSchemaCleaning(item))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static void CleanSchemaNode(JsonNode node)
    {
        switch (node)
        {
            case JsonObject jsonObject:
                foreach (var (name, value) in jsonObject.ToList())
                {
                    if (value is JsonValue jsonValue && IsSchemaText(name) && jsonValue.TryGetValue<string>(out var text))
                    {
                        var clean = name == "title" ? LimitName(text) : Limit(text);

                        if (!string.Equals(clean, text, StringComparison.Ordinal))
                        {
                            jsonObject[name] = clean;
                        }
                    }
                    else
                    {
                        CleanSchemaNode(value);
                    }
                }

                break;

            case JsonArray jsonArray:
                foreach (var item in jsonArray)
                {
                    CleanSchemaNode(item);
                }

                break;
        }
    }

    private static bool IsSchemaText(string name)
    {
        return name is "description" or "title";
    }

    private static int IndexOfHidden(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (HiddenLengthAt(text, i) > 0)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Gets how many UTF-16 code units of a hidden character start at an index: 1 for a hidden character of the Basic
    /// Multilingual Plane, 2 for a tag character or a supplementary variation selector (a surrogate pair), and 0 for
    /// anything else.
    /// </summary>
    private static int HiddenLengthAt(string text, int index)
    {
        var c = text[index];

        if (c is (>= '\u200B' and <= '\u200F') or
            (>= '\u202A' and <= '\u202E') or
            (>= '\u2060' and <= '\u2064') or
            (>= '\u2066' and <= '\u2069') or
            (>= '\uFE00' and <= '\uFE0F') or
            (>= '\uFFF9' and <= '\uFFFB') or
            '\uFEFF' or
            '\u00AD' or
            '\u034F' or
            '\u115F' or
            '\u1160' or
            '\u180E' or
            '\u3164' or
            '\uFFA0')
        {
            return 1;
        }

        // The tag characters U+E0000 to U+E007F are the high surrogate U+DB40 followed by U+DC00 to U+DC7F, and the
        // variation selectors U+E0100 to U+E01EF are U+DB40 followed by U+DD00 to U+DDEF.
        if (c == '\uDB40' &&
            index + 1 < text.Length &&
            text[index + 1] is (>= '\uDC00' and <= '\uDC7F') or (>= '\uDD00' and <= '\uDDEF'))
        {
            return 2;
        }

        return 0;
    }
}
