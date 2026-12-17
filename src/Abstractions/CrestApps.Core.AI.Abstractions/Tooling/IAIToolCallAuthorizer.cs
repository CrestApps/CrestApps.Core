namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Decides whether a call of a tool that declares a permission or a policy may run. The default implementation
/// refuses a call nobody makes, checks a permission with the application's authorization service, and runs a policy for
/// a signed-in caller. A host registers its own implementation to decide differently.
/// </summary>
/// <remarks>
/// It is not asked about a tool that is <see cref="AIToolAccessRule.AnonymousSafe"/>, which anyone may call, or about
/// a tool that declares no rule (see <see cref="AIToolDefinitionOptions.RequireAccessRules"/>). It differs from
/// <see cref="IAIToolAccessEvaluator"/>, which decides which tools a person may pick for a chat interaction.
/// </remarks>
public interface IAIToolCallAuthorizer
{
    /// <summary>
    /// Decides whether the call may run. An exception refuses the call.
    /// </summary>
    /// <param name="context">The call, with the tool's rule in <see cref="AIToolAccessContext.Rule"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decision.</returns>
    ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default);
}
