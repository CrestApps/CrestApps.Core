using System.Collections.Concurrent;
using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// The pins of the first listing of connections that have no stored pins and could not be saved (their catalog source is
/// read-only, for example), kept for the life of the process so a later listing is checked against them like stored pins.
/// Registered as a singleton, so each tenant of a multi-tenant host keeps its own.
/// </summary>
internal sealed class McpUnsavedToolPins
{
    /// <summary>
    /// The most connections kept. A connection past it is offered its tools as listed, and that is logged.
    /// </summary>
    internal const int MaxConnections = 1024;

    // Used when the service provider does not have the singleton (a host that builds the pin service itself).
    internal static readonly McpUnsavedToolPins Shared = new();

    private static int _fullLogged;

    private readonly ConcurrentDictionary<string, McpConnectionToolPins> _pins = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the pins kept for a connection.
    /// </summary>
    /// <param name="connectionId">The connection's id.</param>
    /// <param name="pins">The pins, when kept.</param>
    /// <returns>Whether pins are kept for the connection.</returns>
    public bool TryGet(string connectionId, out McpConnectionToolPins pins)
    {
        if (string.IsNullOrEmpty(connectionId))
        {
            pins = null;

            return false;
        }

        return _pins.TryGetValue(connectionId, out pins);
    }

    /// <summary>
    /// Keeps the pins of a connection, unless pins are already kept for it: the first pins kept win, so two requests that
    /// pin the first listing at once check the tools against the same pins.
    /// </summary>
    /// <param name="connectionId">The connection's id.</param>
    /// <param name="pins">The pins to keep.</param>
    /// <param name="kept">The pins kept for the connection, or <see langword="null"/> when there is no room.</param>
    /// <returns>Whether <paramref name="pins"/> were added (and not kept before).</returns>
    public bool TryAdd(string connectionId, McpConnectionToolPins pins, out McpConnectionToolPins kept)
    {
        if (string.IsNullOrEmpty(connectionId))
        {
            kept = null;

            return false;
        }

        if (_pins.TryGetValue(connectionId, out kept))
        {
            return false;
        }

        // The count is read without a lock, so a few connections over the limit may be kept when many arrive at once.
        if (_pins.Count >= MaxConnections)
        {
            kept = null;

            return false;
        }

        kept = _pins.GetOrAdd(connectionId, pins);

        return ReferenceEquals(kept, pins);
    }

    /// <summary>
    /// Returns <see langword="true"/> the first time it is called in the process, so that there is no room for more
    /// connections is logged once.
    /// </summary>
    /// <returns>Whether this is the first call.</returns>
    public static bool TryMarkFullLogged()
    {
        return Interlocked.Exchange(ref _fullLogged, 1) == 0;
    }

    /// <summary>
    /// Forgets the pins of a connection, once its pins were stored.
    /// </summary>
    /// <param name="connectionId">The connection's id.</param>
    public void Remove(string connectionId)
    {
        if (!string.IsNullOrEmpty(connectionId))
        {
            _pins.TryRemove(connectionId, out _);
        }
    }
}
