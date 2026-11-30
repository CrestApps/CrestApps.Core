using System.Text.RegularExpressions;
using CrestApps.Core.AI.Security;

namespace CrestApps.Core.AI.Services;

internal abstract class RegexPromptSecurityRuleBase : IPromptSecurityRule
{
    private readonly IReadOnlyList<string> _categories;
    private readonly IReadOnlyDictionary<string, string> _metadata;
    private readonly string _reason;
    private readonly int _score;
    private readonly PromptRiskLevel _severity;
    private readonly RegexEvaluationTarget _target;

    protected RegexPromptSecurityRuleBase(
        string ruleId,
        PromptRiskLevel severity,
        int score,
        string reason,
        RegexEvaluationTarget target,
        params string[] categories)
    {
        RuleId = ruleId;
        _severity = severity;
        _score = score;
        _reason = reason;
        _target = target;
        _categories = categories ?? [];
        _metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ruleType"] = "regex",
        };
    }

    public string RuleId { get; }

    public ValueTask<PromptSecurityRuleResult> EvaluateAsync(PromptSecurityEvaluationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if ((_target & RegexEvaluationTarget.Normalized) != 0 && IsMatch(GetRegex(), context.NormalizedInput, out var timedOut))
        {
            return ValueTask.FromResult(CreateResult(false, timedOut));
        }

        if ((_target & RegexEvaluationTarget.Folded) != 0
            && !string.Equals(context.NormalizedInput, context.FoldedInput, StringComparison.Ordinal)
            && IsMatch(GetRegex(), context.FoldedInput, out timedOut))
        {
            return ValueTask.FromResult(CreateResult(true, timedOut));
        }

        return ValueTask.FromResult<PromptSecurityRuleResult>(null);
    }

    protected abstract Regex GetRegex();

    /// <summary>
    /// Creates the rule's finding.
    /// </summary>
    /// <param name="matchedOnFoldedInput">Whether the finding came from the homoglyph-folded input.</param>
    /// <param name="timedOut">Whether the pattern timed out, so the finding is the fail-closed outcome of a timeout.</param>
    /// <returns>The rule's finding.</returns>
    private PromptSecurityRuleResult CreateResult(bool matchedOnFoldedInput, bool timedOut)
    {
        return new PromptSecurityRuleResult
        {
            RuleId = RuleId,
            Categories = _categories,
            Severity = _severity,
            Score = _score,
            Reason = timedOut
                ? "The rule's pattern timed out, so the input is treated as a match."
                : _reason,
            Metadata = timedOut
                ? new Dictionary<string, string>(_metadata, StringComparer.Ordinal)
                {
                    [PromptSecurityRegex.MatchTimedOutMetadataKey] = "true",
                }
                : _metadata,
            MatchedOnFoldedInput = matchedOnFoldedInput,
        };
    }

    /// <summary>
    /// Determines whether the pattern matches non-blank input, counting a timeout as a match.
    /// </summary>
    /// <param name="regex">The rule's pattern.</param>
    /// <param name="input">The input to check.</param>
    /// <param name="timedOut">Set to <see langword="true"/> when the pattern timed out.</param>
    /// <returns><see langword="true"/> when the pattern matches or timed out.</returns>
    private static bool IsMatch(Regex regex, string input, out bool timedOut)
    {
        timedOut = false;

        return !string.IsNullOrWhiteSpace(input) && PromptSecurityRegex.IsMatch(regex, input, out timedOut);
    }
}
