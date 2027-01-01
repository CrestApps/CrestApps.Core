using System.Text;
using System.Text.Json;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Chat.Privacy;

/// <summary>
/// Redacts the tool calls stored with an assistant message: the arguments and result of each, and of the calls of the
/// agents that paused.
/// </summary>
internal static class AIToolActivityRedactor
{
    private static readonly JsonWriterOptions _writerOptions = new()
    {
        Encoder = AIJsonUtilities.DefaultOptions.Encoder,
    };

    /// <summary>
    /// Gets the text the tool calls hold, so the personal details in it are found with those of the transcript.
    /// </summary>
    /// <param name="activity">The tool calls of a message.</param>
    /// <returns>The keys and values of the arguments and results, or their whole text when they are not JSON.</returns>
    public static IEnumerable<string> GetTexts(ChatTurnToolActivity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);

        var texts = new List<string>();

        string Collect(string text)
        {
            texts.Add(text);

            return text;
        }

        foreach (var call in GetAllCalls(activity))
        {
            RedactValue(call.Arguments, Collect);
            RedactValue(call.Result, Collect);
        }

        return texts;
    }

    /// <summary>
    /// Redacts the tool calls of a message. A turn that waits is stopped, and cannot be resumed, when a call it would
    /// still run had its arguments changed, because a tool must never run with a placeholder where a value was.
    /// </summary>
    /// <param name="activity">The tool calls of the message, which are changed.</param>
    /// <param name="redact">Replaces the personal details in a text.</param>
    /// <returns>The activity to store, or <see langword="null"/> when nothing changed.</returns>
    public static ChatTurnToolActivity Redact(ChatTurnToolActivity activity, Func<string, string> redact)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(redact);

        var isWaiting = activity.HasPendingCalls;
        var changed = false;
        var wouldRunRedacted = false;

        foreach (var call in GetAllCalls(activity))
        {
            var arguments = RedactValue(call.Arguments, redact);
            var result = RedactValue(call.Result, redact);

            if (!string.Equals(arguments, call.Arguments, StringComparison.Ordinal))
            {
                call.Arguments = arguments;
                wouldRunRedacted |= isWaiting && IsStillToRun(call);
                changed = true;
            }

            if (!string.Equals(result, call.Result, StringComparison.Ordinal))
            {
                call.Result = result;
                changed = true;
            }
        }

        if (!changed)
        {
            return null;
        }

        // Stopped as a whole: a resumed run takes the answers of every waiting call together. The paused agent runs
        // go with it, as they only serve the resume.
        return wouldRunRedacted
            ? StoppedAnswer.CreateToolActivity(activity.ToolCalls)
            : activity;
    }

    private static IEnumerable<ChatTurnToolCall> GetAllCalls(ChatTurnToolActivity activity)
    {
        return (activity.ToolCalls ?? [])
            .Concat((activity.AgentRuns ?? []).SelectMany(run => run?.ToolCalls ?? []));
    }

    // Whether a resumed run runs the call, or hands it to the client to run, with its stored arguments.
    private static bool IsStillToRun(ChatTurnToolCall call)
    {
        return call.Status is ChatTurnToolCallStatus.AwaitingApproval or ChatTurnToolCallStatus.AwaitingClient ||
            (call.Status == ChatTurnToolCallStatus.Requested && call.NeedsNoApproval && !call.Refused);
    }

    // A JSON object or array is redacted value by value, so it stays JSON: a pattern run over its source would replace
    // a number with a placeholder that has no quotes. Anything else is redacted as text.
    private static string RedactValue(string value, Func<string, string> redact)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        if (value.AsSpan().TrimStart() is ['{' or '[', ..])
        {
            try
            {
                using var document = JsonDocument.Parse(value);
                using var stream = new MemoryStream();
                var changed = false;

                using (var writer = new Utf8JsonWriter(stream, _writerOptions))
                {
                    Write(writer, document.RootElement, redact, ref changed);
                }

                // Unchanged values keep the text they were stored as.
                return changed
                    ? Encoding.UTF8.GetString(stream.ToArray())
                    : value;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Not JSON after all, such as a result that was cut, or a string in it that can't be read.
            }
        }

        return redact(value);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element, Func<string, string> redact, ref bool changed)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var names = new HashSet<string>(StringComparer.Ordinal);

                foreach (var property in element.EnumerateObject())
                {
                    var name = redact(property.Name);
                    changed |= !string.Equals(name, property.Name, StringComparison.Ordinal);

                    // Two keys can be redacted to the same placeholder, and neither value is to be lost.
                    var unique = name;

                    for (var i = 2; !names.Add(unique); i++)
                    {
                        unique = $"{name} {i}";
                    }

                    writer.WritePropertyName(unique);
                    Write(writer, property.Value, redact, ref changed);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();

                foreach (var item in element.EnumerateArray())
                {
                    Write(writer, item, redact, ref changed);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                WriteRedacted(writer, element, element.GetString(), redact, ref changed);
                break;

            case JsonValueKind.Number:
                // A phone, card or identity number can be sent as a number. Only whole numbers are read as one: the
                // digits of a score or a coordinate are not a phone number.
                var number = element.GetRawText();

                if (number.All(char.IsAsciiDigit))
                {
                    WriteRedacted(writer, element, number, redact, ref changed);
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
    }

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement element, string text, Func<string, string> redact, ref bool changed)
    {
        var redacted = redact(text);

        if (string.Equals(redacted, text, StringComparison.Ordinal))
        {
            element.WriteTo(writer);

            return;
        }

        changed = true;
        writer.WriteStringValue(redacted);
    }
}
