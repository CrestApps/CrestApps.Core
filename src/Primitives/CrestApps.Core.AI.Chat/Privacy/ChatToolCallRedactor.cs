using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Chat.Privacy;

/// <summary>
/// Reads and redacts the tool calls stored with the messages of a conversation, including the calls of paused agents.
/// </summary>
internal static partial class ChatToolCallRedactor
{
    // The encoder the stored arguments were written with.
    private static readonly JsonWriterOptions _writerOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Gets the text of the tool calls, to find personal details in. The results come late, because they can be long and the
    /// text the details are found in is cut. The lines of the approval summaries come last: there can be many of them, and
    /// most of what they say is in the arguments or a result too.
    /// </summary>
    /// <param name="prompts">The messages of the conversation.</param>
    /// <returns>The approval sentence and the arguments of every call, then the results, and then the lines below the approval sentences.</returns>
    public static IEnumerable<string> GetTexts(IEnumerable<AIChatSessionPrompt> prompts)
    {
        var calls = prompts
            .SelectMany(prompt => prompt.TryGet<ChatTurnToolActivity>(out var activity) ? GetCalls(activity) : [])
            .ToList();

        // A detail is replaced where it reads exactly as it was found, so it is not looked for in escaped text.
        return calls
            .SelectMany(call => new[] { ToolApprovalSummary.Parse(call.ApprovalSummary)?.Text, call.Arguments })
            .Concat(calls.Select(call => call.Result))
            .Concat(calls.SelectMany(call => ToolApprovalSummary.Parse(call.ApprovalSummary)?.Items ?? []))
            .Select(text => Unescape(UnescapeUnicode(text)));
    }

    /// <summary>
    /// Redacts the arguments, the result and the approval summary of each call. A call that still waits is stopped, so it
    /// can never run with the redacted arguments.
    /// </summary>
    /// <param name="activity">The tool calls of a message, which are changed.</param>
    /// <param name="redact">Replaces the personal details in a text.</param>
    /// <returns>Whether anything was changed.</returns>
    public static bool Redact(ChatTurnToolActivity activity, Func<string, string> redact)
    {
        var isChanged = false;

        foreach (var call in GetCalls(activity))
        {
            if (call.Status is ChatTurnToolCallStatus.Requested or ChatTurnToolCallStatus.AwaitingApproval or ChatTurnToolCallStatus.AwaitingClient)
            {
                StoppedAnswer.Stop(call);
                isChanged = true;
            }

            var arguments = RedactText(call.Arguments, redact);
            var result = RedactText(call.Result, redact);
            var approvalSummary = redact(call.ApprovalSummary);

            isChanged |= arguments != call.Arguments || result != call.Result || approvalSummary != call.ApprovalSummary;
            call.Arguments = arguments;
            call.Result = result;
            call.ApprovalSummary = approvalSummary;
        }

        return isChanged;
    }

    /// <summary>
    /// Redacts a text that can be JSON. JSON stays valid: its values and property names are redacted one by one, and a
    /// whole number that is a personal detail becomes a placeholder string. Any other text, such as a long JSON result
    /// that was cut when it was stored, is redacted as it is, also where an escape sequence hides a detail.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="redact">Replaces the personal details in a text.</param>
    /// <returns>The redacted text, or <paramref name="text"/> itself when it holds no personal detail.</returns>
    internal static string RedactText(string text, Func<string, string> redact)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        if (text.AsSpan().TrimStart() is ['{' or '[', ..])
        {
            try
            {
                using var document = JsonDocument.Parse(text);

                return RedactJson(document.RootElement, redact) ?? text;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
            {
                // Not JSON, or half of a surrogate pair, which the JSON reader refuses with either of the last two.
            }
        }

        // An escaped character can be in the middle of a detail, such as the plus sign of "jane\u002Borders@example.com".
        var unescapedUnicode = UnescapeUnicode(text);
        var redacted = redact(unescapedUnicode);

        // The "n" of "\nDana" hides the name, but the one of "C:\nancy" belongs to it. The other escape sequences are
        // therefore replaced afterwards, and only when they hide a detail.
        var unescaped = Unescape(redacted);
        var redactedUnescaped = redact(unescaped);

        if (redactedUnescaped != unescaped)
        {
            return redactedUnescaped;
        }

        return redacted == unescapedUnicode
            ? text
            : redacted;
    }

