using System.Net;
using System.Net.Sockets;
using CrestApps.Core.AI.Exceptions;
using CrestApps.Core.AI.FileSources.FileTransfer;
using CrestApps.Core.AI.Sftp.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace CrestApps.Core.AI.Sftp;

/// <summary>
/// Opens SFTP connections from their stored settings. SSH.NET is given an address the
/// <see cref="IRemoteFileEgressPolicy"/> returned rather than the host name, so it cannot look the name up again; the host
/// key fingerprint still identifies the server. When the connection names a proxy, SSH.NET connects to the proxy's checked
/// address and asks the proxy for the server's checked address.
/// </summary>
internal static class SftpConnector
{
    /// <summary>
    /// The message used when a connection names a proxy type without the proxy's host or a valid proxy port.
    /// </summary>
    public const string MissingProxyHostOrPortMessage = "This SFTP connection names a proxy type but not the proxy's host and a port from 1 to 65535. Set both, or set the proxy type to None.";

    /// <summary>
    /// The message used when a connection's proxy type is not one SSH.NET supports.
    /// </summary>
    public const string UnknownProxyTypeMessage = "This SFTP connection's proxy type is not None, Socks4, Socks5 or Http. Set one of those.";

    /// <summary>
    /// The message used when a SOCKS4 proxy would have to be asked for a server that has no allowed IPv4 address.
    /// </summary>
    public const string Socks4NeedsIPv4Message = "A SOCKS4 proxy can only reach an IPv4 address, and the egress policy allowed none for this SFTP server. Use a Socks5 or Http proxy.";

    /// <summary>
    /// Resolves the server, and the proxy when one is set, through the egress policy and builds a connection info for each
    /// way to reach the server, in the order to try them: each proxy address in turn, and through it each server address.
    /// </summary>
    /// <param name="metadata">The stored connection settings.</param>
    /// <param name="host">The server's host name.</param>
    /// <param name="proxyPassword">The proxy password, already unprotected.</param>
    /// <param name="authenticationMethods">The ways to authenticate with the server.</param>
    /// <param name="egressPolicy">The policy that resolves and checks each address.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The connection infos, before any timeouts are set.</returns>
    public static async Task<IReadOnlyList<ConnectionInfo>> CreateConnectionInfosAsync(
        SftpConnectionMetadata metadata,
        string host,
        string proxyPassword,
        AuthenticationMethod[] authenticationMethods,
        IRemoteFileEgressPolicy egressPolicy,
        CancellationToken cancellationToken)
    {
        var proxyViolation = GetProxyViolation(metadata);

        if (proxyViolation is not null)
        {
            throw new InvalidOperationException(proxyViolation);
        }

        var port = metadata.Port ?? 22;
        var proxyType = ParseProxyType(metadata.ProxyType).Value;

        if (proxyType == ProxyTypes.None)
        {
            var addresses = await ResolveAsync(egressPolicy, host, port, cancellationToken);

            return addresses
                .Select(address => new ConnectionInfo(address.ToString(), port, metadata.Username, authenticationMethods))
                .ToArray();
        }

        // The proxy is where the socket goes, and the server is where the proxy goes, so both are checked.
        var proxyAddresses = await ResolveAsync(egressPolicy, metadata.ProxyHost, metadata.ProxyPort.Value, cancellationToken);
        var serverAddresses = await ResolveAsync(egressPolicy, host, port, cancellationToken);

        if (proxyType == ProxyTypes.Socks4)
        {
            serverAddresses = serverAddresses
                .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
                .ToArray();

            if (serverAddresses.Count == 0)
            {
                throw new InvalidOperationException(Socks4NeedsIPv4Message);
            }
        }

        var connectionInfos = new List<ConnectionInfo>();

        foreach (var proxyAddress in proxyAddresses)
        {
            foreach (var serverAddress in serverAddresses)
            {
                // SSH.NET asks an HTTP proxy for "CONNECT host:port", where an IPv6 address has to be in brackets.
                var serverHost = proxyType == ProxyTypes.Http && serverAddress.AddressFamily == AddressFamily.InterNetworkV6
                    ? $"[{serverAddress}]"
                    : serverAddress.ToString();

                connectionInfos.Add(new ConnectionInfo(
                    serverHost,
                    port,
                    metadata.Username,
                    proxyType,
                    proxyAddress.ToString(),
                    metadata.ProxyPort.Value,
                    metadata.ProxyUsername,
                    proxyPassword,
                    authenticationMethods));
            }
        }

        return connectionInfos;
    }

