using System.Security.Claims;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Marks the principal that background work runs as, such as post-session tasks, workflows, or an MCP or A2A client
/// that signs in with a key, so the AI tool gate treats it as a <see cref="AIToolCallerTrust.Service"/> and not as a
/// person. Hosts create such a principal with <see cref="CreatePrincipal"/> and recognize one with
/// <see cref="IsServicePrincipal"/>.
/// </summary>
/// <remarks>
/// A service identity is not a person: a tool that needs a signed-in person (<see cref="AIToolAccessRule.SignedInUser"/>)
/// refuses it, while permissions and policies decide on the grants the principal carries, such as a role claim.
/// </remarks>
public static class AIServiceIdentity
{
    /// <summary>
    /// The authentication type of the identity that marks a service principal.
    /// </summary>
    public const string AuthenticationType = "AIService";

    /// <summary>
    /// The type of the claim that marks a service principal. Its value names the service identity, such as the role it
    /// acts as.
    /// </summary>
    public const string ClaimType = "crestapps:ai_service_identity";

    /// <summary>
    /// Determines whether a principal is a service identity: one of its identities is authenticated, has the
    /// <see cref="AuthenticationType"/> authentication type and carries a <see cref="ClaimType"/> claim, as the
    /// identities <see cref="CreatePrincipal"/> and <see cref="EnsureServicePrincipal"/> make. The claim on any other
    /// identity, such as one mapped from an external token, is ignored, so it cannot be used to pass as a service.
    /// </summary>
    /// <param name="principal">The principal.</param>
    /// <returns><see langword="true"/> when the principal is a service identity.</returns>
    public static bool IsServicePrincipal(ClaimsPrincipal principal)
    {
        if (principal is null)
        {
            return false;
        }

        foreach (var identity in principal.Identities)
        {
            if (identity.IsAuthenticated &&
                string.Equals(identity.AuthenticationType, AuthenticationType, StringComparison.Ordinal) &&
                identity.HasClaim(claim => string.Equals(claim.Type, ClaimType, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the name of a service identity: the value of the <see cref="ClaimType"/> claim of the identity that marks the
    /// principal as one (see <see cref="IsServicePrincipal"/>).
    /// </summary>
    /// <param name="principal">The principal.</param>
    /// <returns>The name, or <see langword="null"/> when the principal is not a service identity.</returns>
    public static string GetServiceName(ClaimsPrincipal principal)
    {
        if (principal is null)
        {
            return null;
        }

        foreach (var identity in principal.Identities)
        {
            if (identity.IsAuthenticated &&
                string.Equals(identity.AuthenticationType, AuthenticationType, StringComparison.Ordinal) &&
                identity.FindFirst(ClaimType)?.Value is { Length: > 0 } name)
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>
    /// Creates a service principal: an authenticated identity of the <see cref="AuthenticationType"/> authentication
    /// type, with a <see cref="ClaimType"/> claim and a name claim that carry <paramref name="name"/>, and the given
    /// claims, such as the roles it acts as.
    /// </summary>
    /// <param name="name">The name of the service identity, such as the role it acts as.</param>
    /// <param name="claims">The other claims of the identity, or <see langword="null"/> for none.</param>
    /// <returns>The principal.</returns>
    public static ClaimsPrincipal CreatePrincipal(string name, IEnumerable<Claim> claims = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var identityClaims = new List<Claim>
        {
            new(ClaimType, name),
            new(ClaimTypes.Name, name),
        };

        if (claims is not null)
        {
            identityClaims.AddRange(claims.Where(claim => claim is not null));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(identityClaims, AuthenticationType, ClaimTypes.Name, ClaimTypes.Role));
    }

    /// <summary>
    /// Gets a principal that is marked as a service identity. A principal that already is one is returned as it is.
    /// Any other gets an identity of the <see cref="AuthenticationType"/> authentication type next to its own, so its
    /// claims keep deciding about permissions while the AI tool gate no longer treats it as a person.
    /// </summary>
    /// <param name="principal">The principal.</param>
    /// <param name="name">The name of the service identity, used for the marking claim.</param>
    /// <returns>The marked principal.</returns>
    public static ClaimsPrincipal EnsureServicePrincipal(ClaimsPrincipal principal, string name)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (IsServicePrincipal(principal))
        {
            return principal;
        }

        var marked = new ClaimsPrincipal(principal.Identities);

        marked.AddIdentity(new ClaimsIdentity(
            [new Claim(ClaimType, string.IsNullOrWhiteSpace(name) ? AuthenticationType : name)],
            AuthenticationType));

        return marked;
    }
}
