using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Decides whether a caller may call a tool. It is the one check behind both what a caller is offered and whether a
/// call runs: the tool registry asks it in offer mode before anything sees the list of tools (planning, scoping, tool
/// search, the system prompt, the MCP server's list), and every tool handed out asks it in call mode right before it
/// runs.
/// </summary>
/// <remarks>
/// <para>The default implementation decides from the tool's <see cref="AIToolAccessSubject.Rule"/>:</para>
/// <list type="bullet">
/// <item><description>No rule: never offered, never called.</description></item>
/// <item><description><see cref="AIToolAccessRule.AnonymousSafe"/>: offered to and called by anyone.</description></item>
/// <item><description><see cref="AIToolAccessRule.SignedInUser"/>: only a signed-in person (<see cref="AIToolCallerTrust.User"/>).</description></item>
/// <item><description>
/// A permission (a requirement, permission names or a record's default permission): the application's authorization
/// service decides, for visitors too, except that a permission never opens a <see cref="AIToolKind.Destructive"/> or
/// <see cref="AIToolKind.Security"/> tool to a visitor.
/// </description></item>
/// <item><description>
/// A policy: <see cref="IAIToolAccessPolicy.CanOfferAsync"/> to offer, <see cref="IAIToolAccessPolicy.AuthorizeAsync"/>
/// to call. A visitor is refused first unless <see cref="IAIToolAccessPolicy.DecidesForVisitors"/>.
/// </description></item>
/// </list>
/// <para>
/// A host registers its own implementation, or derives from the default, to decide differently. A host that derives
/// overrides <c>DefaultAIToolAccessGate.AuthorizePermissionAsync</c>, which decides every permission check, the ones
/// configured as data included.
/// </para>
/// </remarks>
public interface IAIToolAccessGate
{
    /// <summary>
    /// Decides whether a tool may be offered to a caller. The default implementation remembers the answer for the rest of
    /// the DI scope, by tool, caller and rule, so an offer may depend only on those.
    /// </summary>
    /// <param name="tool">The tool.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the tool may be offered.</returns>
    ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default);

    /// <summary>
    /// Decides whether one call of a tool may run. An exception refuses the call.
    /// </summary>
    /// <param name="tool">The tool.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="arguments">The arguments of the call. Their <see cref="AIFunctionArguments.Services"/> are the services of the call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decision.</returns>
    ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default);
}
