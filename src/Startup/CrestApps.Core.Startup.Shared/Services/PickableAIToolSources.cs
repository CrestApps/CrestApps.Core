using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// Narrows what a chat interaction's pickers list to what the user may pick, by the rules the save applies (see
/// <see cref="AIToolPickerSelection"/>): a connection every <see cref="IAIConnectionSelectionFilter"/> of its type keeps,
/// and a tool instance or an agent the access gate would offer to the caller of the request. A picker that lists what
/// the save would drop shows the user tools, endpoints and agents they cannot use.
/// </summary>
public static class PickableAIToolSources
{
    /// <summary>
    /// Gets the connections of a type the user may pick.
    /// </summary>
    /// <typeparam name="T">The type of the connections.</typeparam>
    /// <param name="services">The services of the request, whose caller is the user.</param>
    /// <param name="connections">The connections.</param>
    /// <param name="connectionType">The kind of connection, one of <see cref="AIConnectionSelectionTypes"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pickable connections, in their order.</returns>
    public static async Task<List<T>> GetConnectionsAsync<T>(
        IServiceProvider services,
        IEnumerable<T> connections,
        string connectionType,
        CancellationToken cancellationToken = default)
        where T : CatalogItem
    {
        ArgumentNullException.ThrowIfNull(services);

        var all = (connections ?? []).Where(connection => connection is not null).ToList();
        var pickable = await services.GetServices<IAIConnectionSelectionFilter>()
            .FilterConnectionIdsAsync(connectionType, all.Select(connection => connection.ItemId), cancellationToken);
        var pickableIds = new HashSet<string>(pickable ?? [], StringComparer.Ordinal);

        return [.. all.Where(connection => pickableIds.Contains(connection.ItemId))];
    }

    /// <summary>
    /// Gets the tool instances the user may pick.
    /// </summary>
    /// <param name="services">The services of the request, whose caller is the user.</param>
    /// <param name="instances">The tool instances.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pickable instances, in their order.</returns>
    public static async Task<List<AIToolInstance>> GetToolInstancesAsync(
        IServiceProvider services,
        IEnumerable<AIToolInstance> instances,
        CancellationToken cancellationToken = default)
    {
        var all = (instances ?? []).Where(instance => instance is not null).ToList();
        var pickable = await AIToolPickerSelection.GetPickableToolInstanceNamesAsync(services, all, cancellationToken);

        return [.. all.Where(instance => !string.IsNullOrWhiteSpace(instance.Name) && pickable.Contains(instance.Name))];
    }

    /// <summary>
    /// Gets the agents the user may pick: the user-selectable ones the access gate would offer to the caller.
    /// </summary>
    /// <param name="services">The services of the request, whose caller is the user.</param>
    /// <param name="agents">The agent profiles.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pickable agents, in their order.</returns>
    public static async Task<List<AIProfile>> GetAgentsAsync(
        IServiceProvider services,
        IEnumerable<AIProfile> agents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        var pickable = new List<AIProfile>();

        foreach (var agent in agents ?? [])
        {
            if (agent is not null &&
                agent.IsUserSelectableAgent() &&
                await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForAgentProfile(agent), cancellationToken))
            {
                pickable.Add(agent);
            }
        }

        return pickable;
    }
}
