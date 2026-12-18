using System.Net;
using CrestApps.Core.AI.FileSources.FileTransfer;
using CrestApps.Core.AI.Ftp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Security;
using FluentFTP;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Ftp;

/// <summary>
/// Opens FTP connections from a file source's stored settings.
/// </summary>
public sealed class FtpRemoteFileClientFactory : IRemoteFileClientFactory
{
    private readonly ICredentialReader _credentialReader;
    private readonly IOptions<FtpOptions> _options;
    private readonly IRemoteFileEgressPolicy _egressPolicy;
    private readonly ILogger<FtpRemoteFileClientFactory> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FtpRemoteFileClientFactory"/> class.
    /// </summary>
    /// <param name="credentialReader">The reader of the file source's password.</param>
    /// <param name="options">The host-level FTP options.</param>
    /// <param name="egressPolicy">The policy that resolves and checks the server's address.</param>
    /// <param name="logger">The logger.</param>
    public FtpRemoteFileClientFactory(
        ICredentialReader credentialReader,
        IOptions<FtpOptions> options,
        IRemoteFileEgressPolicy egressPolicy,
        ILogger<FtpRemoteFileClientFactory> logger)
    {
        _credentialReader = credentialReader;
        _options = options;
        _egressPolicy = egressPolicy;
        _logger = logger;
    }

    /// <inheritdoc />
    public string ConnectorName => FtpIngestionConnector.ConnectorName;

    /// <inheritdoc />
    public async Task<IRemoteFileClient> CreateAsync(IngestionSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var metadata = source.GetOrCreate<FtpConnectionMetadata>();

        // The certificate and encryption settings are stored data that whoever edits the file source controls, so they are only
        // honored when the host allowed them. Refusing is better than going on anyway: the failure then says why.
        var violation = _options.Value.GetPolicyViolation(metadata);

        if (violation is not null)
        {
            throw new InvalidOperationException(violation);
        }

        var password = string.IsNullOrEmpty(metadata.Username)
            ? null
            : await ReadPasswordAsync(source, metadata.Password, cancellationToken);

        var client = await PinnedAddressFtpClient.CreateAsync(metadata.Host, metadata.Port ?? 21, _egressPolicy, cancellationToken);

        if (!string.IsNullOrEmpty(metadata.Username))
        {
            client.Credentials = new NetworkCredential
            {
                UserName = metadata.Username,
                Password = password,
            };
        }

        if (Enum.TryParse<FtpEncryptionMode>(metadata.EncryptionMode, true, out var encryptionMode))
        {
            client.Config.EncryptionMode = encryptionMode;
        }

        if (Enum.TryParse<FtpDataConnectionType>(metadata.DataConnectionType, true, out var dataConnectionType))
        {
            client.Config.DataConnectionType = dataConnectionType;
        }

        if (metadata.ValidateAnyCertificate)
        {
            _logger.LogWarning("File source '{FileSourceId}' accepts any FTP certificate. This disables TLS validation.", source.ItemId);
            client.ValidateCertificate += (_, args) => args.Accept = true;
        }

        if (metadata.ConnectTimeout is > 0)
        {
            client.Config.ConnectTimeout = metadata.ConnectTimeout.Value * 1000;
        }

        if (metadata.ReadTimeout is > 0)
        {
            client.Config.ReadTimeout = metadata.ReadTimeout.Value * 1000;
        }

        try
        {
            await client.Connect(cancellationToken);
        }
        catch
        {
            // A refused connection still leaves a client holding a socket. A background job that retries
            // every few minutes would otherwise leak one on every attempt, for as long as the credentials
            // stay wrong.
            client.Dispose();

            throw;
        }

        return new FtpRemoteFileClient(client, metadata.MaxFileBytes is > 0 ? metadata.MaxFileBytes.Value : RemoteFileLimits.DefaultMaxFileBytes);
    }

    private async ValueTask<string> ReadPasswordAsync(IngestionSource source, string storedValue, CancellationToken cancellationToken)
    {
        try
        {
            return await _credentialReader.ReadAsync(
                new CredentialContext(source, nameof(FtpConnectionMetadata.Password), storedValue, FtpResourceConstants.DataProtectionPurpose),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to decrypt the FTP password for file source '{FileSourceId}'.", source.ItemId);

            return null;
        }
    }
}
