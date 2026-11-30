using System.Net;
using CrestApps.Core.AI.Exceptions;
using CrestApps.Core.AI.FileSources.FileTransfer;
using FluentFTP;

namespace CrestApps.Core.AI.Ftp;

/// <summary>
/// An FTP client that opens every socket, the control connection and each passive data connection, only to addresses
/// that were checked before connecting. FluentFTP otherwise looks the host name up again when it connects, and opens a
/// passive data connection to whatever address the server names in its <c>PASV</c> answer (or in an <c>EPSV</c> answer
/// written the <c>PASV</c> way). The host name stays the client's <c>Host</c>, so TLS checks the server's certificate
/// against the name and sends it as the server name.
/// </summary>
internal sealed class PinnedAddressFtpClient : AsyncFtpClient
{
    private IReadOnlyList<IPAddress> _addresses;
    private string _connectedAddress;

    private PinnedAddressFtpClient(
        string host,
        int port)
        : base(host, port)
    {
    }

    /// <summary>
    /// Creates a client for the host and asks the egress policy which addresses it may connect to. FluentFTP removes an
    /// <c>ftp://</c> prefix and a trailing <c>/</c> from the host, so the policy is asked about the name FluentFTP would
    /// have looked up.
    /// </summary>
    /// <param name="host">The host name the connection was configured with.</param>
    /// <param name="port">The control connection port.</param>
    /// <param name="egressPolicy">The policy that resolves and checks the server's addresses.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The client, not yet connected.</returns>
    public static async Task<PinnedAddressFtpClient> CreateAsync(
        string host,
        int port,
        IRemoteFileEgressPolicy egressPolicy,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);

        var client = new PinnedAddressFtpClient(host, port);

        try
        {
            var addresses = await egressPolicy.ResolveAsync(client.Host, port, cancellationToken);

            if (addresses is not { Count: > 0 })
            {
                throw new RemoteFileEgressDeniedException($"The egress policy allowed no address for '{client.Host}'.");
            }

            client._addresses = addresses;

            return client;
        }
        catch
        {
            client.Dispose();

            throw;
        }
    }

    /// <inheritdoc />
    protected override async Task ConnectAsync(FtpSocketStream stream, CancellationToken token)
    {
        // FluentFTP tries each address of a name in turn, so the checked addresses are tried the same way. A reconnect
        // starts again from the first one.
        for (var i = 0; ; i++)
        {
            var address = _addresses[i].ToString();

            try
            {
                await stream.ConnectAsync(address, Port, Config.InternetProtocolVersions, token);
                _connectedAddress = address;

                return;
            }
            catch (Exception) when (i < _addresses.Count - 1 && !token.IsCancellationRequested)
            {
                // The next checked address may answer.
            }
        }
    }

    /// <inheritdoc />
    protected override Task ConnectAsync(FtpSocketStream stream, string host, int port, FtpIpVersion ipVersions, CancellationToken token)
    {
        // FluentFTP calls this for a passive data connection, with the host it took from the server's answer. The port
        // is the server's to choose, but the connection stays on the address the control connection opened.
        return stream.ConnectAsync(_connectedAddress, port, ipVersions, token);
    }
}