    /// <summary>
    /// Connects through the first connection info that answers. The next one is only tried when the server or the proxy
    /// could not be reached; an authentication or host key failure is not retried.
    /// </summary>
    /// <param name="connectionInfos">The connection infos, in the order to try them.</param>
    /// <param name="hostKeyFingerprint">The stored host key fingerprints the server's key must match.</param>
    /// <returns>The connected client.</returns>
    public static SftpClient Connect(IReadOnlyList<ConnectionInfo> connectionInfos, string hostKeyFingerprint)
    {
        for (var i = 0; ; i++)
        {
            var client = new SftpClient(connectionInfos[i]);

            try
            {
                SftpHostKeys.Require(client, hostKeyFingerprint);
                client.Connect();

                return client;
            }
            catch (Exception exception) when (i < connectionInfos.Count - 1 && exception is SocketException or SshOperationTimeoutException or ProxyException)
            {
                // This address did not answer; the next checked one may.
                client.Dispose();
            }
            catch
            {
                // A refused connection still leaves a client holding a socket. A background job that retries every few
                // minutes would otherwise leak one on every attempt, for as long as the credentials stay wrong.
                client.Dispose();

                throw;
            }
        }
    }

    /// <summary>
    /// Gets why the connection's proxy settings cannot be used: the proxy type is not a known one, or a proxy type is named
    /// without the proxy's host or with a proxy port outside 1 to 65535.
    /// </summary>
    /// <param name="metadata">The stored connection settings.</param>
    /// <returns>The reason, or <see langword="null"/> when the connection uses no proxy or names one completely.</returns>
    public static string GetProxyViolation(SftpConnectionMetadata metadata)
    {
        var proxyType = ParseProxyType(metadata.ProxyType);

        if (proxyType is null)
        {
            return UnknownProxyTypeMessage;
        }

        if (proxyType == ProxyTypes.None)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(metadata.ProxyHost) || metadata.ProxyPort is not (> IPEndPoint.MinPort and <= IPEndPoint.MaxPort)
            ? MissingProxyHostOrPortMessage
            : null;
    }

    /// <summary>
    /// Asks the egress policy for the addresses a host may be reached at.
    /// </summary>
    /// <param name="egressPolicy">The policy that resolves and checks the host.</param>
    /// <param name="host">The host name or address.</param>
    /// <param name="port">The port the connection opens on that host.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The allowed addresses, in the order to try them.</returns>
    private static async Task<IReadOnlyList<IPAddress>> ResolveAsync(IRemoteFileEgressPolicy egressPolicy, string host, int port, CancellationToken cancellationToken)
    {
        var addresses = await egressPolicy.ResolveAsync(host, port, cancellationToken);

        if (addresses is not { Count: > 0 })
        {
            throw new RemoteFileEgressDeniedException($"The egress policy allowed no address for '{host}'.");
        }

        return addresses;
    }

    /// <summary>
    /// Parses a stored proxy type, ignoring case.
    /// </summary>
    /// <param name="proxyType">The stored proxy type.</param>
    /// <returns>
    /// The proxy type, <see cref="ProxyTypes.None"/> when none is set, or <see langword="null"/> when the value is not a known
    /// type.
    /// </returns>
    private static ProxyTypes? ParseProxyType(string proxyType)
    {
        if (string.IsNullOrWhiteSpace(proxyType))
        {
            return ProxyTypes.None;
        }

        return Enum.TryParse<ProxyTypes>(proxyType, true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;
    }
}
