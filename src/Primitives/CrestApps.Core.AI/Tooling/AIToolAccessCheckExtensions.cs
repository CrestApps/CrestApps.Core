using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Lets code that hands a tool to a client outside the tool registry, such as the MCP server or the WebMCP endpoints,
/// run the same checks the registry's tools run.
/// </summary>
public static class AIToolAccessCheckExtensions
{
    /// <summary>
    /// Wraps a function so <see cref="IAIToolAccessGate.CanCallAsync"/> decides each call for the caller of the
    /// request, as the registry's tools do. A refused call returns a refusal and reports the call as failed.
    /// </summary>
    /// <param name="function">The function.</param>
    /// <param name="subject">The tool and its rule.</param>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    /// <returns>The function that checks its access before each call.</returns>
    public static AIFunction WithAccessCheck(this AIFunction function, AIToolAccessSubject subject, ILogger logger = null)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(subject);

        return function is AccessCheckedAIFunction { Subject: not null } checkedFunction && checkedFunction.Subject == subject
            ? function
            : new AccessCheckedAIFunction(subject, function, logger);
    }

    /// <summary>
    /// Determines whether an agent may be offered to the caller of the request: its own rule lets the caller in, and it
    /// has something to work with for the caller (it names no tools, has knowledge or connections of its own, or at
    /// least one of its tools is offered to the caller).
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="agent">The agent profile.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the agent may be offered.</returns>
    public static async ValueTask<bool> IsAIAgentOfferedAsync(this IServiceProvider services, AIProfile agent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);

        return await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForAgentProfile(agent), cancellationToken) &&
            await AgentToolRegistryProvider.HasSomethingForTheCallerAsync(services, agent, cancellationToken);
    }
}
