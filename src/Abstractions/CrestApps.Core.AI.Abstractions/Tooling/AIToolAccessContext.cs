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
    /// <param name="definition">The registration of the tool.</param>
    /// <param name="user">The caller, or <see langword="null"/> when there is none.</param>
    /// <param name="arguments">The arguments of the call.</param>
    /// <param name="services">The services of the call.</param>
    public AIToolAccessContext(
        AIToolDefinitionEntry definition,
        ClaimsPrincipal user,
        AIFunctionArguments arguments,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(services);

        Definition = definition;
        User = user;
        Arguments = arguments;
        Services = services;
    }

    /// <summary>
    /// Gets the registration of the tool.
    /// </summary>
    public AIToolDefinitionEntry Definition { get; }

    /// <summary>
    /// Gets the registered name of the tool.
    /// </summary>
    public string ToolName => Definition.Name;

    /// <summary>
    /// Gets the rule the tool declares.
    /// </summary>
    public AIToolAccessRule Rule => Definition.AccessRule;

    /// <summary>
    /// Gets the caller. It is <see langword="null"/> when nobody made the call, such as background work, and a
    /// principal that is not authenticated for a visitor who is not signed in.
    /// </summary>
    public ClaimsPrincipal User { get; }

    /// <summary>
    /// Gets a value indicating whether the caller is signed in.
    /// </summary>
    public bool IsAuthenticated => User is not null && User.Identities.Any(identity => identity.IsAuthenticated);

    /// <summary>
    /// Gets the arguments of the call. The model chose them, so treat them as untrusted input.
    /// </summary>
    public AIFunctionArguments Arguments { get; }

    /// <summary>
    /// Gets the services of the call.
    /// </summary>
    public IServiceProvider Services { get; }
}
