using CrestApps.Core.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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
    /// Determines whether a tool registered in code may be offered to the caller of the request, for code that names
    /// the tool to the model, such as instructions that tell the model which tool searches the documents.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="toolName">The name of the tool, or one of its aliases, such as the earlier name of a renamed tool.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the tool is registered and may be offered; <see langword="false"/> for a tool that
    /// is not registered, so the model is never told about a tool it does not have.
    /// </returns>
    public static async ValueTask<bool> IsAIToolOfferedAsync(this IServiceProvider services, string toolName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolName);

        var definitions = services?.GetService<IOptions<AIToolDefinitionOptions>>()?.Value;

        if (definitions is null || !definitions.TryGetTool(toolName, out var definition))
        {
            return false;
        }

        return await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForDefinition(definition), cancellationToken);
    }

    /// <summary>
    /// Keeps the names of the tools registered in code that may be offered to the caller of the request.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="toolNames">The names of the tools.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The names the tools that are registered and may be offered are registered under, in their order: an alias is
    /// given as the name of its tool, the name the model knows the tool by.
    /// </returns>
    public static async Task<string[]> GetOfferedAIToolNamesAsync(
        this IServiceProvider services,
        IEnumerable<string> toolNames,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        var definitions = services?.GetService<IOptions<AIToolDefinitionOptions>>()?.Value;
        var offered = new List<string>();

        foreach (var toolName in toolNames)
        {
            if (!string.IsNullOrEmpty(toolName) && await services.IsAIToolOfferedAsync(toolName, cancellationToken))
            {
                var registeredName = definitions?.ResolveToolName(toolName) ?? toolName;

                if (!offered.Contains(registeredName, StringComparer.OrdinalIgnoreCase))
                {
                    offered.Add(registeredName);
                }
            }
        }

        return [.. offered];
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
