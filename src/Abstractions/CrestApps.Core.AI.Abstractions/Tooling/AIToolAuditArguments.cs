using System.Text;
using System.Text.Json;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Redacts the arguments of a tool call before they are audited: an argument whose name looks like it holds a secret
/// is left out, at any depth of a JSON value, every value is cut to a short length, and line breaks and other control
/// characters are replaced.
/// </summary>
public static class AIToolAuditArguments
{
    /// <summary>
    /// The longest value kept, in characters.
    /// </summary>
    public const int MaxValueLength = 256;

    /// <summary>
    /// The longest text read as JSON to leave its secrets out. A longer one is not kept at all.
    /// </summary>
    private const int MaxJsonTextLength = 65_536;

    /// <summary>
    /// The most arguments kept.
    /// </summary>
    public const int MaxArguments = 32;

    private static readonly string[] _secretNameParts =
    [
        "password",
        "passwd",
        "pwd",
        "passcode",
        "secret",
        "token",
        "auth",
        "bearer",
        "session",
        "otp",
        "cvv",
        "cvc",
        "ssn",
        "apikey",
        "api_key",
        "api-key",
        "authorization",
        "credential",
        "cookie",
        "privatekey",
        "private_key",
        "connectionstring",
        "signature",
    ];

    /// <summary>
    /// Redacts the arguments of a call.
    /// </summary>
    /// <param name="arguments">The arguments, or <see langword="null"/>.</param>
    /// <returns>The redacted arguments, or <see langword="null"/> when there are none.</returns>
    public static IReadOnlyDictionary<string, string> Redact(IEnumerable<KeyValuePair<string, object>> arguments)
    {
        if (arguments is null)
        {
            return null;
        }

        var redacted = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (name, value) in arguments)
        {
            if (redacted.Count == MaxArguments)
            {
                break;
            }

            if (string.IsNullOrEmpty(name) || LooksSecret(name))
            {
                continue;
            }

            redacted[Clean(name, 64)] = Clean(FormatSafely(value), MaxValueLength);
        }

        return redacted.Count == 0 ? null : redacted;
    }

    /// <summary>
    /// Gets whether an argument's name looks like it holds a secret.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><see langword="true"/> when the argument is left out.</returns>
    public static bool LooksSecret(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (string.Equals(name, "key", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "pin", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("_pin", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("Pin", StringComparison.Ordinal) ||
            name.EndsWith("_key", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("Key", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var part in _secretNameParts)
        {
            if (name.Contains(part, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Formats a value. A value that can't be formatted never stops the call it belongs to, or its record.
    /// </summary>
    private static string FormatSafely(object value)
    {
        try
        {
            return Format(value);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return "…";
        }
    }

    // A text with half of a surrogate pair is refused by the JSON reader with either of the last two.
    private static bool IsUnreadable(Exception exception)
        => exception is JsonException or ArgumentException or InvalidOperationException;

    private static string Format(object value)
    {
        return value switch
        {
            null => "null",
            string text => FormatText(text, 0),
            JsonElement element => element.ValueKind == JsonValueKind.String ? FormatText(element.GetString(), 0) : WithoutSecrets(element),
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => SerializeOrName(value),
        };
    }

    /// <summary>
    /// Formats a text. A model often passes an object as JSON text, whose secrets are left out as an object's are.
    /// </summary>
    private static string FormatText(string text, int depth)
    {
        var start = text.AsSpan().TrimStart();

        if (start.IsEmpty || start[0] is not ('{' or '[' or '"'))
        {
            return text;
        }

        if (text.Length > MaxJsonTextLength)
        {
            return "…";
        }

        try
        {
            using var document = JsonDocument.Parse(text);

            return WithoutSecrets(document.RootElement, depth);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            // Text that only starts like JSON is a text, unless it may hold a secret nobody can find by its name.
            return MentionsSecret(text) ? "…" : text;
        }
    }

    private static bool MentionsSecret(string text)
        => _secretNameParts.Any(part => text.Contains(part, StringComparison.OrdinalIgnoreCase)) ||
            text.Contains("key\"", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("pin\"", StringComparison.OrdinalIgnoreCase);

    private static string SerializeOrName(object value)
    {
        try
        {
            // An object is written as JSON first, so its nested secrets are left out the same way.
            return WithoutSecrets(JsonSerializer.SerializeToElement(value));
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return value.GetType().Name;
        }
    }

    private static string WithoutSecrets(JsonElement element, int depth = 0)
    {
        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteWithoutSecrets(writer, element, depth);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteWithoutSecrets(Utf8JsonWriter writer, JsonElement element, int depth)
    {
        // A value nested deeper than anyone reads in an audit entry is not walked.
        if (depth > 16)
        {
            writer.WriteStringValue("…");

            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();

                foreach (var property in element.EnumerateObject())
                {
                    if (LooksSecret(property.Name))
                    {
                        continue;
                    }

                    writer.WritePropertyName(property.Name);
                    WriteWithoutSecrets(writer, property.Value, depth + 1);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();

                foreach (var item in element.EnumerateArray())
                {
                    WriteWithoutSecrets(writer, item, depth + 1);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                writer.WriteStringValue(FormatText(element.GetString(), depth + 1));
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static string Clean(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        var cut = value.Length > maxLength;
        var length = cut ? maxLength : value.Length;
        var builder = new StringBuilder(length + 1);

        for (var i = 0; i < length; i++)
        {
            builder.Append(char.IsControl(value[i]) ? ' ' : value[i]);
        }

        if (cut)
        {
            builder.Append('…');
        }

        return builder.ToString();
    }
}
