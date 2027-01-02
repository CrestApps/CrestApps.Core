using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// What the approval card of a call says the call would do: one plain sentence and, for a call about several records, a
/// line for each of them. See <see cref="AIToolBuilder{TTool}.WithApprovalSummary(Func{AIFunctionArguments, CancellationToken, ValueTask{ToolApprovalSummary}})"/>.
/// </summary>
/// <remarks>
/// The sentence and each line are text, not HTML or Markdown, and each is shown on one line whatever it holds, so a title
/// another user wrote can never add a line of its own.
/// </remarks>
public sealed class ToolApprovalSummary
{
    /// <summary>
    /// The most lines that are kept.
    /// </summary>
    public const int MaxItems = 100;

    /// <summary>
    /// The most characters of a line that are kept.
    /// </summary>
    public const int MaxItemLength = 200;

    /// <summary>
    /// Initializes a new instance of the <see cref="ToolApprovalSummary"/> class.
    /// </summary>
    /// <param name="text">The sentence.</param>
    /// <param name="items">The lines below it, such as one for each record the call changes.</param>
    public ToolApprovalSummary(string text, params IEnumerable<string> items)
    {
        Text = text;
        Items = items is null
            ? []
            : [.. items];
    }

    /// <summary>
    /// Gets the sentence.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Gets the lines below the sentence. Those after the first <see cref="MaxItems"/> are not shown, so a call about more
    /// records says how many in its sentence.
    /// </summary>
    public IReadOnlyList<string> Items { get; }

    /// <summary>
    /// Makes a summary of a sentence alone.
    /// </summary>
    /// <param name="text">The sentence.</param>
    /// <returns>The summary, or <see langword="null"/> without a sentence.</returns>
    [return: NotNullIfNotNull(nameof(text))]
    public static implicit operator ToolApprovalSummary(string text)
        => text is null
            ? null
            : new ToolApprovalSummary(text);

    /// <summary>
    /// Reads a summary from the text <see cref="ToolApprovalRequests.GetSummary"/> returned.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The summary, or <see langword="null"/> when there is none.</returns>
    public static ToolApprovalSummary Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var lines = text.Split('\n');

        return new ToolApprovalSummary(lines[0], lines.Skip(1));
    }
}