    /// <summary>
    /// Gets the calls of a message and those of its paused agents.
    /// </summary>
    /// <param name="activity">The tool calls of the message.</param>
    /// <returns>The calls.</returns>
    private static IEnumerable<ChatTurnToolCall> GetCalls(ChatTurnToolActivity activity)
    {
        return activity.ToolCalls.Concat(activity.AgentRuns.SelectMany(run => run.ToolCalls));
    }

    /// <summary>
    /// Redacts a JSON object or array.
    /// </summary>
    /// <param name="root">The object or array.</param>
    /// <param name="redact">Replaces the personal details in a text.</param>
    /// <returns>The redacted JSON, or <see langword="null"/> when it holds no personal detail.</returns>
    private static string RedactJson(JsonElement root, Func<string, string> redact)
    {
        using var stream = new MemoryStream();
        bool isChanged;

        using (var writer = new Utf8JsonWriter(stream, _writerOptions))
        {
            isChanged = WriteRedacted(writer, root, redact);
        }

        return isChanged
            ? Encoding.UTF8.GetString(stream.ToArray())
            : null;
    }

    /// <summary>
    /// Writes a JSON value with the personal details in it replaced.
    /// </summary>
    /// <param name="writer">The writer.</param>
    /// <param name="element">The value.</param>
    /// <param name="redact">Replaces the personal details in a text.</param>
    /// <returns>Whether anything was replaced.</returns>
    private static bool WriteRedacted(Utf8JsonWriter writer, JsonElement element, Func<string, string> redact)
    {
        var isChanged = false;

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();

                foreach (var property in element.EnumerateObject())
                {
                    // A tool can key its result by an email address or a name.
                    var name = redact(property.Name);

                    writer.WritePropertyName(name);
                    isChanged |= name != property.Name;
                    isChanged |= WriteRedacted(writer, property.Value, redact);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();

                foreach (var item in element.EnumerateArray())
                {
                    isChanged |= WriteRedacted(writer, item, redact);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                // The text can be JSON of its own, such as the body of a request.
                var text = element.GetString();
                var redactedText = RedactText(text, redact);

                writer.WriteStringValue(redactedText);
                isChanged = redactedText != text;
                break;

            // A phone or account number can be a JSON number. One with a fraction, such as a score, is neither.
            case JsonValueKind.Number when element.TryGetUInt64(out _):
                var number = element.GetRawText();
                var redactedNumber = redact(number);
                isChanged = redactedNumber != number;

                if (isChanged)
                {
                    writer.WriteStringValue(redactedNumber);
                }
                else
                {
                    element.WriteTo(writer);
                }

                break;

            default:
                element.WriteTo(writer);
                break;
        }

        return isChanged;
    }

    /// <summary>
    /// Replaces the characters that JSON escapes by their code, such as <c>\u00e9</c>.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The text with the characters.</returns>
    private static string UnescapeUnicode(string text)
    {
        return string.IsNullOrEmpty(text)
            ? text
            : UnicodeEscapePattern().Replace(text, match => ((char)ushort.Parse(match.Groups["code"].ValueSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)).ToString());
    }

    /// <summary>
    /// Replaces the other JSON escape sequences in a text, such as <c>\n</c>, by the characters they stand for.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The text with the characters.</returns>
    private static string Unescape(string text)
    {
        return string.IsNullOrEmpty(text)
            ? text
            : EscapePattern().Replace(text, match => match.Value[^1] switch
            {
                'n' => "\n",
                'r' => "\r",
                't' => "\t",
                'b' or 'f' => " ",
                var character => character.ToString(),
            });
    }

    // JSON inside a JSON string is escaped again, so any number of backslashes can come first. The halves of a surrogate
    // pair stay escaped, because a text that was cut can hold only one.
    [GeneratedRegex(@"\\+u(?![dD][89a-fA-F])(?<code>[0-9a-fA-F]{4})", RegexOptions.CultureInvariant)]
    private static partial Regex UnicodeEscapePattern();

    [GeneratedRegex("""\\+["/bfnrt]|\\\\""", RegexOptions.CultureInvariant)]
    private static partial Regex EscapePattern();
}
