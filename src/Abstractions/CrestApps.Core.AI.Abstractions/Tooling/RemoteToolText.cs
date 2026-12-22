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
/// soft hyphen (U+00AD), the Arabic letter mark (U+061C), the Mongolian free variation selectors and vowel separator
/// (U+180B to U+180F), the combining grapheme joiner (U+034F), the Hangul fillers (U+115F, U+1160, U+3164 and U+FFA0),
/// the Braille blank (U+2800), the interlinear annotation characters (U+FFF9 to U+FFFB) and the musical symbol
/// formatting characters (U+1D173 to U+1D17A).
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
    /// Cleans content a remote server returned, such as a file an MCP tool read or an agent's reply. Content is data the
    /// model may have to give back unchanged, so only what can carry hidden text or reorder what a person sees is removed:
    /// Unicode tag characters (U+E0000 to U+E007F), the bidirectional controls U+202A to U+202E and U+2066 to U+2069, and
    /// a variation selector that does not follow a character of its own (at the start, or after another selector).
    /// Everything else stays as sent, including the joiners Persian and Indic words and joined emoji are written with.
    /// </summary>
    /// <param name="text">The content, or <see langword="null"/>.</param>
    /// <returns>The cleaned content, or the value itself when there is nothing to remove.</returns>
    public static string SanitizeContent(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        StringBuilder builder = null;
        var index = 0;

        while (index < text.Length)
        {
            var length = HiddenLengthAt(text, index);

            if (length > 0 && !IsKeptInContent(text, index))
            {
                builder ??= new StringBuilder(text.Length).Append(text, 0, index);
                index += length;

                continue;
            }

            length = Math.Max(length, 1);
            builder?.Append(text, index, length);
            index += length;
        }

        return builder?.ToString() ?? text;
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
    /// Cleans a remote tool's input schema, all of which a model reads: every string value and every key loses the
    /// characters a person cannot see (see <see cref="Sanitize"/>), wherever it is in the schema, including
    /// <c>$comment</c>, extension (<c>x-</c>) values, <c>format</c>, and the keys and strings of the values in
    /// <c>default</c> and <c>examples</c>. A <c>description</c> of the schema is also cut (see <see cref="Limit"/>) and a
    /// <c>title</c> is cut like a name (see <see cref="LimitName"/>); nothing else is cut. What decides whether a call is
    /// valid is left exactly as the server wrote it, so cleaning never changes what the tool accepts: the names the schema
    /// defines and refers to (the keys of <c>properties</c>, <c>patternProperties</c>, <c>$defs</c>, <c>definitions</c>,
    /// <c>dependentSchemas</c>, <c>dependentRequired</c> and <c>dependencies</c>, the names listed in <c>required</c>,
    /// <c>dependentRequired</c> and <c>dependencies</c>, and the values of <c>$ref</c>, <c>$dynamicRef</c>, <c>$id</c>,
    /// <c>$anchor</c> and <c>$dynamicAnchor</c>), the values of <c>enum</c> and <c>const</c>, and <c>pattern</c>. A tool whose schema hides characters in any of those is not offered at all (see
    /// <see cref="HasHiddenContractText"/>). Two keys of one object that are the same once cleaned keep the first. A
    /// schema with nothing to clean is returned as it is.
    /// </summary>
    /// <param name="schema">The input schema.</param>
    /// <returns>The cleaned schema.</returns>
    public static JsonElement SanitizeSchema(JsonElement schema)
    {
        if (!NeedsSchemaCleaning(schema, SchemaPart.Schema))
        {
            return schema;
        }

        var node = JsonNode.Parse(schema.GetRawText());

        CleanSchemaNode(node, SchemaPart.Schema);

        using var document = JsonDocument.Parse(node.ToJsonString());

        return document.RootElement.Clone();
    }

    /// <summary>
    /// Determines whether a remote tool's input schema hides characters a person cannot see (see <see cref="Sanitize"/>)
    /// in what decides whether a call is valid: a name the schema defines or refers to (a key of <c>properties</c>,
    /// <c>patternProperties</c>, <c>$defs</c>, <c>definitions</c>, <c>dependentSchemas</c>, <c>dependentRequired</c> or
    /// <c>dependencies</c>, a name listed in <c>required</c>, <c>dependentRequired</c> or <c>dependencies</c>, or the value
    /// of <c>$ref</c>, <c>$dynamicRef</c>, <c>$id</c>, <c>$anchor</c> or <c>$dynamicAnchor</c>), a value of <c>enum</c>
    /// or <c>const</c>, or a <c>pattern</c>. <see cref="SanitizeSchema"/> leaves those exactly as written, because cleaning
    /// them would change what the tool accepts, so a tool whose schema hides text in them is not offered: the hidden text
    /// would reach the model, and a property name spelled in tag characters can carry an instruction nobody sees. The
    /// joiners and variation selectors words and emoji are written with are not hidden text: a single joiner (U+200C or
    /// U+200D) between two characters that are not ASCII, and a single variation selector after one or in a keycap emoji.
    /// </summary>
    /// <param name="schema">The input schema.</param>
    /// <param name="where">What holds the hidden characters, such as <c>a property name</c>, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the schema hides characters in what decides whether a call is valid.</returns>
    public static bool HasHiddenContractText(JsonElement schema, out string where)
    {
        where = FindHiddenContractText(schema, SchemaPart.Schema, keyword: null);

        return where is not null;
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

    private static bool NeedsSchemaCleaning(JsonElement element, SchemaPart part)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var key = CleanSchemaKey(part, property.Name);

                    if (!string.Equals(key, property.Name, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var text = property.Value.GetString();

                        if (!string.Equals(CleanSchemaString(part, key, text), text, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                    else if (NeedsSchemaCleaning(property.Value, GetMemberPart(part, key)))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var text = item.GetString();

                        if (!string.Equals(CleanSchemaString(part, null, text), text, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                    else if (NeedsSchemaCleaning(item, GetItemPart(part)))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static string FindHiddenContractText(JsonElement element, SchemaPart part, string keyword)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (part is SchemaPart.Names or SchemaPart.NamesOfNameLists && HidesContractText(property.Name))
                    {
                        return keyword is "properties" or "patternProperties" or "dependentRequired" or "dependentSchemas" or "dependencies"
                            ? "a property name"
                            : "a definition name";
                    }

                    if (part == SchemaPart.Contract && HidesContractText(property.Name))
                    {
                        return "an enum or const value";
                    }

                    // A key outside the names is cleaned like any text, so its hidden characters are no reason to refuse
                    // the tool; what it is a keyword for is decided on the cleaned key, as cleaning decides it.
                    var key = CleanSchemaKey(part, property.Name);

                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        if (IsContractString(part, key) && HidesContractText(property.Value.GetString()))
                        {
                            return part == SchemaPart.Contract
                                ? "an enum or const value"
                                : key switch
                                {
                                    "pattern" => "a pattern",
                                    "enum" or "const" => "an enum or const value",
                                    _ => "a reference or anchor",
                                };
                        }
                    }
                    else if (FindHiddenContractText(property.Value, GetMemberPart(part, key), key) is { } found)
                    {
                        return found;
                    }
                }

                return null;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        if (part is SchemaPart.NameList or SchemaPart.Contract && HidesContractText(item.GetString()))
                        {
                            return part == SchemaPart.Contract ? "an enum or const value" : "a required property name";
                        }
                    }
                    else if (FindHiddenContractText(item, GetItemPart(part), keyword) is { } found)
                    {
                        return found;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// Determines whether a string member of an input schema decides whether a call is valid, and so is left as written:
    /// the value of <c>$ref</c>, <c>pattern</c> or <c>const</c> of a schema, or any string of an <c>enum</c> or
    /// <c>const</c> value.
    /// </summary>
    private static bool IsContractString(SchemaPart part, string keyword)
    {
        return part == SchemaPart.Contract ||
            (AsSchema(part, keyword) == SchemaPart.Schema && IsContractKeyword(keyword));
    }

    /// <summary>
    /// Determines whether a keyword of a schema has a value a call or a reference must match exactly: a reference or an
    /// anchor (<c>$ref</c>, <c>$dynamicRef</c>, <c>$id</c>, <c>$anchor</c>, <c>$dynamicAnchor</c>), a <c>pattern</c>, or
    /// a value the tool accepts (<c>enum</c>, <c>const</c>).
    /// </summary>
    private static bool IsContractKeyword(string keyword)
    {
        return keyword is "$ref" or "$dynamicRef" or "$id" or "$anchor" or "$dynamicAnchor" or "pattern" or "enum" or "const";
    }

    /// <summary>
    /// Gets what an object member of a part is read as: an object inside a list of property names is a schema (the
    /// value of a draft-07 <c>dependencies</c> entry, or a malformed <c>required</c>), so its keys are keywords and its
    /// strings are cleaned like a schema's. Only the items of a list are names.
    /// </summary>
    private static SchemaPart AsSchema(SchemaPart part, string keyword)
    {
        return part == SchemaPart.NameList && keyword is not null
            ? SchemaPart.Schema
            : part;
    }

    private static void CleanSchemaNode(JsonNode node, SchemaPart part)
    {
        switch (node)
        {
            case JsonObject jsonObject:
                var members = jsonObject.ToList();

                // The members are taken out and put back under their cleaned keys, so the order is kept. Two keys that
                // are the same once cleaned keep the first member, in the order the server wrote them.
                jsonObject.Clear();

                foreach (var (name, value) in members)
                {
                    var key = CleanSchemaKey(part, name);

                    if (jsonObject.ContainsKey(key))
                    {
                        continue;
                    }

                    if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
                    {
                        jsonObject[key] = CleanSchemaString(part, key, text);

                        continue;
                    }

                    CleanSchemaNode(value, GetMemberPart(part, key));
                    jsonObject[key] = value;
                }

                break;

            case JsonArray jsonArray:
                for (var i = 0; i < jsonArray.Count; i++)
                {
                    if (jsonArray[i] is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
                    {
                        var clean = CleanSchemaString(part, null, text);

                        if (!string.Equals(clean, text, StringComparison.Ordinal))
                        {
                            jsonArray[i] = clean;
                        }
                    }
                    else
                    {
                        CleanSchemaNode(jsonArray[i], GetItemPart(part));
                    }
                }

                break;
        }
    }

    /// <summary>
    /// Cleans a key of an object of an input schema: the key loses its hidden characters, unless it is a name the schema
    /// defines (a key of <c>properties</c>, <c>patternProperties</c>, <c>$defs</c>, <c>definitions</c>,
    /// <c>dependentSchemas</c> or <c>dependentRequired</c>), which a call or a reference names exactly as written.
    /// </summary>
    /// <param name="part">What the object is.</param>
    /// <param name="key">The key.</param>
    /// <returns>The cleaned key.</returns>
    private static string CleanSchemaKey(SchemaPart part, string key)
    {
        return part is SchemaPart.Names or SchemaPart.NamesOfNameLists or SchemaPart.Contract
            ? key
            : Sanitize(key);
    }

    /// <summary>
    /// Cleans a string of an input schema: it loses its hidden characters, and a <c>description</c> or <c>title</c> of the
    /// schema is also cut. What decides whether a call is valid is left exactly as written: an item of <c>required</c> or
    /// of a <c>dependentRequired</c> list, the value of <c>$ref</c>, <c>pattern</c> or <c>const</c>, and every string of
    /// an <c>enum</c> or <c>const</c> value.
    /// </summary>
    /// <param name="part">What the string is in.</param>
    /// <param name="keyword">The cleaned key the string is the value of, or <see langword="null"/> for an item of an array.</param>
    /// <param name="text">The string.</param>
    /// <returns>The cleaned string.</returns>
    private static string CleanSchemaString(SchemaPart part, string keyword, string text)
    {
        part = AsSchema(part, keyword);

        if (part is SchemaPart.NameList or SchemaPart.Contract)
        {
            return text;
        }

        if (part == SchemaPart.Schema)
        {
            if (IsContractKeyword(keyword))
            {
                return text;
            }

            switch (keyword)
            {

                case "title":
                    return LimitName(text);

                case "description":
                    return Limit(text);
            }
        }

        return Sanitize(text);
    }

    /// <summary>
    /// Gets what the value of a member of an object of an input schema is.
    /// </summary>
    /// <param name="part">What the object is.</param>
    /// <param name="key">The cleaned key of the member.</param>
    /// <returns>What the member's value is.</returns>
    private static SchemaPart GetMemberPart(SchemaPart part, string key)
    {
        return AsSchema(part, key) switch
        {
            SchemaPart.Schema => key switch
            {
                "enum" or "const" => SchemaPart.Contract,
                "default" or "examples" => SchemaPart.Value,
                "required" => SchemaPart.NameList,
                "dependentRequired" or "dependencies" => SchemaPart.NamesOfNameLists,
                "properties" or "patternProperties" or "$defs" or "definitions" or "dependentSchemas" => SchemaPart.Names,
                _ => SchemaPart.Schema,
            },
            SchemaPart.Names => SchemaPart.Schema,
            SchemaPart.NamesOfNameLists => SchemaPart.NameList,
            SchemaPart.Contract => SchemaPart.Contract,
            _ => SchemaPart.Value,
        };
    }

    /// <summary>
    /// Gets what an item of an array of an input schema that is not a string is.
    /// </summary>
    /// <param name="part">What the array is.</param>
    /// <returns>What the item is.</returns>
    private static SchemaPart GetItemPart(SchemaPart part)
    {
        return part switch
        {
            SchemaPart.Contract => SchemaPart.Contract,
            SchemaPart.Value or SchemaPart.NameList => SchemaPart.Value,
            _ => SchemaPart.Schema,
        };
    }

    /// <summary>
    /// What a part of an input schema is, which decides what of it is cleaned.
    /// </summary>
    private enum SchemaPart
    {
        /// <summary>
        /// A schema, or an array of schemas: its keys are keywords.
        /// </summary>
        Schema,

        /// <summary>
        /// An object whose keys are names the schema defines and whose values are schemas, such as <c>properties</c>.
        /// </summary>
        Names,

        /// <summary>
        /// The value of <c>dependentRequired</c>: its keys are property names and its values are lists of them.
        /// </summary>
        NamesOfNameLists,

        /// <summary>
        /// A list of property names, such as the value of <c>required</c>.
        /// </summary>
        NameList,

        /// <summary>
        /// A hint of a value the tool takes, inside <c>default</c> or <c>examples</c>: every key and string is cleaned,
        /// none is cut.
        /// </summary>
        Value,

        /// <summary>
        /// A value the tool accepts, inside <c>enum</c> or <c>const</c>: a call must send it exactly, so every key and
        /// string is left as written.
        /// </summary>
        Contract,
    }

    /// <summary>
    /// Determines whether a text holds a character a person cannot see: a zero-width or bidirectional control, a tag
    /// character, a variation selector and the like (the characters <see cref="Sanitize"/> removes).
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns><see langword="true"/> when the text holds such a character.</returns>
    public static bool HasHiddenText(string text)
    {
        return !string.IsNullOrEmpty(text) && IndexOfHidden(text) >= 0;
    }

    private static bool HidesContractText(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (HiddenLengthAt(text, i) > 0 && !IsPartOfWriting(text, i))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether a hidden character stays in content (see <see cref="SanitizeContent"/>).
    /// </summary>
    private static bool IsKeptInContent(string text, int index)
    {
        if (IsVariationSelectorAt(text, index))
        {
            return index > 0 && !IsVariationSelectorBefore(text, index);
        }

        return text[index] is not ((>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\uDB40');
    }

    /// <summary>
    /// Determines whether a hidden character is one a word or an emoji is written with: a joiner between two characters
    /// that are not ASCII, or a variation selector after one.
    /// </summary>
    private static bool IsPartOfWriting(string text, int index)
    {
        if (index == 0)
        {
            return false;
        }

        var previous = text[index - 1];

        if (IsVariationSelectorAt(text, index))
        {
            // A keycap emoji is a digit, # or *, then U+FE0F and U+20E3.
            var isKeycap = text[index] == '\uFE0F' && index + 1 < text.Length && text[index + 1] == '\u20E3';

            return (isKeycap || !char.IsAscii(previous)) &&
                !IsVariationSelectorBefore(text, index) &&
                HiddenLengthAt(text, index - 1) == 0;
        }

        return text[index] is '\u200C' or '\u200D' &&
            index + 1 < text.Length &&
            !char.IsAscii(previous) &&
            !char.IsAscii(text[index + 1]) &&
            HiddenLengthAt(text, index + 1) == 0 &&
            (IsVariationSelectorBefore(text, index) || HiddenLengthAt(text, index - 1) == 0);
    }

    private static bool IsVariationSelectorAt(string text, int index)
    {
        return text[index] is >= '\uFE00' and <= '\uFE0F' ||
            (text[index] == '\uDB40' && index + 1 < text.Length && text[index + 1] is >= '\uDD00' and <= '\uDDEF');
    }

    private static bool IsVariationSelectorBefore(string text, int index)
    {
        return IsVariationSelectorAt(text, index - 1) || (index > 1 && IsVariationSelectorAt(text, index - 2) && text[index - 2] == '\uDB40');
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
    /// Multilingual Plane, 2 for a tag character, a supplementary variation selector or a musical symbol formatting
    /// character (a surrogate pair), and 0 for anything else.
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
            (>= '\u180B' and <= '\u180F') or
            '\u061C' or
            '\u2800' or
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

        // The musical symbol formatting characters U+1D173 to U+1D17A are U+D834 followed by U+DD73 to U+DD7A.
        if (c == '\uD834' &&
            index + 1 < text.Length &&
            text[index + 1] is >= '\uDD73' and <= '\uDD7A')
        {
            return 2;
        }

        return 0;
    }
}
