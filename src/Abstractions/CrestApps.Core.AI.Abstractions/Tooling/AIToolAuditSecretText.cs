using System.Text;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Hides the credentials a text spells out before the text is audited: the user info and the secret parameters of a URL,
/// the value given to a name that looks secret (<c>api_key=x</c>, <c>Authorization: Bearer x</c>, <c>--token x</c>), a
/// bearer or basic credential on its own, JSON Web Tokens, and private keys in PEM format.
/// </summary>
/// <remarks>
/// The text is read once from start to end and no match looks further back than a name is long, so the time taken grows
/// with the length of the text only. A secret in a form that nothing tells apart from ordinary text stays, such as "the
/// password is x", the second word of "password: two words", or the "user:password" of a program's "-u" option.
/// </remarks>
internal static class AIToolAuditSecretText
{
    /// <summary>
    /// What is written in place of a secret.
    /// </summary>
    private const char Mask = '…';

    /// <summary>
    /// The most characters read. An audited value keeps far fewer (<see cref="AIToolAuditArguments.MaxValueLength"/>).
    /// </summary>
    private const int MaxTextLength = 4096;

    /// <summary>
    /// The most characters of a name read before a <c>:</c> or a <c>=</c>.
    /// </summary>
    private const int MaxNameLength = 64;

    /// <summary>
    /// The shortest text taken for a JSON Web Token. The header alone is longer.
    /// </summary>
    private const int MinJsonWebTokenLength = 20;

    /// <summary>
    /// The length from which a plain word after a scheme is taken for its credential.
    /// </summary>
    private const int MinCredentialLength = 8;

    private const string PemBegin = "-----BEGIN ";

    private const string PemEnd = "-----END ";

    private const string PemDashes = "-----";

    // The authentication schemes whose credential is the one word after them.
    private static readonly string[] _singleValueSchemes = ["bearer", "basic", "token", "apikey"];

    // Parameters of a URL that carry a credential, under names that mean something else in ordinary text: the signature
    // of a shared link and the code of a sign-in or of a function's key.
    private static readonly string[] _secretParameterNames = ["sig", "code", "jwt"];

