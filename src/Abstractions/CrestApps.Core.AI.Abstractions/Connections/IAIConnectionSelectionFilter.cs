namespace CrestApps.Core.AI.Connections;

/// <summary>
/// Narrows the connections a chat interaction selects to the ones it may use. The ids are filtered when the user saves
/// the interaction's settings and again each time a completion context is built for it, so an id the client made up,
/// or one of a connection deleted since, never reaches the tools.
/// </summary>
/// <remarks>
/// The MCP and A2A client features each register a filter that keeps the ids of connections that exist. A host adds
/// its own to restrict them further, for example by the current user through <c>IUserAccessor</c>. Every filter whose
/// <see cref="ConnectionType"/> matches runs, one after the other. When no filter handles a kind of connection, for
/// example because its feature is off, no id of that kind is kept.
/// </remarks>
public interface IAIConnectionSelectionFilter
{
    /// <summary>
    /// Gets the kind of connection this filter handles, one of <see cref="AIConnectionSelectionTypes"/>.
    /// </summary>
    string ConnectionType { get; }

    /// <summary>
    /// Returns the ids of <paramref name="connectionIds"/> that may be used.
    /// </summary>
    /// <param name="connectionIds">The selected ids: distinct, none empty.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ids to keep, a subset of <paramref name="connectionIds"/>.</returns>
    ValueTask<IReadOnlyCollection<string>> FilterAsync(
        IReadOnlyCollection<string> connectionIds,
        CancellationToken cancellationToken = default);
}
