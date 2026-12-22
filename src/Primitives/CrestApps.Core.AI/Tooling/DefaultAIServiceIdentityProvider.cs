using System.Security.Claims;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIServiceIdentityProvider"/>: work without a person runs as a visitor.
/// </summary>
internal sealed class DefaultAIServiceIdentityProvider : IAIServiceIdentityProvider
{
    /// <summary>
    /// Gets no principal, so the work runs as a visitor.
    /// </summary>
    /// <param name="context">The work.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="null"/>.</returns>
    public ValueTask<ClaimsPrincipal> GetPrincipalAsync(AIServiceIdentityContext context, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<ClaimsPrincipal>(null);
    }
}
