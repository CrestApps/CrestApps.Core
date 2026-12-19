using System.Security.Claims;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Gives work that runs without a person the identity it acts as, such as post-session tasks, workflow AI tasks, or an
/// MCP or A2A client that signs in with a key. Its AI tools are offered and called for that identity, as a
/// <see cref="AIToolCallerTrust.Service"/>: a tool that needs a signed-in person refuses it, and permissions and policies
/// decide on its grants.
/// </summary>
/// <remarks>
/// The default implementation returns <see langword="null"/>, so the work runs as a visitor and gets only the tools
/// every visitor may call. A host returns a principal made with <see cref="AIServiceIdentity.CreatePrincipal"/>, such as
/// one that carries the role an administrator chose for the profile. A principal that is not marked as a service
/// identity is marked before it is used (see <see cref="AIServiceIdentity.EnsureServicePrincipal"/>). Post-session tasks
/// read what a customer wrote, so give the identity only what the tasks need.
/// </remarks>
public interface IAIServiceIdentityProvider
{
    /// <summary>
    /// Gets the principal the work acts as.
    /// </summary>
    /// <param name="context">The work.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The principal, or <see langword="null"/> for a visitor.</returns>
    ValueTask<ClaimsPrincipal> GetPrincipalAsync(AIServiceIdentityContext context, CancellationToken cancellationToken = default);
}
