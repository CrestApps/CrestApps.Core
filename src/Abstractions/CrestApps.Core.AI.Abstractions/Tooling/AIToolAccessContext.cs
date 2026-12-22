using System.Security.Claims;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Describes one call of a tool whose access is being checked.
/// </summary>
public sealed class AIToolAccessContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolAccessContext"/> class.
    /// </summary>
    /// <param name="subject">The tool.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="arguments">The arguments of the call.</param>
    /// <param name="services">The services of the call.</param>
    public AIToolAccessContext(
        AIToolAccessSubject subject,
        AIToolCaller caller,
        AIFunctionArguments arguments,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(services);

        Subject = subject;
        Caller = caller;
        Arguments = arguments;
        Services = services;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolAccessContext"/> class for a tool registered in code.
    /// </summary>
    /// <param name="definition">The registration of the tool.</param>
    /// <param name="user">The caller's principal. A <see langword="null"/> principal is a visitor.</param>
    /// <param name="arguments">The arguments of the call.</param>
    /// <param name="services">The services of the call.</param>
    public AIToolAccessContext(
        AIToolDefinitionEntry definition,
        ClaimsPrincipal user,
        AIFunctionArguments arguments,
        IServiceProvider services)
        : this(
            AIToolAccessSubject.ForDefinition(definition),
            AIToolCaller.FromPrincipal(user),
            arguments,
            services)
    {
    }

    /// <summary>
    /// Gets the tool.
    /// </summary>
    public AIToolAccessSubject Subject { get; }

    /// <summary>
    /// Gets the registration of the tool, or <see langword="null"/> for a tool that is not registered in code.
    /// </summary>
    public AIToolDefinitionEntry Definition => Subject.Definition;

    /// <summary>
    /// Gets the name of the tool.
    /// </summary>
    public string ToolName => Subject.Name;

    /// <summary>
    /// Gets the rule the tool declares.
    /// </summary>
    public AIToolAccessRule Rule => Subject.Rule;

    /// <summary>
    /// Gets the caller.
    /// </summary>
    public AIToolCaller Caller { get; }

    /// <summary>
    /// Gets the principal of the caller. It is never <see langword="null"/>: a visitor, and a call nobody makes, has a
    /// principal that is not authenticated.
    /// </summary>
    public ClaimsPrincipal User => Caller.Principal;

    /// <summary>
    /// Gets a value indicating whether the caller is authenticated, as a person or as a service identity. Use
    /// <see cref="IsSignedInUser"/> to accept only a person.
    /// </summary>
    public bool IsAuthenticated => !Caller.IsVisitor;

    /// <summary>
    /// Gets a value indicating whether the caller is a signed-in person, not a visitor and not a service identity.
    /// </summary>
    public bool IsSignedInUser => Caller.Trust == AIToolCallerTrust.User;

    /// <summary>
    /// Gets the arguments of the call. The model chose them, so treat them as untrusted input.
    /// </summary>
    public AIFunctionArguments Arguments { get; }

    /// <summary>
    /// Gets the services of the call.
    /// </summary>
    public IServiceProvider Services { get; }
}
