using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Default implementation of <see cref="IOAuth2TokenService"/> that acquires OAuth 2.0 tokens
/// using client credentials, private key JWT, or mTLS client authentication.
/// </summary>
public sealed class DefaultOAuth2TokenService : IOAuth2TokenService
{
    /// <summary>
    /// The name of the <see cref="HttpClient"/> that sends the client credentials and private key JWT token requests.
    /// A host can configure this client, for example to check the destination address at connect time.
    /// </summary>
    public const string HttpClientName = nameof(DefaultOAuth2TokenService);

    private const int ExpirationBufferSeconds = 60;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOAuth2MtlsHandlerFactory _mtlsHandlerFactory;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DefaultOAuth2TokenService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultOAuth2TokenService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The http client factory.</param>
    /// <param name="mtlsHandlerFactory">The factory that creates the handler for mutual TLS token requests.</param>
    /// <param name="cache">The cache.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    public DefaultOAuth2TokenService(
        IHttpClientFactory httpClientFactory,
        IOAuth2MtlsHandlerFactory mtlsHandlerFactory,
        IMemoryCache cache,
        TimeProvider timeProvider,
        ILogger<DefaultOAuth2TokenService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _mtlsHandlerFactory = mtlsHandlerFactory;
        _cache = cache;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Acquires token.
    /// </summary>
    /// <param name="tokenEndpoint">The token endpoint.</param>
    /// <param name="clientId">The client id.</param>
    /// <param name="clientSecret">The client secret.</param>
    /// <param name="scopes">The scopes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<string> AcquireTokenAsync(string tokenEndpoint, string clientId, string clientSecret, string scopes = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tokenEndpoint);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentException.ThrowIfNullOrEmpty(clientSecret);

        var cacheKey = GetCacheKey("cc", tokenEndpoint, clientId, scopes, Encoding.UTF8.GetBytes(clientSecret));
        if (_cache.TryGetValue(cacheKey, out string cachedToken))
        {
            return cachedToken;
        }

