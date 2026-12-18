using System.Text;
using CrestApps.Core.AI.FileSources.FileTransfer;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Sftp.Models;
using CrestApps.Core.Security;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace CrestApps.Core.AI.Sftp;

/// <summary>
/// Opens SFTP connections from a file source's stored settings.
/// </summary>
public sealed class SftpRemoteFileClientFactory : IRemoteFileClientFactory
{
    private readonly ICredentialReader _credentialReader;
    private readonly IRemoteFileEgressPolicy _egressPolicy;
    private readonly ILogger<SftpRemoteFileClientFactory> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SftpRemoteFileClientFactory"/> class.
    /// </summary>
    /// <param name="credentialReader">The reader of the file source's credentials.</param>
    /// <param name="egressPolicy">The policy that resolves and checks the server's address, and the proxy's.</param>
    /// <param name="logger">The logger.</param>
    public SftpRemoteFileClientFactory(
        ICredentialReader credentialReader,
        IRemoteFileEgressPolicy egressPolicy,
        ILogger<SftpRemoteFileClientFactory> logger)
    {
        _credentialReader = credentialReader;
        _egressPolicy = egressPolicy;
        _logger = logger;
    }

    /// <inheritdoc />
    public string ConnectorName => SftpIngestionConnector.ConnectorName;

    /// <inheritdoc />
    public async Task<IRemoteFileClient> CreateAsync(IngestionSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var metadata = source.GetOrCreate<SftpConnectionMetadata>();

        // Fail closed: without a fingerprint to check, SSH.NET would trust whatever key the server presents, and the
        // credentials below would go to anyone who intercepts the connection.
        if (!SftpHostKeys.IsConfigured(metadata.HostKeyFingerprint))
        {
            throw new InvalidOperationException(SftpHostKeys.MissingFingerprintMessage);
        }

        var password = await ReadCredentialAsync(source, nameof(metadata.Password), metadata.Password, cancellationToken);
        var privateKey = await ReadCredentialAsync(source, nameof(metadata.PrivateKey), metadata.PrivateKey, cancellationToken);

        AuthenticationMethod authenticationMethod;

        if (!string.IsNullOrEmpty(privateKey))
        {
            var passphrase = await ReadCredentialAsync(source, nameof(metadata.Passphrase), metadata.Passphrase, cancellationToken);

            using var keyStream = new MemoryStream(Encoding.UTF8.GetBytes(privateKey));

            var keyFile = string.IsNullOrEmpty(passphrase)
                ? new PrivateKeyFile(keyStream)
                : new PrivateKeyFile(keyStream, passphrase);

            authenticationMethod = new PrivateKeyAuthenticationMethod(metadata.Username, keyFile);
        }
        else
        {
            authenticationMethod = new PasswordAuthenticationMethod(metadata.Username, password ?? string.Empty);
        }

        var connectionInfos = await SftpConnector.CreateConnectionInfosAsync(
            metadata,
            metadata.Host,
            await ReadCredentialAsync(source, nameof(metadata.ProxyPassword), metadata.ProxyPassword, cancellationToken),
            [authenticationMethod],
            _egressPolicy,
            cancellationToken);

        if (metadata.ConnectionTimeout is > 0)
        {
            foreach (var connectionInfo in connectionInfos)
            {
                connectionInfo.Timeout = TimeSpan.FromSeconds(metadata.ConnectionTimeout.Value);
            }
        }

        var client = SftpConnector.Connect(connectionInfos, metadata.HostKeyFingerprint);

        return new SftpRemoteFileClient(client, metadata.MaxFileBytes is > 0 ? metadata.MaxFileBytes.Value : RemoteFileLimits.DefaultMaxFileBytes);
    }

    private async ValueTask<string> ReadCredentialAsync(IngestionSource source, string name, string storedValue, CancellationToken cancellationToken)
    {
        try
        {
            return await _credentialReader.ReadAsync(
                new CredentialContext(source, name, storedValue, SftpResourceConstants.DataProtectionPurpose),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to decrypt an SFTP secret for file source '{FileSourceId}'.", source.ItemId);

            return null;
        }
    }
}
