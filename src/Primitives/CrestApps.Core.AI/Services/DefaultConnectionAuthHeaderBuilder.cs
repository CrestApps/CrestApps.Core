using System.Text;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Security;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Services;

internal sealed class DefaultConnectionAuthHeaderBuilder : IConnectionAuthHeaderBuilder
{
    private readonly ICredentialReader _credentialReader;
    private readonly IOAuth2TokenService _oauth2TokenService;
    private readonly ILogger<DefaultConnectionAuthHeaderBuilder> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultConnectionAuthHeaderBuilder"/> class.
    /// </summary>
    /// <param name="credentialReader">The reader of the connection's credentials.</param>
    /// <param name="oauth2TokenService">The oauth 2 token service.</param>
    /// <param name="logger">The logger.</param>
    public DefaultConnectionAuthHeaderBuilder(
        ICredentialReader credentialReader,
        IOAuth2TokenService oauth2TokenService,
        ILogger<DefaultConnectionAuthHeaderBuilder> logger)
    {
        _credentialReader = credentialReader;
        _oauth2TokenService = oauth2TokenService;
        _logger = logger;
    }

    /// <summary>
    /// Builds headers.
    /// </summary>
    /// <param name="metadata">The metadata.</param>
    /// <param name="dataProtectionPurpose">The data protection purpose.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public Task<Dictionary<string, string>> BuildHeadersAsync(
        IConnectionAuthMetadata metadata,
        string dataProtectionPurpose,
        CancellationToken cancellationToken = default)
    {
        return BuildHeadersAsync(null, metadata, dataProtectionPurpose, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, string>> BuildHeadersAsync(
        ExtensibleEntity owner,
        IConnectionAuthMetadata metadata,
        string dataProtectionPurpose,
        CancellationToken cancellationToken = default)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (metadata is null)
        {
            return headers;
        }

        switch (metadata.AuthenticationType)
        {
            case ClientAuthenticationType.ApiKey:
                await BuildApiKeyHeadersAsync(owner, metadata, dataProtectionPurpose, headers, cancellationToken);
                break;

            case ClientAuthenticationType.Basic:
                await BuildBasicHeadersAsync(owner, metadata, dataProtectionPurpose, headers, cancellationToken);
                break;

            case ClientAuthenticationType.OAuth2ClientCredentials:
                await BuildOAuth2ClientCredentialsHeadersAsync(owner, metadata, dataProtectionPurpose, headers, cancellationToken);
                break;

            case ClientAuthenticationType.OAuth2PrivateKeyJwt:
                await BuildOAuth2PrivateKeyJwtHeadersAsync(owner, metadata, dataProtectionPurpose, headers, cancellationToken);
                break;

            case ClientAuthenticationType.OAuth2Mtls:
                await BuildOAuth2MtlsHeadersAsync(owner, metadata, dataProtectionPurpose, headers, cancellationToken);
                break;

            case ClientAuthenticationType.CustomHeaders:
                BuildCustomHeaders(metadata, headers);
                break;
        }

        return headers;
    }

    private async Task BuildApiKeyHeadersAsync(
        ExtensibleEntity owner,
        IConnectionAuthMetadata metadata,
        string dataProtectionPurpose,
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        var apiKey = await ReadCredentialAsync(owner, nameof(metadata.ApiKey), metadata.ApiKey, dataProtectionPurpose, "Failed to unprotect API key credential.", cancellationToken);

        if (string.IsNullOrEmpty(apiKey))
        {
            return;
        }

        var headerName = string.IsNullOrWhiteSpace(metadata.ApiKeyHeaderName) ? "Authorization" : metadata.ApiKeyHeaderName;
        headers[headerName] = !string.IsNullOrWhiteSpace(metadata.ApiKeyPrefix) ? $"{metadata.ApiKeyPrefix} {apiKey}" : apiKey;
    }

    private async Task BuildBasicHeadersAsync(
        ExtensibleEntity owner,
        IConnectionAuthMetadata metadata,
        string dataProtectionPurpose,
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(metadata.BasicUsername))
        {
            return;
        }

        var password = await ReadCredentialAsync(owner, nameof(metadata.BasicPassword), metadata.BasicPassword, dataProtectionPurpose, "Failed to unprotect Basic password credential.", cancellationToken);
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{metadata.BasicUsername}:{password}"));
        headers["Authorization"] = $"Basic {credentials}";
    }

    private async Task BuildOAuth2ClientCredentialsHeadersAsync(
        ExtensibleEntity owner,
        IConnectionAuthMetadata metadata,
        string dataProtectionPurpose,
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(metadata.OAuth2TokenEndpoint) || string.IsNullOrEmpty(metadata.OAuth2ClientId))
        {
            return;
        }

        var clientSecret = await ReadCredentialAsync(owner, nameof(metadata.OAuth2ClientSecret), metadata.OAuth2ClientSecret, dataProtectionPurpose, "Failed to unprotect OAuth2 client secret.", cancellationToken);

        if (string.IsNullOrEmpty(clientSecret))
        {
            return;
        }

        try
        {
            var token = await _oauth2TokenService.AcquireTokenAsync(metadata.OAuth2TokenEndpoint, metadata.OAuth2ClientId, clientSecret, metadata.OAuth2Scopes, cancellationToken);
            headers["Authorization"] = $"Bearer {token}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to acquire OAuth2 token from '{TokenEndpoint}'.", metadata.OAuth2TokenEndpoint);
            throw;
        }
    }

    private async Task BuildOAuth2PrivateKeyJwtHeadersAsync(
        ExtensibleEntity owner,
        IConnectionAuthMetadata metadata,
        string dataProtectionPurpose,
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(metadata.OAuth2TokenEndpoint) || string.IsNullOrEmpty(metadata.OAuth2ClientId))
        {
            return;
        }

        var privateKey = await ReadCredentialAsync(owner, nameof(metadata.OAuth2PrivateKey), metadata.OAuth2PrivateKey, dataProtectionPurpose, "Failed to unprotect OAuth2 private key.", cancellationToken);

        if (string.IsNullOrEmpty(privateKey))
        {
            return;
        }

        try
        {
            var token = await _oauth2TokenService.AcquireTokenWithPrivateKeyJwtAsync(metadata.OAuth2TokenEndpoint, metadata.OAuth2ClientId, privateKey, metadata.OAuth2KeyId, metadata.OAuth2Scopes, cancellationToken);
            headers["Authorization"] = $"Bearer {token}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to acquire OAuth2 token via Private Key JWT from '{TokenEndpoint}'.", metadata.OAuth2TokenEndpoint);
            throw;
        }
    }

    private async Task BuildOAuth2MtlsHeadersAsync(
        ExtensibleEntity owner,
        IConnectionAuthMetadata metadata,
        string dataProtectionPurpose,
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(metadata.OAuth2TokenEndpoint) || string.IsNullOrEmpty(metadata.OAuth2ClientId))
        {
            return;
        }

        var certBase64 = await ReadCredentialAsync(owner, nameof(metadata.OAuth2ClientCertificate), metadata.OAuth2ClientCertificate, dataProtectionPurpose, "Failed to unprotect OAuth2 client certificate.", cancellationToken);

        if (string.IsNullOrEmpty(certBase64))
        {
            return;
        }

        var certBytes = Convert.FromBase64String(certBase64);
        var certPassword = await ReadCredentialAsync(owner, nameof(metadata.OAuth2ClientCertificatePassword), metadata.OAuth2ClientCertificatePassword, dataProtectionPurpose, "Failed to unprotect OAuth2 certificate password.", cancellationToken);

        try
        {
            var token = await _oauth2TokenService.AcquireTokenWithMtlsAsync(metadata.OAuth2TokenEndpoint, metadata.OAuth2ClientId, certBytes, certPassword, metadata.OAuth2Scopes, cancellationToken);
            headers["Authorization"] = $"Bearer {token}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to acquire OAuth2 token via mTLS from '{TokenEndpoint}'.", metadata.OAuth2TokenEndpoint);
            throw;
        }
    }

    private ValueTask<string> ReadCredentialAsync(
        ExtensibleEntity owner,
        string name,
        string storedValue,
        string dataProtectionPurpose,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        return _credentialReader.ReadOrStoredValueAsync(
            new CredentialContext(owner, name, storedValue, dataProtectionPurpose),
            _logger,
            errorMessage,
            [],
            cancellationToken);
    }

    private static void BuildCustomHeaders(IConnectionAuthMetadata metadata, Dictionary<string, string> headers)
    {
        if (metadata.AdditionalHeaders is null)
        {
            return;
        }

        foreach (var header in metadata.AdditionalHeaders)
        {
            headers[header.Key] = header.Value;
        }
    }
}
