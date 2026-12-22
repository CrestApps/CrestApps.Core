using System.Collections.Concurrent;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Remembers which pin warnings were already logged, so a connection waiting for review, or a tool that changed since it
/// was accepted, is logged once rather than on every listing. It keeps one entry for each connection and one for each
/// tool, holding the last version warned about, so it grows with the number of tools, not with how often they change. It
/// is registered as a singleton, so each service container (each tenant of a multi-tenant host) keeps its own.
/// </summary>
internal sealed class McpToolPinWarnings
{
    /// <summary>
    /// The most warnings remembered by default. Past it, nothing more is remembered and such warnings are logged every
    /// time.
    /// </summary>
    internal const int MaxEntries = 4096;

    // A connection identifier never holds a line feed, so the prefix of a connection's keys is never another's.
    private const char _separator = '\n';

    private readonly ConcurrentDictionary<string, string> _logged = new(StringComparer.Ordinal);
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
    /// Gets the key of a connection's own warning (that it waits for review).
    /// </summary>
    /// <param name="connectionId">The identifier of the connection.</param>
    /// <returns>The key.</returns>
    public static string GetKey(string connectionId)
        => connectionId + _separator;

    /// <summary>
    /// Gets the key of a warning about one tool of a connection.
    /// </summary>
    /// <param name="connectionId">The identifier of the connection.</param>
    /// <param name="toolName">The name of the tool.</param>
    /// <returns>The key.</returns>
    public static string GetKey(string connectionId, string toolName)
        => connectionId + _separator + toolName;

    /// <summary>
    /// Determines whether a warning should be logged now: the first time for its key, each time its version differs from
    /// the last one logged, and every time once no more keys can be remembered.
    /// </summary>
    /// <param name="key">What the warning is about.</param>
    /// <param name="version">The version warned about, such as a tool's hash; empty when there is only one.</param>
    /// <returns><see langword="true"/> to log it.</returns>
    public bool ShouldLog(string key, string version = "")
    {
        version ??= string.Empty;

        // Of listings that see the same new version at once, only the one that records it logs it.
        while (true)
        {
            if (_logged.TryGetValue(key, out var logged))
            {
                if (string.Equals(logged, version, StringComparison.Ordinal))
                {
                    return false;
                }

                if (_logged.TryUpdate(key, version, logged))
                {
                    return true;
                }

                continue;
            }

            if (_logged.Count >= _maxEntries || _logged.TryAdd(key, version))
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Forgets a warning, so it is logged again the next time it applies.
    /// </summary>
    /// <param name="key">What the warning is about.</param>
    public void Forget(string key)
    {
        _logged.TryRemove(key, out _);
    }

    /// <summary>
    /// Forgets every warning about a connection and its tools, so each is logged again the next time it applies.
    /// </summary>
    /// <param name="connectionId">The identifier of the connection.</param>
    public void ForgetConnection(string connectionId)
    {
        var prefix = GetKey(connectionId);

        foreach (var key in _logged.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _logged.TryRemove(key, out _);
            }
        }
    }
}
