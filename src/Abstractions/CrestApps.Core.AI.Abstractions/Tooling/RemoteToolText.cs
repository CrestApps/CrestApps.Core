using System.Text;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Keeps text a remote server wrote, such as the description of an MCP tool or of an A2A agent's skill, from taking over
/// a prompt: characters a person cannot see are removed, it is cut to a length and, where it is put among instructions,
/// marked as data from the remote server.
/// </summary>
/// <remarks>
/// The characters removed are those that can carry an instruction a person reviewing the text does not see: Unicode tag
/// characters (U+E0000 to U+E007F), zero-width characters (U+200B to U+200F, U+2060 to U+2064 and U+FEFF) and
/// bidirectional controls (U+202A to U+202E and U+2066 to U+2069).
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
    /// Removes the characters a person cannot see from text a remote server wrote: Unicode tag characters, zero-width
    /// characters and bidirectional controls. Text without them is returned as it is.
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
    /// Gets how many UTF-16 code units of a hidden character start at an index: 1 for a zero-width character or a
    /// bidirectional control, 2 for a tag character (a surrogate pair), and 0 for anything else.
    /// </summary>
    private static int HiddenLengthAt(string text, int index)
    {
        var c = text[index];

        if (c is (>= '\u200B' and <= '\u200F') or
            (>= '\u202A' and <= '\u202E') or
            (>= '\u2060' and <= '\u2064') or
            (>= '\u2066' and <= '\u2069') or
            '\uFEFF')
        {
            return 1;
        }

        // The tag characters U+E0000 to U+E007F are the high surrogate U+DB40 followed by U+DC00 to U+DC7F.
        if (c == '\uDB40' &&
            index + 1 < text.Length &&
            text[index + 1] is >= '\uDC00' and <= '\uDC7F')
        {
            return 2;
        }

        return 0;
    }
}
