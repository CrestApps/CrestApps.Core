namespace CrestApps.Core.AI.Security;

/// <summary>
/// Resolves the current visitor identity for AI chat requests.
/// </summary>
public interface IAIVisitorIdentityResolver
{
    /// <summary>
    /// Resolves the current visitor identity for the active request context.
    /// </summary>
    /// <returns>The resolved visitor identity.</returns>
    AIVisitorIdentity Resolve();

    /// <summary>
    /// Resolves only the visitor identifier for the active request context, writing the anonymous visitor cookie when there
    /// is none, without capturing the remote address.
    /// </summary>
    /// <returns>The visitor identifier, or <see langword="null"/> when there is no request.</returns>
    string ResolveVisitorId() => Resolve()?.VisitorId;
}
