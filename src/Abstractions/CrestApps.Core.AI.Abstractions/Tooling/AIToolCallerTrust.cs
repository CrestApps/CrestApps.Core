namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Says what kind of caller an AI tool is offered to or called by.
/// </summary>
public enum AIToolCallerTrust
{
    /// <summary>
    /// A caller who is not signed in: a visitor of the site, a phone or text message customer, or work that runs for
    /// nobody. A request with no principal at all is a visitor's: nothing is trusted because nobody is named.
    /// </summary>
    Visitor,

    /// <summary>
    /// A signed-in person.
    /// </summary>
    User,

    /// <summary>
    /// A service identity that background work runs as, such as post-session tasks, workflows or an MCP or A2A client
    /// that signs in with a key (see <see cref="AIServiceIdentity"/>). It is not a person: a tool that needs a signed-in
    /// person refuses it, and permissions and policies decide on the grants of the identity.
    /// </summary>
    Service,
}
