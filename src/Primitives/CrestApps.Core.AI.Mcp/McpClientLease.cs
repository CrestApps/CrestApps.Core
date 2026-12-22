using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Closes the MCP client of one piece of work when the work is finished, whether it succeeded, failed or was stopped: its
/// HTTP session ends, or its local process exits. Closing never throws, so it does not replace the result of the work.
/// </summary>
internal sealed class McpClientLease : IAsyncDisposable
{
    /// <summary>
    /// The longest the work waits for its client to close. A server that does not answer the goodbye, or a process that
    /// does not exit by itself, is closed in the background instead of holding back the result.
    /// </summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(2);

    private readonly McpClient _client;
    private readonly string _connectionId;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpClientLease"/> class.
    /// </summary>
    /// <param name="client">The client to close.</param>
    /// <param name="connectionId">The identifier of the connection the client belongs to.</param>
    /// <param name="logger">The logger.</param>
    public McpClientLease(
        McpClient client,
        string connectionId,
        ILogger logger)
    {
        _client = client;
        _connectionId = connectionId;
        _logger = logger;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            await CloseAsync().WaitAsync(MaxWait);
        }
        catch (TimeoutException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("The client of MCP connection '{ConnectionId}' is still closing. It goes on in the background.", _connectionId);
            }
        }
    }

    private async Task CloseAsync()
    {
        try
        {
            await _client.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to close the client of MCP connection '{ConnectionId}'.", _connectionId);
        }
    }
}
