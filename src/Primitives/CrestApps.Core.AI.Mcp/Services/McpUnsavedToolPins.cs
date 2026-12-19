using System.Collections.Concurrent;
using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// The first listing of each connection that has no stored pins, kept in memory for the life of the process so a later
/// listing is checked against it like stored pins, until an administrator accepts the connection's tools where it is
/// stored. A request never stores pins: what it writes may never be committed, and the copy it loaded may be the one a
/// document store tracks.
/// </summary>
/// <remarks>
/// It is registered as a singleton, so each service container (each tenant of a multi-tenant host) keeps its own, and its
/// entries are keyed by connection id within that container. Pins are copied when they are kept and when they are read,
/// so no caller ever holds the object that is kept.
/// </remarks>
internal sealed class McpUnsavedToolPins
{
    /// <summary>
    /// The most connections kept by default. A new connection without pins past it is offered no tools, and that is
    /// logged once.
    /// </summary>
    internal const int MaxConnections = 1024;

    private readonly ConcurrentDictionary<string, McpConnectionToolPins> _pins = new(StringComparer.Ordinal);
    private readonly int _maxConnections;
    private int _fullLogged;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpUnsavedToolPins"/> class that keeps up to
    /// <see cref="MaxConnections"/> connections.
    /// </summary>
    public McpUnsavedToolPins()
        : this(MaxConnections)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="McpUnsavedToolPins"/> class.
    /// </summary>
    /// <param name="maxConnections">The most connections kept.</param>
    internal McpUnsavedToolPins(int maxConnections)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxConnections);

        _maxConnections = maxConnections;
    }

    /// <summary>
    /// Gets the most connections kept.
    /// </summary>
    public int Capacity => _maxConnections;

    /// <summary>
    /// Gets a copy of the pins kept for a connection.
    /// </summary>
    /// <param name="connectionId">The connection's id.</param>
    /// <param name="pins">A copy of the pins, when kept.</param>
    /// <returns>Whether pins are kept for the connection.</returns>
    public bool TryGet(string connectionId, out McpConnectionToolPins pins)
    {
        if (!string.IsNullOrEmpty(connectionId) && _pins.TryGetValue(connectionId, out var kept))
        {
            pins = Copy(kept);

            return true;
        }

        pins = null;

        return false;
    }

    /// <summary>
    /// Keeps a copy of the pins of a connection, unless pins are already kept for it: the first pins kept win, so two
    /// requests that see the first listing at once check the tools against the same pins.
    /// </summary>
    /// <param name="connectionId">The connection's id.</param>
    /// <param name="pins">The pins to keep.</param>
    /// <param name="kept">
    /// A copy of the pins kept for the connection, or <see langword="null"/> when there is no room for another connection.
    /// </param>
    /// <returns>Whether <paramref name="pins"/> were kept (and no pins were kept before).</returns>
    public bool TryAdd(string connectionId, McpConnectionToolPins pins, out McpConnectionToolPins kept)
    {
        ArgumentNullException.ThrowIfNull(pins);

        if (string.IsNullOrEmpty(connectionId))
        {
            kept = null;

            return false;
        }

        if (_pins.TryGetValue(connectionId, out var existing))
        {
            kept = Copy(existing);

            return false;
        }

        // The count is read without a lock, so a few connections over the limit may be kept when many arrive at once.
        if (_pins.Count >= _maxConnections)
        {
            kept = null;

            return false;
        }

        var copy = Copy(pins);
        var winner = _pins.GetOrAdd(connectionId, copy);

        kept = Copy(winner);

        return ReferenceEquals(winner, copy);
    }

    /// <summary>
    /// Returns <see langword="true"/> the first time it is called on this instance, so that there is no room for more
    /// connections is logged once per container.
    /// </summary>
    /// <returns>Whether this is the first call.</returns>
    public bool TryMarkFullLogged()
    {
        return Interlocked.Exchange(ref _fullLogged, 1) == 0;
    }

    /// <summary>
    /// Forgets the pins of a connection, once its pins are stored or the connection is deleted.
    /// </summary>
    /// <param name="connectionId">The connection's id.</param>
    public void Remove(string connectionId)
    {
        if (!string.IsNullOrEmpty(connectionId))
        {
            _pins.TryRemove(connectionId, out _);
        }
    }

    private static McpConnectionToolPins Copy(McpConnectionToolPins pins)
    {
        Dictionary<string, string> tools = null;

        if (pins.Tools is not null)
        {
            tools = new Dictionary<string, string>(pins.Tools.Count, StringComparer.OrdinalIgnoreCase);

            foreach (var (name, hash) in pins.Tools)
            {
                tools.TryAdd(name, hash);
            }
        }

        return new McpConnectionToolPins
        {
            Tools = tools,
            AcceptedUtc = pins.AcceptedUtc,
        };
    }
}
