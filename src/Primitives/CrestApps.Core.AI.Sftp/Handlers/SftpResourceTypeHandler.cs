using System.Text;
using CrestApps.Core.AI.FileSources.FileTransfer;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Sftp.Models;
using CrestApps.Core.Security;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using Renci.SshNet;

namespace CrestApps.Core.AI.Sftp.Handlers;

/// <summary>
/// Reads one file from an SFTP server for an MCP resource. The download goes through
/// <see cref="RemoteFileResourceHandlerBase{TMetadata}"/>, which caps how much of the file is buffered
/// (<see cref="SftpConnectionMetadata.MaxResourceBytes"/>, 5 MB by default), and the connection is only opened against a
/// server whose host key matches <see cref="SftpConnectionMetadata.HostKeyFingerprint"/>.
/// </summary>
public sealed class SftpResourceTypeHandler : RemoteFileResourceHandlerBase<SftpConnectionMetadata>
{
    private readonly ICredentialReader _credentialReader;
    private readonly IRemoteFileEgressPolicy _egressPolicy;
    private readonly ILogger<SftpResourceTypeHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SftpResourceTypeHandler"/> class.
    /// </summary>
    /// <param name="credentialReader">The reader of the resource's credentials.</param>
    /// <param name="egressPolicy">The policy that resolves and checks the server's address, and the proxy's.</param>
    /// <param name="logger">The logger.</param>
    public SftpResourceTypeHandler(
        ICredentialReader credentialReader,
        IRemoteFileEgressPolicy egressPolicy,
        ILogger<SftpResourceTypeHandler> logger)
        : base(SftpResourceConstants.Type, logger)
    {
        _credentialReader = credentialReader;
        _egressPolicy = egressPolicy;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override string TransportName => "SFTP";

    /// <inheritdoc />
    protected override string GetRootPath(SftpConnectionMetadata metadata)
    {
        return metadata?.RootPath;
    }

    /// <inheritdoc />
    protected override long? GetMaxResourceBytes(SftpConnectionMetadata metadata)
    {
        return metadata.MaxResourceBytes;
    }

    /// <inheritdoc />
    protected override bool TryGetHost(SftpConnectionMetadata metadata, out string host)
    {
        host = metadata?.Host;

        return !string.IsNullOrEmpty(host);
    }

    /// <inheritdoc />
    protected override async ValueTask<string> ValidateAsync(McpResource resource, SftpConnectionMetadata metadata, CancellationToken cancellationToken)
    {
        // Fail closed: without a fingerprint to check, SSH.NET would trust whatever key the server presents, and the
        // credentials would go to anyone who intercepts the connection.
        if (!SftpHostKeys.IsConfigured(metadata.HostKeyFingerprint))
        {
            return SftpHostKeys.MissingFingerprintMessage;
        }

        if (!await _credentialReader.HasCredentialAsync(CreateContext(resource, nameof(metadata.Password), metadata.Password), cancellationToken) &&
            !await _credentialReader.HasCredentialAsync(CreateContext(resource, nameof(metadata.PrivateKey), metadata.PrivateKey), cancellationToken))
        {
            return "No authentication method provided. Please provide a password or private key.";
        }

        return SftpConnector.GetProxyViolation(metadata);
    }

    /// <inheritdoc />
    protected override async Task DownloadAsync(McpResource resource, SftpConnectionMetadata metadata, string host, string remotePath, Stream destination, CancellationToken cancellationToken)
    {
        var username = metadata.Username;

        var password = await ReadCredentialAsync(resource, nameof(metadata.Password), metadata.Password, "password", host, cancellationToken);
        var privateKey = await ReadCredentialAsync(resource, nameof(metadata.PrivateKey), metadata.PrivateKey, "private key", host, cancellationToken);
        var passphrase = await ReadCredentialAsync(resource, nameof(metadata.Passphrase), metadata.Passphrase, "passphrase", host, cancellationToken);
        var proxyPassword = await ReadCredentialAsync(resource, nameof(metadata.ProxyPassword), metadata.ProxyPassword, "proxy password", host, cancellationToken);

        var authMethods = new List<AuthenticationMethod>();

        if (!string.IsNullOrEmpty(privateKey))
        {
            using var keyStream = new MemoryStream(Encoding.UTF8.GetBytes(privateKey));
            var privateKeyFile = string.IsNullOrEmpty(passphrase)
                ? new PrivateKeyFile(keyStream)
                : new PrivateKeyFile(keyStream, passphrase);
            authMethods.Add(new PrivateKeyAuthenticationMethod(username, privateKeyFile));
        }

        if (!string.IsNullOrEmpty(password))
        {
            authMethods.Add(new PasswordAuthenticationMethod(username, password));
        }

        if (authMethods.Count == 0)
        {
            // There is a credential, or the check above would have answered. The client reads this message.
            throw new McpException("The password or private key of this SFTP resource can't be read. The server's log has the reason.");
        }

        var connectionInfos = await SftpConnector.CreateConnectionInfosAsync(metadata, host, proxyPassword, authMethods.ToArray(), _egressPolicy, cancellationToken);

        foreach (var connectionInfo in connectionInfos)
        {
            if (metadata.ConnectionTimeout is > 0)
            {
                connectionInfo.Timeout = TimeSpan.FromSeconds(metadata.ConnectionTimeout.Value);
            }

            if (metadata.KeepAliveInterval is > 0)
            {
                connectionInfo.ChannelCloseTimeout = TimeSpan.FromSeconds(metadata.KeepAliveInterval.Value);
            }
        }

        using var client = await Task.Run(() => SftpConnector.Connect(connectionInfos, metadata.HostKeyFingerprint), cancellationToken);

        if (metadata.KeepAliveInterval is > 0)
        {
            client.KeepAliveInterval = TimeSpan.FromSeconds(metadata.KeepAliveInterval.Value);
        }

        try
        {
            client.DownloadFile(remotePath, destination);
        }
        finally
        {
            client.Disconnect();
        }
    }

    private ValueTask<string> ReadCredentialAsync(
        McpResource resource,
        string name,
        string storedValue,
        string fieldName,
        string host,
        CancellationToken cancellationToken)
    {
        return _credentialReader.ReadOrStoredValueAsync(
            CreateContext(resource, name, storedValue),
            _logger,
            "Failed to unprotect SFTP {FieldName} for host {Host}",
            [fieldName, host],
            cancellationToken);
    }

    private static CredentialContext CreateContext(McpResource resource, string name, string storedValue)
        => new(resource, name, storedValue, SftpResourceConstants.DataProtectionPurpose);
}
