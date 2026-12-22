namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Compares the addresses of remote MCP servers. What was entered or accepted for a server, such as a credential or its
/// tools, holds for that server only.
/// </summary>
public static class McpServerAddress
{
    /// <summary>
    /// Determines whether two addresses are the same server: the same scheme, host and port.
    /// </summary>
    /// <param name="current">The current address. When it is <see langword="null"/> there is no server to leave yet, so any address counts as the same.</param>
    /// <param name="next">The other address.</param>
    /// <returns><see langword="true"/> when both are the same server.</returns>
    public static bool IsSameServer(Uri current, Uri next)
    {
        if (current is null || current == next)
        {
            return true;
        }

        return next is not null &&
            current.IsAbsoluteUri &&
            next.IsAbsoluteUri &&
            string.Equals(current.Scheme, next.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.IdnHost, next.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            current.Port == next.Port;
    }

    /// <summary>
    /// Determines whether two addresses are the same server: the same scheme, host and port.
    /// </summary>
    /// <param name="current">The current address. When it is blank there is no server to leave yet, so any address counts as the same.</param>
    /// <param name="next">The other address.</param>
    /// <returns><see langword="true"/> when both are the same server.</returns>
    public static bool IsSameServer(string current, string next)
    {
        if (string.IsNullOrWhiteSpace(current) || string.Equals(current.Trim(), next?.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        return Uri.TryCreate(current.Trim(), UriKind.Absolute, out var currentAddress) &&
            Uri.TryCreate(next?.Trim(), UriKind.Absolute, out var nextAddress) &&
            IsSameServer(currentAddress, nextAddress);
    }
}