    /// <summary>
    /// Replaces each credential found in a text.
    /// </summary>
    /// <param name="text">The text, or <see langword="null"/>.</param>
    /// <returns>The text with its credentials replaced, and cut when it is very long.</returns>
    public static string Hide(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var isCut = text.Length > MaxTextLength;
        var length = isCut
            ? MaxTextLength
            : text.Length;

        // Half of a surrogate pair could not be written as JSON.
        if (isCut && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        var span = text.AsSpan(0, length);
        var builder = new StringBuilder(span.Length + 1);
        var copied = 0;
        var index = 0;

        while (index < span.Length)
        {
            if (!TryFindSecret(span, index, copied, out var start, out var end))
            {
                index++;

                continue;
            }

            builder.Append(span[copied..start]).Append(Mask);
            copied = end;
            index = end;
        }

        builder.Append(span[copied..]);

        if (isCut)
        {
            builder.Append(Mask);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Finds the secret that the character at an index announces: a <c>:</c> or <c>=</c> after a name, the <c>://</c> of
    /// a URL, a scheme, or the start of a token. A secret found is never empty and ends after the index.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="index">The index.</param>
    /// <param name="floor">The index the text was read up to: nothing before it is read again.</param>
    /// <param name="start">Where the secret starts.</param>
    /// <param name="end">Where the secret ends.</param>
    /// <returns><see langword="true"/> when a secret is found.</returns>
    private static bool TryFindSecret(ReadOnlySpan<char> text, int index, int floor, out int start, out int end)
    {
        start = 0;
        end = 0;

        switch (text[index])
        {
            case ':' when text[index..].StartsWith("://", StringComparison.Ordinal):
                return TryFindUserInfo(text, index + 3, out start, out end);

            case ':':
            case '=':
                return TryFindNamedValue(text, index, floor, out start, out end);

            case '-' when text[index..].StartsWith(PemBegin, StringComparison.Ordinal):
                return TryFindPrivateKey(text, index + PemBegin.Length, out start, out end);

            case '-' when IsOptionStart(text, index):
                return TryFindOptionValue(text, index, out start, out end);

            case 'b' or 'B' when IsWordStart(text, index):
                return TryFindSchemeCredential(text, index, out start, out end);

            case 'e' when IsWordStart(text, index) && text[index..].StartsWith("eyJ", StringComparison.Ordinal):
                start = index;
                end = SkipToken(text, index);

                return end - start >= MinJsonWebTokenLength;

            default:
                return false;
        }
    }

    /// <summary>
    /// Finds the user name and password before the host of a URL.
    /// </summary>
    private static bool TryFindUserInfo(ReadOnlySpan<char> text, int authorityStart, out int start, out int end)
    {
        start = authorityStart;
        end = authorityStart;

        for (var i = authorityStart; i < text.Length; i++)
        {
            var character = text[i];

            if (character is '/' or '?' or '#' or '"' or '\'' or '<' or '>' || char.IsWhiteSpace(character))
            {
                break;
            }

            if (character == '@')
            {
                end = i;
            }
        }

        return end > start;
    }

    /// <summary>
    /// Finds the value after a <c>:</c> or a <c>=</c> whose name looks secret.
    /// </summary>
    private static bool TryFindNamedValue(ReadOnlySpan<char> text, int separator, int floor, out int start, out int end)
    {
        start = 0;
        end = 0;

        var nameEnd = separator;

        while (nameEnd > floor && char.IsWhiteSpace(text[nameEnd - 1]))
        {
            nameEnd--;
        }

        var isQuotedName = nameEnd > floor && text[nameEnd - 1] is '"' or '\'';

        if (isQuotedName)
        {
            nameEnd--;
        }

        var nameStart = nameEnd;

        while (nameStart > floor && nameEnd - nameStart < MaxNameLength && IsNameCharacter(text[nameStart - 1]))
        {
            nameStart--;
        }

        if (nameStart == nameEnd)
        {
            return false;
        }

        var name = text[nameStart..nameEnd].ToString();
        var before = nameStart > 0 ? text[nameStart - 1] : '\0';
        var isParameter = before is '?' or '&' or '#';

        if (!AIToolAuditArguments.LooksSecret(name) &&
            !(isParameter && _secretParameterNames.Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        // The rest of an operator, such as '==' or '=>', and the space before the value.
        start = separator + 1;

        while (start < text.Length && text[start] is '=' or '>' or ':')
        {
            start++;
        }

        start = SkipWhiteSpace(text, start);

        if (start < text.Length && text[start] is '"' or '\'')
        {
            var quote = text[start];

            start++;
            end = FindQuote(text, start, quote);

            return end > start;
        }

        // A private key has spaces and lines of its own.
        if (text[start..].StartsWith(PemBegin, StringComparison.Ordinal))
        {
            return TryFindPrivateKey(text, start + PemBegin.Length, out start, out end);
        }

        var isAssignment = text[separator] == '=';

        end = SkipValue(text, start, isAssignment);

        if (IsSingleValueScheme(text[start..end]))
        {
            end = SkipValue(text, SkipWhiteSpace(text, end), isAssignment);
        }
        else if (!isParameter && IsHeaderWithManyValues(name))
        {
            end = !isQuotedName && before is '"' or '\''
                ? FindQuote(text, start, before)
                : SkipLine(text, start);
        }

        return end > start;
    }

    /// <summary>
    /// Finds the value of a command line option whose name looks secret, such as <c>--api-key x</c>, also when each has
    /// its own quotes (<c>'--api-key', 'x'</c>) or the value is on the next line of a command. The value after a <c>=</c>
    /// or a <c>:</c> is found by that mark.
    /// </summary>
    private static bool TryFindOptionValue(ReadOnlySpan<char> text, int index, out int start, out int end)
    {
        start = 0;
        end = 0;

        var nameStart = index;

        while (nameStart < text.Length && nameStart - index < 2 && text[nameStart] == '-')
        {
            nameStart++;
        }

        var nameEnd = nameStart;

        while (nameEnd < text.Length && nameEnd - nameStart < MaxNameLength && IsNameCharacter(text[nameEnd]))
        {
            nameEnd++;
        }

        start = SkipToOptionValue(text, nameEnd, isQuoted: index > 0 && nameEnd < text.Length && text[nameEnd] is '"' or '\'' && text[index - 1] == text[nameEnd]);

        // An option that takes no value is followed by the next option.
        if (start == nameEnd ||
            text[start..].StartsWith("--", StringComparison.Ordinal) ||
            !AIToolAuditArguments.LooksSecret(text[nameStart..nameEnd].ToString()))
        {
            return false;
        }

        if (start < text.Length && text[start] is '"' or '\'')
        {
            var quote = text[start];

            start++;
            end = FindQuote(text, start, quote);
        }
        else
        {
            end = SkipValue(text, start, isAssignment: false);
        }

        return end > start;
    }

    /// <summary>
    /// Finds where the value of an option starts, or the end of its name when nothing separates them.
    /// </summary>
    private static int SkipToOptionValue(ReadOnlySpan<char> text, int nameEnd, bool isQuoted)
    {
        if (isQuoted)
        {
            var next = SkipWhiteSpace(text, nameEnd + 1);

            if (next < text.Length && text[next] == ',')
            {
                next = SkipWhiteSpace(text, next + 1);
            }

            return next == nameEnd + 1
                ? nameEnd
                : next;
        }

        var start = SkipWhiteSpace(text, nameEnd);

        // The mark a shell reads as "goes on in the next line".
        if (start > nameEnd &&
            start + 1 < text.Length &&
            text[start] is '\\' or '`' or '^' &&
            text[start + 1] is '\r' or '\n')
        {
            start = SkipWhiteSpace(text, start + 1);
        }

        return start;
    }

    /// <summary>
    /// Finds the content of a private key in PEM format. Certificates and public keys are no secret.
    /// </summary>
    private static bool TryFindPrivateKey(ReadOnlySpan<char> text, int labelStart, out int start, out int end)
    {
        start = 0;
        end = 0;

        var label = text.Slice(labelStart, Math.Min(MaxNameLength, text.Length - labelStart));
        var labelLength = label.IndexOf(PemDashes, StringComparison.Ordinal);

        if (labelLength < 0 || !label[..labelLength].Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            return false;
        }

        start = labelStart + labelLength + PemDashes.Length;

        // A key that is cut has no end.
        var length = text[start..].IndexOf(PemEnd, StringComparison.Ordinal);

        end = length < 0
            ? text.Length
            : start + length;

        return end > start;
    }

    /// <summary>
    /// Finds the credential after the word <c>Bearer</c> or <c>Basic</c> that stands without a header's name. Both are
    /// ordinary words too, so what follows has to look like a credential.
    /// </summary>
    private static bool TryFindSchemeCredential(ReadOnlySpan<char> text, int index, out int start, out int end)
    {
        start = 0;
        end = 0;

        var isBearer = text[index..].StartsWith("bearer", StringComparison.OrdinalIgnoreCase);

        if (!isBearer && !text[index..].StartsWith("basic", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var schemeEnd = index + (isBearer ? "bearer".Length : "basic".Length);

        start = SkipWhiteSpace(text, schemeEnd);

        if (start == schemeEnd)
        {
            return false;
        }

        end = SkipToken(text, start);

        var credential = text[start..end].TrimEnd('.');

        if (credential.IsEmpty)
        {
            return false;
        }

        // A word is all letters, with at most a capital at its start.
        var isWord = credential[1..].IndexOfAnyExceptInRange('a', 'z') < 0 && char.IsAsciiLetter(credential[0]);

        return isBearer
            ? !isWord || credential.Length >= MinCredentialLength
            : !isWord && (credential.Length >= MinCredentialLength || credential[^1] == '=');
    }

    // The values of these headers have spaces, commas and quotes of their own.
    private static bool IsHeaderWithManyValues(string name)
        => name.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("cookie", StringComparison.OrdinalIgnoreCase);

    private static bool IsSingleValueScheme(ReadOnlySpan<char> word)
    {
        foreach (var scheme in _singleValueSchemes)
        {
            if (word.Equals(scheme, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWordStart(ReadOnlySpan<char> text, int index)
        => index == 0 || !char.IsLetterOrDigit(text[index - 1]);

    private static bool IsOptionStart(ReadOnlySpan<char> text, int index)
        => index == 0 || char.IsWhiteSpace(text[index - 1]) || text[index - 1] is '"' or '\'';

    private static bool IsNameCharacter(char character)
        => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.' or '[' or ']';

    private static bool IsTokenCharacter(char character)
        => char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~' or '+' or '/' or '=';

    private static int SkipWhiteSpace(ReadOnlySpan<char> text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    private static int SkipToken(ReadOnlySpan<char> text, int index)
    {
        while (index < text.Length && IsTokenCharacter(text[index]))
        {
            index++;
        }

        return index;
    }

    private static int SkipLine(ReadOnlySpan<char> text, int index)
    {
        while (index < text.Length && text[index] is not ('\r' or '\n'))
        {
            index++;
        }

        return index;
    }

    /// <summary>
    /// Finds the end of a value without quotes: the next space, a comma before a space, or, for an assignment, the
    /// <c>&amp;</c> or <c>;</c> before the next one. Any other mark may be a part of a password.
    /// </summary>
    private static int SkipValue(ReadOnlySpan<char> text, int index, bool isAssignment)
    {
        while (index < text.Length)
        {
            var character = text[index];

            if (char.IsWhiteSpace(character) ||
                (isAssignment && character is '&' or ';') ||
                (character == ',' && index + 1 < text.Length && char.IsWhiteSpace(text[index + 1])))
            {
                break;
            }

            index++;
        }

        return index;
    }

    /// <summary>
    /// Finds the quote that ends a quoted value, or the end of the text.
    /// </summary>
    private static int FindQuote(ReadOnlySpan<char> text, int index, char quote)
    {
        while (index < text.Length && text[index] != quote)
        {
            // A quote after a backslash belongs to the value.
            index += text[index] == '\\' ? 2 : 1;
        }

        return Math.Min(index, text.Length);
    }
}
