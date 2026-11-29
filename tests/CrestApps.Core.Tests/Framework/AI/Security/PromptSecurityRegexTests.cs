using System.Reflection;
using System.Text.RegularExpressions;
using CrestApps.Core.AI.Security;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Benchmarks;

namespace CrestApps.Core.Tests.Framework.AI.Security;

/// <summary>
/// Verifies the match timeout of the built-in prompt and output security patterns.
/// </summary>
public sealed class PromptSecurityRegexTests
{
    /// <summary>
    /// Verifies every generated pattern of the built-in rules, the output filter, and the legacy output filter the
    /// differential tests compare against allows the shared timeout, so none of them fails a safe input on a busy host
    /// with a budget shorter than its first match can take.
    /// </summary>
    [Fact]
    public void BuiltInSecurityPatterns_UseTheSharedMatchTimeout()
    {
        var ruleTypes = typeof(DefaultOutputSecurityFilter).Assembly
            .GetTypes()
            .Where(type => !type.IsAbstract && typeof(IPromptSecurityRule).IsAssignableFrom(type))
            .ToArray();

        Type[] filterTypes = [typeof(DefaultOutputSecurityFilter), typeof(LegacyDefaultOutputSecurityFilter)];

        Assert.Contains(typeof(EncodedExfiltrationRule), ruleTypes);
        Assert.Contains(typeof(HiddenContextDisclosureRule), ruleTypes);

        foreach (var patternType in filterTypes.Concat(ruleTypes.Where(typeof(RegexPromptSecurityRuleBase).IsAssignableFrom)))
        {
            Assert.NotEmpty(GetGeneratedPatterns(patternType));
        }

        var patterns = ruleTypes.Concat(filterTypes).SelectMany(GetGeneratedPatterns);
        var sharedTimeout = TimeSpan.FromMilliseconds(PromptSecurityRegex.MatchTimeoutMilliseconds);

        Assert.All(patterns, pattern => Assert.Equal(sharedTimeout, pattern.MatchTimeout));
    }

    /// <summary>
    /// Gets the generated patterns a security type declares.
    /// </summary>
    /// <param name="securityType">The rule or filter type.</param>
    /// <returns>The patterns of the type's <c>[GeneratedRegex]</c> methods.</returns>
    private static Regex[] GetGeneratedPatterns(Type securityType)
    {
        return securityType
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(method => method.ReturnType == typeof(Regex) && method.GetParameters().Length == 0)
            .Select(method => (Regex)method.Invoke(null, null))
            .ToArray();
    }
}
