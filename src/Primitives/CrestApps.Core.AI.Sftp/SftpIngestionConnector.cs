using System.ComponentModel.DataAnnotations;
using CrestApps.Core.AI.FileSources.FileTransfer;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Sftp.Models;
using CrestApps.Core.Models;
using CrestApps.Core.Security;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Sftp;

/// <summary>
/// Reads files off an SFTP server.
/// </summary>
public sealed class SftpIngestionConnector : RemoteFileIngestionConnector
{
    /// <summary>
    /// The connector's registered name, stored as the file source's source.
    /// </summary>
    public const string ConnectorName = "Sftp";

    private readonly ICredentialReader _credentialReader;

    /// <summary>
    /// Initializes a new instance of the <see cref="SftpIngestionConnector"/> class.
    /// </summary>
    /// <param name="clientFactory">The client factory.</param>
    /// <param name="credentialReader">The reader of the file source's credentials.</param>
    /// <param name="logger">The logger.</param>
    public SftpIngestionConnector(
        SftpRemoteFileClientFactory clientFactory,
        ICredentialReader credentialReader,
        ILogger<SftpIngestionConnector> logger)
        : base(clientFactory, logger)
    {
        _credentialReader = credentialReader;
    }

    /// <inheritdoc />
    public override async ValueTask ValidateAsync(IngestionSource settings, ValidationResultDetails result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(result);

        var metadata = settings.GetOrCreate<SftpConnectionMetadata>();

        if (string.IsNullOrWhiteSpace(metadata.Host))
        {
            result.Fail(new ValidationResult("A host is required.", [nameof(SftpConnectionMetadata.Host)]));
        }

        if (string.IsNullOrWhiteSpace(metadata.Username))
        {
            result.Fail(new ValidationResult("A user name is required.", [nameof(SftpConnectionMetadata.Username)]));
        }

        if (!await HasCredentialAsync(settings, nameof(metadata.Password), metadata.Password, cancellationToken) &&
            !await HasCredentialAsync(settings, nameof(metadata.PrivateKey), metadata.PrivateKey, cancellationToken))
        {
            result.Fail(new ValidationResult(
                "Either a password or a private key is required.",
                [nameof(SftpConnectionMetadata.Password)]));
        }
    }

    private ValueTask<bool> HasCredentialAsync(IngestionSource settings, string name, string storedValue, CancellationToken cancellationToken)
    {
        return _credentialReader.HasCredentialAsync(
            new CredentialContext(settings, name, storedValue, SftpResourceConstants.DataProtectionPurpose),
            cancellationToken);
    }
}
