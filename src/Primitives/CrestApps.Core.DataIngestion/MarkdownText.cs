using System.Text;
using System.Text.RegularExpressions;

namespace CrestApps.Core.DataIngestion;

/// <summary>
/// Escaping and formatting helpers that keep text taken from HTML literal once it is written as Markdown.
/// </summary>
internal static partial class MarkdownText
{
    /// <summary>
    /// Stands for a <c>br</c> element while inline content is assembled; turned into a hard line break (or a
    /// space) once the whole run of inline content is known.
    /// </summary>
    public const char LineBreak = '';

    /// <summary>
    /// Opens emphasis while inline content is assembled; turned into <c>_</c> or <c>*</c> once the
    /// characters around the emphasis are known.
    /// </summary>
    public const char EmphasisOpen = '';

    /// <summary>
    /// Closes the emphasis opened by <see cref="EmphasisOpen"/>.
    /// </summary>
    public const char EmphasisClose = '';

    /// <summary>
    /// Collapses the whitespace of a text node like a browser does and escapes every character that would
    /// otherwise start Markdown or HTML markup.
    /// </summary>
    /// <param name="text">The text, as it appears in the HTML document.</param>
    /// <returns>The escaped text; leading and trailing whitespace is kept as a single space.</returns>
    public static string EscapeText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length + 8);
        var lastWasSpace = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (IsSentinel(c))
            {
                continue;
            }

            if (IsCollapsibleWhitespace(c))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            lastWasSpace = false;

            switch (c)
            {
                case '\\':
                case '`':
                case '*':
                case '[':
                case ']':
                case '<':
                    builder.Append('\\').Append(c);
                    break;

                case '_':
                    // An underscore between two letters or digits never starts emphasis, so "snake_case"
                    // stays readable.
                    if (i > 0 && i < text.Length - 1 && char.IsLetterOrDigit(text[i - 1]) && char.IsLetterOrDigit(text[i + 1]))
                    {
                        builder.Append(c);
                    }
                    else
                    {
                        builder.Append('\\').Append(c);
                    }

                    break;

                case '&':
                    // Only an ampersand that would read as a character reference changes meaning.
                    if (EntityRegex().IsMatch(text.AsSpan(i)))
                    {
                        builder.Append('\\');
                    }

                    builder.Append(c);
                    break;

                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Escapes the start of a line of paragraph text so it cannot be read as a heading, quote, list item,
    /// thematic break, setext underline or code fence.
    /// </summary>
    /// <param name="line">The line, with inline escaping already applied.</param>
    /// <returns>The line, escaped where its first characters would change its meaning.</returns>
    public static string EscapeLineStart(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return line;
        }

        switch (line[0])
        {
            case '>':
                return "\\" + line;

            case '#':
                return AtxHeadingStartRegex().IsMatch(line)
                    ? "\\" + line
                    : line;

            case '-':
            case '+':
                return line.Length == 1 || line[1] == ' ' || (line[0] == '-' && IsMadeOf(line, '-'))
                    ? "\\" + line
                    : line;

            case '=':
                return IsMadeOf(line, '=')
                    ? "\\" + line
                    : line;

            case '~':
                return line.StartsWith("~~~", StringComparison.Ordinal)
                    ? "\\" + line
                    : line;
        }

        if (char.IsAsciiDigit(line[0]))
        {
            var match = OrderedListStartRegex().Match(line);

            if (match.Success)
            {
                var index = match.Groups[1].Length;

                return string.Concat(line.AsSpan(0, index), "\\", line.AsSpan(index));
            }
        }

        return line;
    }

    /// <summary>
    /// Escapes the closing sequence of <c>#</c> characters a heading's text would otherwise lose.
    /// </summary>
    /// <param name="text">The heading text.</param>
    /// <returns>The heading text, safe to write after the heading marker.</returns>
    public static string EscapeHeadingEnd(string text)
    {
        if (string.IsNullOrEmpty(text) || text[^1] != '#')
        {
            return text;
        }

        var start = text.Length - 1;

        while (start > 0 && text[start - 1] == '#')
        {
            start--;
        }

        if (start > 0 && text[start - 1] != ' ')
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, start), "\\", text.AsSpan(start));
    }

    /// <summary>
    /// Writes text as an inline code span, with a backtick fence longer than any run of backticks inside it.
    /// </summary>
    /// <param name="text">The code text.</param>
    /// <returns>The code span, with the text's outer whitespace kept outside it.</returns>
    public static string CodeSpan(string text)
    {
        var collapsed = CollapseWhitespace(StripSentinels(text));

        if (collapsed.Trim().Length == 0)
        {
            return collapsed;
        }

        var lead = collapsed[0] == ' '
            ? " "
            : string.Empty;
        var trail = collapsed[^1] == ' '
            ? " "
            : string.Empty;
        var code = collapsed.Trim();
        var fence = new string('`', LongestRun(code, '`') + 1);
        var padding = code[0] == '`' || code[^1] == '`'
            ? " "
            : string.Empty;

        return lead + fence + padding + code + padding + fence + trail;
    }

    /// <summary>
    /// Writes the content of a fenced code block.
    /// </summary>
    /// <param name="code">The code, with line breaks as they appear in the page.</param>
    /// <param name="language">The info string language, or <see langword="null"/>.</param>
    /// <returns>The fenced code block, or <see langword="null"/> when the code is blank.</returns>
    public static string CodeBlock(string code, string language)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        code = code
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace(' ', ' ')
            .TrimStart('\n')
            .TrimEnd();

        var fence = new string('`', Math.Max(3, LongestRun(code, '`') + 1));

        return fence + language + "\n" + code + "\n" + fence;
    }

    /// <summary>
    /// Reduces a class attribute token such as <c>language-csharp</c> to a safe code fence language.
    /// </summary>
    /// <param name="classNames">The class attribute value.</param>
    /// <returns>The language, or <see langword="null"/> when none is stated.</returns>
    public static string GetCodeLanguage(string classNames)
    {
        if (string.IsNullOrWhiteSpace(classNames))
        {
            return null;
        }

        foreach (var token in classNames.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
        {
            string language = null;

            if (token.StartsWith("language-", StringComparison.OrdinalIgnoreCase))
            {
                language = token["language-".Length..];
            }
            else if (token.StartsWith("lang-", StringComparison.OrdinalIgnoreCase))
            {
                language = token["lang-".Length..];
            }

            if (language is null)
            {
                continue;
            }

            language = new string(language.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '+' or '#' or '.' or '-').Take(32).ToArray());

            if (language.Length > 0)
            {
                return language;
            }
        }

        return null;
    }

    /// <summary>
    /// Writes a link or image title, quoted, with its quotes and backslashes escaped.
    /// </summary>
    /// <param name="title">The title attribute value.</param>
    /// <returns>The title part of a link destination, starting with a space, or an empty string.</returns>
    public static string LinkTitle(string title)
    {
        var text = CollapseWhitespace(StripSentinels(title)).Trim();

        if (text.Length == 0)
        {
            return string.Empty;
        }

        return " \"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>
    /// Encodes the characters that would end or break a Markdown link destination.
    /// </summary>
    /// <param name="url">The address.</param>
    /// <returns>The address, safe to write between the parentheses of a link.</returns>
    public static string LinkDestination(string url)
    {
        var builder = new StringBuilder(url.Length);

        foreach (var c in url)
        {
            switch (c)
            {
                case ' ':
                    builder.Append("%20");
                    break;

                case '(':
                    builder.Append("%28");
                    break;

                case ')':
                    builder.Append("%29");
                    break;

                case '<':
                    builder.Append("%3C");
                    break;

                case '>':
                    builder.Append("%3E");
                    break;

                case '\\':
                    builder.Append("%5C");
                    break;

                default:
                    if (!char.IsControl(c) && !IsSentinel(c))
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Collapses every run of whitespace into a single space, like a browser does for normal text.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The collapsed text, untrimmed.</returns>
    public static string CollapseWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        var lastWasSpace = false;

        foreach (var c in text)
        {
            if (IsCollapsibleWhitespace(c))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            lastWasSpace = false;
            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Removes the private sentinel characters, so input text can never forge them.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The text without sentinels.</returns>
    public static string StripSentinels(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOfAny([LineBreak, EmphasisOpen, EmphasisClose]) < 0)
        {
            return text ?? string.Empty;
        }

        return new string(text.Where(c => !IsSentinel(c)).ToArray());
    }

    /// <summary>
    /// Tells whether a character is one of the private sentinel characters.
    /// </summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for a sentinel.</returns>
    private static bool IsSentinel(char c)
    {
        return c is LineBreak or EmphasisOpen or EmphasisClose;
    }

    /// <summary>
    /// Tells whether a character is whitespace that collapses. HTML collapses ASCII whitespace; a no-break
    /// space is kept by browsers but reads as a plain space in Markdown, where it would only defeat trimming
    /// and line-start rules.
    /// </summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for collapsible whitespace.</returns>
    private static bool IsCollapsibleWhitespace(char c)
    {
        return c is ' ' or '\t' or '\n' or '\r' or '\f' or ' ';
    }

    /// <summary>
    /// Tells whether a line is made only of one character and spaces.
    /// </summary>
    /// <param name="line">The line.</param>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> when the line has no other character.</returns>
    private static bool IsMadeOf(string line, char c)
    {
        foreach (var ch in line)
        {
            if (ch != c && ch != ' ')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Measures the longest run of one character in a text.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="c">The character.</param>
    /// <returns>The length of the longest run, or zero.</returns>
    private static int LongestRun(string text, char c)
    {
        var longest = 0;
        var current = 0;

        foreach (var ch in text)
        {
            current = ch == c
                ? current + 1
                : 0;

            longest = Math.Max(longest, current);
        }

        return longest;
    }

    [GeneratedRegex(@"^&(?:#[0-9]{1,7}|#[xX][0-9a-fA-F]{1,6}|[A-Za-z][A-Za-z0-9]{1,31});")]
    private static partial Regex EntityRegex();

    [GeneratedRegex(@"^#{1,6}(?: |$)")]
    private static partial Regex AtxHeadingStartRegex();

    [GeneratedRegex(@"^([0-9]{1,9})[.)](?: |$)")]
    private static partial Regex OrderedListStartRegex();
}