        var parameters = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
        };
        if (!string.IsNullOrWhiteSpace(scopes))
        {
            parameters["scope"] = scopes;
        }

        using var httpClient = _httpClientFactory.CreateClient(HttpClientName);

        return await SendTokenRequestAsync(httpClient, tokenEndpoint, parameters, cacheKey, cancellationToken);
    }

    /// <summary>
    /// Acquires token with private key jwt.
    /// </summary>
    /// <param name="tokenEndpoint">The token endpoint.</param>
    /// <param name="clientId">The client id.</param>
    /// <param name="privateKeyPem">The private key pem.</param>
    /// <param name="keyId">The key id.</param>
    /// <param name="scopes">The scopes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<string> AcquireTokenWithPrivateKeyJwtAsync(string tokenEndpoint, string clientId, string privateKeyPem, string keyId = null, string scopes = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tokenEndpoint);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentException.ThrowIfNullOrEmpty(privateKeyPem);

        var cacheKey = GetCacheKey("pkjwt", tokenEndpoint, clientId, scopes, Encoding.UTF8.GetBytes(privateKeyPem), keyId);
        if (_cache.TryGetValue(cacheKey, out string cachedToken))
        {
            return cachedToken;
        }

        var assertion = CreateClientAssertion(tokenEndpoint, clientId, privateKeyPem, keyId);
        var parameters = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = assertion,
        };
        if (!string.IsNullOrWhiteSpace(scopes))
        {
            parameters["scope"] = scopes;
        }

        using var httpClient = _httpClientFactory.CreateClient(HttpClientName);

        return await SendTokenRequestAsync(httpClient, tokenEndpoint, parameters, cacheKey, cancellationToken);
    }

    /// <summary>
    /// Acquires token with mtls.
    /// </summary>
    /// <param name="tokenEndpoint">The token endpoint.</param>
    /// <param name="clientId">The client id.</param>
    /// <param name="clientCertificateBytes">The client certificate bytes.</param>
    /// <param name="certificatePassword">The certificate password.</param>
    /// <param name="scopes">The scopes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<string> AcquireTokenWithMtlsAsync(string tokenEndpoint, string clientId, byte[] clientCertificateBytes, string certificatePassword = null, string scopes = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tokenEndpoint);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentNullException.ThrowIfNull(clientCertificateBytes);

        var cacheKey = GetCacheKey("mtls", tokenEndpoint, clientId, scopes, clientCertificateBytes, certificatePassword);
        if (_cache.TryGetValue(cacheKey, out string cachedToken))
        {
            return cachedToken;
        }

        var parameters = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
        };
        if (!string.IsNullOrWhiteSpace(scopes))
        {
            parameters["scope"] = scopes;
        }

        var certificate = string.IsNullOrEmpty(certificatePassword) ? X509CertificateLoader.LoadPkcs12(clientCertificateBytes, null) : X509CertificateLoader.LoadPkcs12(clientCertificateBytes, certificatePassword);
        using (certificate)
        {
            using var httpClient = new HttpClient(_mtlsHandlerFactory.CreateHandler(certificate));

            return await SendTokenRequestAsync(httpClient, tokenEndpoint, parameters, cacheKey, cancellationToken);
        }
    }

    private async Task<string> SendTokenRequestAsync(HttpClient httpClient, string tokenEndpoint, Dictionary<string, string> parameters, string cacheKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(parameters),
        };
        using var response = await httpClient.SendAsync(request, cancellationToken);

        if ((int)response.StatusCode is >= 300 and <= 399)
        {
            _logger.LogError("OAuth2 token endpoint '{TokenEndpoint}' answered with status {StatusCode} and redirected to '{Location}'. Redirects are not followed because the token request carries the client credential. Configure the final address as the token endpoint.", tokenEndpoint, (int)response.StatusCode, response.Headers.Location);

            throw new HttpRequestException($"OAuth2 token request was redirected with status {(int)response.StatusCode}. Redirects are not followed because the request carries the client credential. Configure the final address as the token endpoint.", null, response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("OAuth2 token request to '{TokenEndpoint}' failed with status {StatusCode}: {ErrorBody}", tokenEndpoint, response.StatusCode, errorBody);
            throw new HttpRequestException($"OAuth2 token request failed with status {response.StatusCode}.");
        }

        var tokenResponse = await response.Content.ReadFromJsonAsync<OAuth2TokenResponse>(cancellationToken);
        if (string.IsNullOrEmpty(tokenResponse?.AccessToken))
        {
            throw new InvalidOperationException("OAuth2 token response did not contain an access token.");
        }

        var expiration = tokenResponse.ExpiresIn > ExpirationBufferSeconds ? TimeSpan.FromSeconds(tokenResponse.ExpiresIn - ExpirationBufferSeconds) : TimeSpan.FromMinutes(5);
        _cache.Set(cacheKey, tokenResponse.AccessToken, expiration);

        return tokenResponse.AccessToken;
    }

    private string CreateClientAssertion(string tokenEndpoint, string clientId, string privateKeyPem, string keyId)
    {
        var now = _timeProvider.GetUtcNow();
        var header = new Dictionary<string, string>
        {
            ["alg"] = "RS256",
            ["typ"] = "JWT",
        };
        if (!string.IsNullOrEmpty(keyId))
        {
            header["kid"] = keyId;
        }

        var headerBase64 = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(header)));
        var payload = new Dictionary<string, object>
        {
            ["iss"] = clientId,
            ["sub"] = clientId,
            ["aud"] = tokenEndpoint,
            ["jti"] = Guid.NewGuid().ToString("N"),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
        };
        var payloadBase64 = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
        var dataToSign = Encoding.UTF8.GetBytes($"{headerBase64}.{payloadBase64}");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(dataToSign, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return $"{headerBase64}.{payloadBase64}.{Base64UrlEncode(signature)}";
    }

    private static string Base64UrlEncode(byte[] input)
    {
        return Convert.ToBase64String(input).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Gets the cache key of a token. The credential is part of it, as a hash: a token is returned only to a caller that
    /// has the credential it was issued for, so nobody gets one with a made-up secret while it is cached.
    /// </summary>
    private static string GetCacheKey(string grantType, string tokenEndpoint, string clientId, string scopes, byte[] credential, string credentialDetail = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];

        foreach (var part in new[] { Encoding.UTF8.GetBytes(tokenEndpoint), Encoding.UTF8.GetBytes(clientId), Encoding.UTF8.GetBytes(scopes ?? string.Empty), credential, Encoding.UTF8.GetBytes(credentialDetail ?? string.Empty) })
        {
            // Each part is preceded by its length, so two different sets of parts never hash the same text.
            BinaryPrimitives.WriteInt32LittleEndian(length, part.Length);
            hash.AppendData(length);
            hash.AppendData(part);
        }

        return $"oauth2_{grantType}_{Convert.ToHexString(hash.GetHashAndReset())}";
    }

    private sealed class OAuth2TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; set; }

        [JsonPropertyName("token_type")]
        public string TokenType { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }
}
