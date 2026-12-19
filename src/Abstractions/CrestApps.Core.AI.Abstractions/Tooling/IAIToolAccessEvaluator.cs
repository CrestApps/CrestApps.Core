using System.Security.Claims;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Decides whether a user may pick an AI tool: put it on a profile, a template or a chat interaction, or give it to an
/// MCP client or a browser agent.
/// </summary>
/// <remarks>
/// <para>
/// Picking is not calling. Which tools a request offers to its caller, and whether each call runs, is decided by
/// <see cref="IAIToolAccessGate"/>, for every request, AI sessions and chat interactions alike, whatever the evaluator
/// says. The evaluator only keeps the pickers and the lists of direct clients to what a user may pick.
/// </para>
/// <para>
/// The default evaluator lets a user pick a tool registered in code when the gate would offer it to them, and any tool
/// that is not registered in code. A host layers its editor permissions on top by registering its own evaluator.
/// </para>
/// </remarks>
public interface IAIToolAccessEvaluator
{
    /// <summary>
    /// Determines whether the specified user may pick the given tool.
    /// </summary>
    /// <param name="user">The current user principal, or <see langword="null"/> for a visitor.</param>
    /// <param name="toolName">The name of the AI tool to authorize.</param>
    /// <returns><c>true</c> if the user is authorized; otherwise <c>false</c>.</returns>
    Task<bool> IsAuthorizedAsync(ClaimsPrincipal user, string toolName);
}
