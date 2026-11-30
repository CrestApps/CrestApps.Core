namespace CrestApps.Core.AI.Exceptions;

/// <summary>
/// Exception thrown by an <c>IRemoteFileEgressPolicy</c> when it allows none of the addresses an FTP or SFTP connection
/// would open. Derives from <see cref="InvalidOperationException"/> so callers that only catch the base type still handle
/// it, while the FTP and SFTP MCP resource handlers turn it into the read's result.
/// </summary>
public sealed class RemoteFileEgressDeniedException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RemoteFileEgressDeniedException"/> class.
    /// </summary>
    /// <param name="message">Why the connection is not allowed. It is logged, not shown to an MCP client.</param>
    public RemoteFileEgressDeniedException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RemoteFileEgressDeniedException"/> class.
    /// </summary>
    /// <param name="message">Why the connection is not allowed. It is logged, not shown to an MCP client.</param>
    /// <param name="innerException">The inner exception.</param>
    public RemoteFileEgressDeniedException(
        string message,
        Exception innerException)
        : base(message, innerException)
    {
    }
}
