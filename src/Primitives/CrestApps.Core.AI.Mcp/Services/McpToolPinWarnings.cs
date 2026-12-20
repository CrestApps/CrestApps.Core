using System.Collections.Concurrent;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Remembers which pin warnings were already logged, so a connection waiting for review, or a tool that changed since it
/// was accepted, is logged once rather than on every listing. It is registered as a singleton, so each service container
/// (each tenant of a multi-tenant host) keeps its own.
/// </summary>
internal sealed class McpToolPinWarnings
{
    /// <summary>
    /// The most warnings remembered by default. Past it, nothing more is remembered and such warnings are logged every
    /// time.
    /// </summary>
    internal const int MaxEntries = 4096;

    private readonly ConcurrentDictionary<string, byte> _logged = new(StringComparer.Ordinal);
    private readonly int _maxEntries;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpToolPinWarnings"/> class that remembers up to
    /// <see cref="MaxEntries"/> warnings.
    /// </summary>
    public McpToolPinWarnings()
        : this(MaxEntries)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="McpToolPinWarnings"/> class.
    /// </summary>
    /// <param name="maxEntries">The most warnings remembered.</param>
    internal McpToolPinWarnings(int maxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntries);

        _maxEntries = maxEntries;
    }

    /// <summary>
    /// Determines whether a warning should be logged now: the first time for its key, and every time once no more keys
    /// can be remembered.
    /// </summary>
    /// <param name="key">What the warning is about.</param>
    /// <returns><see langword="true"/> to log it.</returns>
    public bool ShouldLog(string key)
    {
        if (_logged.ContainsKey(key))
        {
            return false;
        }

        return _logged.Count >= _maxEntries || _logged.TryAdd(key, 0);
    }

    /// <summary>
    /// Forgets a warning, so it is logged again the next time it applies.
    /// </summary>
    /// <param name="key">What the warning is about.</param>
    public void Forget(string key)
    {
        _logged.TryRemove(key, out _);
    }
}
