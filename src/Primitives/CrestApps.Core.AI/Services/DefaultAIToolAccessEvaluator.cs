using System.Security.Claims;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// The default <see cref="IAIToolAccessEvaluator"/>: a user may pick a tool registered in code when
/// <see cref="IAIToolAccessGate"/> would offer it to them, so the pickers never show a tool that would refuse the user's
/// calls. A tool that is not registered in code, such as a tool instance, is left to its own source and may be picked.
/// </summary>
/// <remarks>
/// A host layers its editor permissions on top, by registering its own evaluator, for example one that also requires a
/// permission to put a tool on a profile. Whatever an evaluator decides, the gate still decides each offer and each
/// call at run time.
/// </remarks>
internal sealed class DefaultAIToolAccessEvaluator : IAIToolAccessEvaluator
{
    private readonly IAIToolAccessGate _accessGate;
    private readonly AIToolDefinitionOptions _toolDefinitions;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultAIToolAccessEvaluator"/> class.
    /// </summary>
    /// <param name="accessGate">The access gate.</param>
    /// <param name="toolDefinitions">The registered tools.</param>
    public DefaultAIToolAccessEvaluator(
        IAIToolAccessGate accessGate,
        IOptions<AIToolDefinitionOptions> toolDefinitions)
    {
        _accessGate = accessGate;
        _toolDefinitions = toolDefinitions.Value;
    }

    /// <summary>
    /// Determines whether a user may pick a tool.
    /// </summary>
    /// <param name="user">The user, or <see langword="null"/> for a visitor.</param>
    /// <param name="toolName">The name of the tool, one of its aliases, or the function name of a tool instance.</param>
    /// <returns><see langword="true"/> when the user may pick the tool.</returns>
    public async Task<bool> IsAuthorizedAsync(ClaimsPrincipal user, string toolName)
    {
        if (string.IsNullOrEmpty(toolName) || !_toolDefinitions.TryGetTool(toolName, out var definition))
        {
            return true;
        }

        return await _accessGate.CanOfferAsync(AIToolAccessSubject.ForDefinition(definition), AIToolCaller.FromPrincipal(user));
    }
}
