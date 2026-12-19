using System.Security.Claims;
using CrestApps.Core.Security;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Runs work without a person as the identity <see cref="IAIServiceIdentityProvider"/> gives it.
/// </summary>
public static class AIServiceIdentityExtensions
{
    /// <summary>
    /// Asks the service identity provider for the principal of work without a person. The principal is marked as a
    /// service identity (see <see cref="AIServiceIdentity.EnsureServicePrincipal"/>).
    /// </summary>
    /// <remarks>
    /// This only resolves the principal. Make it the caller with <see cref="BeginAIServiceIdentityScope"/> in the
    /// method that runs the work: the caller of an asynchronous flow lives in an <see cref="AsyncLocal{T}"/>, and a value
    /// set inside an <see langword="async"/> method is undone when that method returns.
    /// </remarks>
    /// <param name="services">The services of the work.</param>
    /// <param name="context">The work.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The service principal, or <see langword="null"/> when the work runs as a visitor.</returns>
    public static async ValueTask<ClaimsPrincipal> ResolveAIServiceIdentityAsync(
        this IServiceProvider services,
        AIServiceIdentityContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        var provider = services.GetService<IAIServiceIdentityProvider>();
        var principal = provider is null
            ? null
            : await provider.GetPrincipalAsync(context, cancellationToken);

        return principal is null
            ? null
            : AIServiceIdentity.EnsureServicePrincipal(principal, context.Kind.ToString());
    }

    /// <summary>
    /// Gets the principal of a client that signed in with a key, such as the key of the MCP server or of the A2A host:
    /// the principal the service identity provider gives for the kind of work, or else a service identity named
    /// <paramref name="defaultName"/> with no grants. Either way the client is a service identity, never a signed-in
    /// person, so a key cannot pass a check that only people pass, such as <c>RequireSignedInUser</c>.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="context">The work, such as <see cref="AIServiceIdentityKind.McpKey"/> or <see cref="AIServiceIdentityKind.A2AKey"/>.</param>
    /// <param name="defaultName">The name of the service identity when the provider gives none.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The service principal.</returns>
    public static async ValueTask<ClaimsPrincipal> GetKeyClientPrincipalAsync(
        this IServiceProvider services,
        AIServiceIdentityContext context,
        string defaultName,
        CancellationToken cancellationToken = default)
    {
        return await services.ResolveAIServiceIdentityAsync(context, cancellationToken)
            ?? AIServiceIdentity.CreatePrincipal(string.IsNullOrWhiteSpace(defaultName) ? context.Kind.ToString() : defaultName);
    }

    /// <summary>
    /// Makes a principal the caller of the current asynchronous flow, through <see cref="IUserAccessor.BeginScope"/>,
    /// until the returned scope is disposed. A <see langword="null"/> principal makes the work a visitor's, never that of
    /// whoever started it. Call it synchronously in the method that runs the work, not inside a helper that is
    /// <see langword="async"/>.
    /// </summary>
    /// <param name="services">The services of the work.</param>
    /// <param name="principal">The principal from <see cref="ResolveAIServiceIdentityAsync"/>, or <see langword="null"/>.</param>
    /// <returns>The scope, or one that does nothing when there is no user accessor.</returns>
    public static IDisposable BeginAIServiceIdentityScope(this IServiceProvider services, ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(services);

        var userAccessor = services.GetService<IUserAccessor>();

        return userAccessor is null
            ? NoScope.Instance
            : userAccessor.BeginScope(principal);
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();

        public void Dispose()
        {
        }
    }
}
