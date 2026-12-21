using System.Security.Claims;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Applies what a user posts from a picker (of tools, agents or connections) to what is already saved, by one rule for
/// every editor and hub.
/// </summary>
/// <remarks>
/// <para>
/// The posted selection replaces the saved one only for the values the user may pick. A value the user may not pick keeps
/// its saved state: it stays when it was saved, whether or not it was posted, and it is never added. So a user can neither
/// add a value they may not pick, by posting its name, nor remove one that someone with more access chose, by saving a
/// picker that does not show it. The access gate still decides each offer and call when the selection is used.
/// </para>
/// <para>
/// The result keeps the saved values in their saved order, followed by the newly picked values in their posted order.
/// Empty values and duplicates are removed.
/// </para>
/// </remarks>
public static class AIToolPickerSelection
{
    /// <summary>
    /// Applies a posted selection to a saved one.
    /// </summary>
    /// <param name="savedValues">The values saved before the post, or <see langword="null"/> for none.</param>
    /// <param name="postedValues">The values the user posted, or <see langword="null"/> for none.</param>
    /// <param name="isPickable">Whether the user may pick a value.</param>
    /// <param name="comparer">The comparer of the values, or <see langword="null"/> for <see cref="StringComparer.Ordinal"/>.</param>
    /// <returns>The values to save.</returns>
    public static string[] Apply(
        IEnumerable<string> savedValues,
        IEnumerable<string> postedValues,
        Func<string, bool> isPickable,
        IEqualityComparer<string> comparer = null)
    {
        ArgumentNullException.ThrowIfNull(isPickable);

        comparer ??= StringComparer.Ordinal;

        var saved = Clean(savedValues, comparer);
        var posted = Clean(postedValues, comparer);
        var postedSet = new HashSet<string>(posted, comparer);
        var result = new List<string>();
        var seen = new HashSet<string>(comparer);

        foreach (var value in saved)
        {
            // A value the user may pick stays only when it is posted again; one they may not pick stays as it was saved.
            if ((!isPickable(value) || postedSet.Contains(value)) && seen.Add(value))
            {
                result.Add(value);
            }
        }

        foreach (var value in posted)
        {
            if (isPickable(value) && seen.Add(value))
            {
                result.Add(value);
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Applies a posted selection of tools to a saved one. A tool is pickable when it is registered, selectable, and the
    /// <paramref name="accessEvaluator"/> lets the user pick it, for its name or for one of its aliases that carries access.
    /// A name that is an alias of a tool, saved or posted, is stored under the tool's current name.
    /// </summary>
    /// <param name="toolDefinitions">The registered tools.</param>
    /// <param name="accessEvaluator">
    /// The evaluator of what the user may pick, or <see langword="null"/> when the host registers none: then no tool is
    /// pickable, the saved tools are kept as they are, and a warning is logged.
    /// </param>
    /// <param name="user">
    /// The user who posted the selection, or <see langword="null"/> for a visitor. It must be the caller the request's
    /// <see cref="Security.IUserAccessor"/> names: the other pickers of a form (<see cref="ApplyToolInstanceNamesAsync"/>
    /// and <see cref="ApplyAgentNamesAsync"/>) read the caller from there, and one form must decide for one principal.
    /// </param>
    /// <param name="savedToolNames">The tools saved before the post, or <see langword="null"/> for none.</param>
    /// <param name="postedToolNames">The tools the user posted, or <see langword="null"/> for none.</param>
    /// <param name="logger">
    /// The logger that records, once per call, that no tool could be picked because the host registers no evaluator, or
    /// <see langword="null"/>.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tool names to save.</returns>
    public static async Task<string[]> ApplyToolNamesAsync(
        AIToolDefinitionOptions toolDefinitions,
        IAIToolAccessEvaluator accessEvaluator,
        ClaimsPrincipal user,
        IEnumerable<string> savedToolNames,
        IEnumerable<string> postedToolNames,
        ILogger logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(toolDefinitions);

        var saved = toolDefinitions.ResolveToolNames(savedToolNames ?? []);
        var posted = toolDefinitions.ResolveToolNames(postedToolNames ?? []);
        var pickable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (accessEvaluator is null)
        {
            // Failing closed is right, but a picker that silently saves nothing a user ticks looks broken, so the
            // missing registration is made visible.
            logger?.LogWarning("No IAIToolAccessEvaluator is registered, so no tool can be picked: the saved tools are kept and none of the posted tools is added.");
        }
        else
        {
            foreach (var toolName in saved.Concat(posted).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (toolDefinitions.TryGetTool(toolName, out var definition) &&
                    definition.IsSelectable() &&
                    await accessEvaluator.IsAuthorizedAsync(user, toolName, definition))
                {
                    pickable.Add(toolName);
                }
            }
        }

        return Apply(saved, posted, pickable.Contains, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Applies a posted selection of agents to a saved one. An agent is pickable when it is one of
    /// <paramref name="agents"/>, is user-selectable (<see cref="AIAgentProfileExtensions.IsUserSelectableAgent"/>), the
    /// agents the pickers list, and the <see cref="IAIToolAccessGate"/> offers it to the caller of the request
    /// (<see cref="AIToolAccessSubject.ForAgentProfile"/>): its own access rule decides. Whether the agent's tools are
    /// offered does not matter here.
    /// </summary>
    /// <param name="services">
    /// The services of the request, whose <see cref="Security.IUserAccessor"/> names the caller. Without services or a gate,
    /// only an agent every caller may use is pickable.
    /// </param>
    /// <param name="agents">The agent profiles.</param>
    /// <param name="savedAgentNames">The agents saved before the post, or <see langword="null"/> for none.</param>
    /// <param name="postedAgentNames">The agents the user posted, or <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The agent names to save.</returns>
    public static async Task<string[]> ApplyAgentNamesAsync(
        IServiceProvider services,
        IEnumerable<AIProfile> agents,
        IEnumerable<string> savedAgentNames,
        IEnumerable<string> postedAgentNames,
        CancellationToken cancellationToken = default)
    {
        var pickable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var agent in agents ?? [])
        {
            if (agent is null || string.IsNullOrWhiteSpace(agent.Name) || !agent.IsUserSelectableAgent() || pickable.Contains(agent.Name))
            {
                continue;
            }

            if (await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForAgentProfile(agent), cancellationToken))
            {
                pickable.Add(agent.Name);
            }
        }

        return Apply(savedAgentNames, postedAgentNames, pickable.Contains, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets the names of the tool instances a user may pick: those the access gate would offer to the caller of the
    /// request, by the rules of each instance and of its source.
    /// </summary>
    /// <param name="services">The services of the request, whose caller is the user.</param>
    /// <param name="instances">The tool instances.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The names of the pickable instances.</returns>
    public static async Task<HashSet<string>> GetPickableToolInstanceNamesAsync(
        IServiceProvider services,
        IEnumerable<AIToolInstance> instances,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = services.GetService<IOptions<AIOptions>>()?.Value ?? new AIOptions();
        var pickable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var instance in instances ?? [])
        {
            if (instance is null || string.IsNullOrWhiteSpace(instance.Name) || pickable.Contains(instance.Name))
            {
                continue;
            }

            if (await services.IsAIToolOfferedAsync(options.CreateToolInstanceSubject(instance), cancellationToken))
            {
                pickable.Add(instance.Name);
            }
        }

        return pickable;
    }

    /// <summary>
    /// Applies a posted selection of tool instances to a saved one. An instance is pickable when the access gate would
    /// offer it to the caller of the request (see <see cref="GetPickableToolInstanceNamesAsync"/>).
    /// </summary>
    /// <param name="services">The services of the request, whose caller is the user.</param>
    /// <param name="instances">The tool instances.</param>
    /// <param name="savedNames">The instances saved before the post, or <see langword="null"/> for none.</param>
    /// <param name="postedNames">The instances the user posted, or <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The instance names to save.</returns>
    public static async Task<string[]> ApplyToolInstanceNamesAsync(
        IServiceProvider services,
        IEnumerable<AIToolInstance> instances,
        IEnumerable<string> savedNames,
        IEnumerable<string> postedNames,
        CancellationToken cancellationToken = default)
    {
        var pickable = await GetPickableToolInstanceNamesAsync(services, instances, cancellationToken);

        return Apply(savedNames, postedNames, pickable.Contains, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Applies a posted selection of connections to a saved one. A connection is pickable when every
    /// <see cref="IAIConnectionSelectionFilter"/> of <paramref name="connectionType"/> keeps it; none is when no filter
    /// handles the type.
    /// </summary>
    /// <param name="filters">The registered connection filters.</param>
    /// <param name="connectionType">The kind of connection, one of <see cref="AIConnectionSelectionTypes"/>.</param>
    /// <param name="savedConnectionIds">The connections saved before the post, or <see langword="null"/> for none.</param>
    /// <param name="postedConnectionIds">The connections the user posted, or <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The connection ids to save.</returns>
    public static async Task<string[]> ApplyConnectionIdsAsync(
        IEnumerable<IAIConnectionSelectionFilter> filters,
        string connectionType,
        IEnumerable<string> savedConnectionIds,
        IEnumerable<string> postedConnectionIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentException.ThrowIfNullOrEmpty(connectionType);

        var saved = Clean(savedConnectionIds, StringComparer.Ordinal);
        var posted = Clean(postedConnectionIds, StringComparer.Ordinal);
        var pickable = await filters.FilterConnectionIdsAsync(connectionType, saved.Concat(posted), cancellationToken);
        var pickableSet = new HashSet<string>(pickable ?? [], StringComparer.Ordinal);

        return Apply(saved, posted, pickableSet.Contains, StringComparer.Ordinal);
    }

    private static List<string> Clean(IEnumerable<string> values, IEqualityComparer<string> comparer)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(comparer);

        foreach (var value in values ?? [])
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                result.Add(value);
            }
        }

        return result;
    }
}
