using System.Security.Claims;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Describes a question the <see cref="IAIToolAccessGate"/> asks before there is a call: whether a tool may be offered
/// to a caller, so it appears in the tools a model, an MCP client or a browser agent is given.
/// </summary>
public sealed class AIToolOfferContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolOfferContext"/> class.
    /// </summary>
    /// <param name="subject">The tool.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="services">The services of the request.</param>
    public AIToolOfferContext(
        AIToolAccessSubject subject,
        AIToolCaller caller,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(services);

        Subject = subject;
        Caller = caller;
        Services = services;
    }

    /// <summary>
    /// Gets the tool.
    /// </summary>
    public AIToolAccessSubject Subject { get; }

    /// <summary>
    /// Gets the name of the tool.
    /// </summary>
    public string ToolName => Subject.Name;

    /// <summary>
    /// Gets the caller.
    /// </summary>
    public AIToolCaller Caller { get; }

    /// <summary>
    /// Gets the principal of the caller. It is never <see langword="null"/>: a visitor has a principal that is not
    /// authenticated.
    /// </summary>
    public ClaimsPrincipal User => Caller.Principal;

    /// <summary>
    /// Gets the services of the request.
    /// </summary>
    public IServiceProvider Services { get; }
}
