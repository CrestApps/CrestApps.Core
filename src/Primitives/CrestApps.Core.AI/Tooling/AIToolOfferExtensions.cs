using CrestApps.Core.Security;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Asks the <see cref="IAIToolAccessGate"/> of a request whether a tool may be offered to the caller of the request,
/// for code that names tools to the model outside the tool registry, such as the system prompt.
/// </summary>
public static class AIToolOfferExtensions
{
    /// <summary>
    /// Determines whether a tool may be offered to the caller of the request: the principal of
    /// <see cref="IUserAccessor"/>, or a visitor when there is none.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="subject">The tool.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the tool may be offered. Without services or a gate, only a tool every caller may use
    /// is offered.
    /// </returns>
    public static async ValueTask<bool> IsAIToolOfferedAsync(this IServiceProvider services, AIToolAccessSubject subject, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);

        var gate = services?.GetService<IAIToolAccessGate>();

        if (gate is null)
        {
            return subject.Rule?.IsAnonymousSafe == true;
        }

        return await gate.CanOfferAsync(subject, AIToolCaller.From(services.GetService<IUserAccessor>()), cancellationToken);
    }

    /// <summary>
    /// Keeps the tools registered in code that may be offered to the caller of the request.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="definitions">The registrations of the tools.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The registrations of the tools that may be offered, in their order.</returns>
    public static async Task<List<AIToolDefinitionEntry>> GetOfferedAIToolsAsync(
        this IServiceProvider services,
        IEnumerable<AIToolDefinitionEntry> definitions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        var offered = new List<AIToolDefinitionEntry>();

        foreach (var definition in definitions)
        {
            if (await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForDefinition(definition), cancellationToken))
            {
                offered.Add(definition);
            }
        }

        return offered;
    }
}
