using System.Net;
using CrestApps.Core.AI.Exceptions;

namespace CrestApps.Core.AI.FileSources.FileTransfer;

/// <summary>
/// Decides which addresses an FTP or SFTP connection may open. The FTP and SFTP clients connect only to the addresses
/// returned here, trying them in order, and never look the host name up again, so a name that changes its answer between
/// the check and the connection cannot move the connection somewhere else. The FTP client also sends every passive data
/// connection to the address its control connection opened, whatever address the server names in its <c>PASV</c> or
/// <c>EPSV</c> answer, and an SFTP connection through a proxy asks for the proxy's addresses here too.
/// </summary>
/// <remarks>
/// The default, <see cref="DefaultRemoteFileEgressPolicy"/>, resolves the name and refuses nothing.
/// <see cref="PublicRemoteFileEgressPolicy"/> allows only public internet addresses. A host with other rules registers its
/// own policy that resolves the name, keeps the addresses it allows and throws <see cref="RemoteFileEgressDeniedException"/>
/// when none are left. The policy is asked about the control port only; an FTP server still chooses the port of each data
/// connection on the same address.
/// </remarks>
public interface IRemoteFileEgressPolicy
{
    /// <summary>
    /// Resolves the host stored with a connection and returns the addresses the connection may open.
    /// </summary>
    /// <param name="host">The host name or address stored with the connection.</param>
    /// <param name="port">The port the connection opens on that host.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The allowed addresses, in the order to try them. The policy throws <see cref="RemoteFileEgressDeniedException"/>
    /// instead when it allows none.
    /// </returns>
    Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, int port, CancellationToken cancellationToken = default);
}
