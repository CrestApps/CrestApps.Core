using CrestApps.Core.Security;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Runs work without a person as the identity <see cref="IAIServiceIdentityProvider"/> gives it.
/// </summary>
public static class AIServiceIdentityExtensions
{
    /// <summary>
    /// Asks the service identity provider for the identity of the work and makes it the caller of the current
    /// asynchronous flow, through <see cref="IUserAccessor.BeginScope"/>, until the returned scope is disposed. Without a
    /// provider or a principal the work runs as a visitor, never as whoever started it.
    /// </summary>
    /// <param name="services">The services of the work.</param>
    /// <param name="context">The work.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The scope, or one that does nothing when there is no user accessor.</returns>
    public static async ValueTask<IDisposable> BeginAIServiceIdentityScopeAsync(
        this IServiceProvider services,
        AIServiceIdentityContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        var userAccessor = services.GetService<IUserAccessor>();

        if (userAccessor is null)
        {
            return NoScope.Instance;
        }

        var provider = services.GetService<IAIServiceIdentityProvider>();
        var principal = provider is null
            ? null
            : await provider.GetPrincipalAsync(context, cancellationToken);

        if (principal is not null)
        {
            principal = AIServiceIdentity.EnsureServicePrincipal(principal, context.Kind.ToString());
        }

        return userAccessor.BeginScope(principal);
    }

    private sealed class NoScope : IDisposable
    {
        public static NoScope Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}
