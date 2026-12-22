using System.Security.Claims;
using CrestApps.Core.Security;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The caller an AI tool is offered to or called by: a principal and how far it is trusted.
/// </summary>
public sealed class AIToolCaller
{
    private AIToolCaller(ClaimsPrincipal principal, AIToolCallerTrust trust)
    {
        Principal = principal;
        Trust = trust;
    }

    /// <summary>
    /// Gets the caller who is not signed in, with a principal that is not authenticated.
    /// </summary>
    public static AIToolCaller Visitor { get; } = new(CreateVisitorPrincipal(), AIToolCallerTrust.Visitor);

    /// <summary>
    /// Gets the principal of the caller. It is never <see langword="null"/>: a visitor has a principal that is not
    /// authenticated, so the application's authorization service can decide about the permissions it grants visitors.
    /// </summary>
    public ClaimsPrincipal Principal { get; }

    /// <summary>
    /// Gets how far the caller is trusted.
    /// </summary>
    public AIToolCallerTrust Trust { get; }

    /// <summary>
    /// Gets a value indicating whether the caller is not signed in.
    /// </summary>
    public bool IsVisitor => Trust == AIToolCallerTrust.Visitor;

    /// <summary>
    /// Gets the caller a principal stands for. A <see langword="null"/> principal, and one that is not authenticated,
    /// is a visitor. A principal marked as a service identity (see <see cref="AIServiceIdentity.IsServicePrincipal"/>)
    /// is a <see cref="AIToolCallerTrust.Service"/>. Any other authenticated principal is a
    /// <see cref="AIToolCallerTrust.User"/>.
    /// </summary>
    /// <param name="principal">The principal, or <see langword="null"/> when there is none.</param>
    /// <returns>The caller.</returns>
    public static AIToolCaller FromPrincipal(ClaimsPrincipal principal)
    {
        if (principal is null)
        {
            return Visitor;
        }

        if (AIServiceIdentity.IsServicePrincipal(principal))
        {
            return new AIToolCaller(principal, AIToolCallerTrust.Service);
        }

        return principal.Identities.Any(identity => identity.IsAuthenticated)
            ? new AIToolCaller(principal, AIToolCallerTrust.User)
            : new AIToolCaller(principal, AIToolCallerTrust.Visitor);
    }

    /// <summary>
    /// Gets the caller of the current operation, read from <see cref="IUserAccessor.User"/>.
    /// </summary>
    /// <param name="userAccessor">The accessor of the current principal, or <see langword="null"/> when there is none.</param>
    /// <returns>The caller. Without an accessor or a principal, a visitor.</returns>
    public static AIToolCaller From(IUserAccessor userAccessor)
    {
        return FromPrincipal(userAccessor?.User);
    }

    /// <summary>
    /// Creates a principal that is not authenticated, as a visitor has.
    /// </summary>
    /// <returns>The principal.</returns>
    public static ClaimsPrincipal CreateVisitorPrincipal()
    {
        return new ClaimsPrincipal(new ClaimsIdentity());
    }
}
