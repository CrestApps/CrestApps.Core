using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using CrestApps.Core.AI.Copilot.Models;
using GitHub.Copilot;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Copilot.Services;

/// <summary>
/// Implementation of GitHub OAuth service for Copilot.
/// </summary>
public sealed class GitHubOAuthService
{
    private const string ProtectorPurpose = "CrestApps.Core.AI.Copilot.GitHubTokens";
    private const string StateProtectorPurpose = "CrestApps.Core.AI.Copilot.GitHubOAuthState";
    private const string StateCookieName = ".crestapps.gh-oauth-state";

    // Over HTTPS the __Host- prefix makes a browser refuse a cookie set from a sibling subdomain, so the state cookie cannot be planted.
    private const string HostStateCookieName = "__Host-crestapps-gh-oauth-state";

    private readonly ICopilotCredentialStore _credentialStore;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly IOptionsMonitor<CopilotOptions> _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GitHubOAuthService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="GitHubOAuthService"/> class.
    /// </summary>
    /// <param name="credentialStore">The credential store.</param>
    /// <param name="dataProtectionProvider">The data protection provider.</param>
    /// <param name="options">The options.</param>
    /// <param name="httpClientFactory">The http client factory.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    public GitHubOAuthService(
        ICopilotCredentialStore credentialStore,
        IDataProtectionProvider dataProtectionProvider,
        IOptionsMonitor<CopilotOptions> options,
        IHttpClientFactory httpClientFactory,
        TimeProvider timeProvider,
        ILogger<GitHubOAuthService> logger,
        IHttpContextAccessor httpContextAccessor)
    {
        _credentialStore = credentialStore;
        _dataProtectionProvider = dataProtectionProvider;
        _options = options;
        _httpClientFactory = httpClientFactory;
        _httpContextAccessor = httpContextAccessor;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Gets authorization url.
    /// </summary>
    /// <param name="callbackUrl">The callback url.</param>
    /// <param name="returnUrl">The return url.</param>
    public string GetAuthorizationUrl(string callbackUrl, string returnUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callbackUrl);

        var settings = _options.CurrentValue;

        if (string.IsNullOrWhiteSpace(settings.ClientId))
        {
            throw new InvalidOperationException("GitHub OAuth Client ID is not configured. Please configure Copilot settings.");
        }

        var scopes = string.Join(" ", settings.Scopes ?? ["user:email", "read:org"]);

        var httpContext = _httpContextAccessor?.HttpContext;

        // The state is what ties the callback to the request that started it, and that needs a request to hold the state
        // cookie. A state that is only the return URL proves nothing, and TryValidateCallbackState would never accept it.
        if (httpContext is null)
        {
            throw new InvalidOperationException("The GitHub OAuth flow needs an HTTP request to hold its state.");
        }

        var state = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var stateProtector = _dataProtectionProvider.CreateProtector(StateProtectorPurpose);
        var statePayload = JsonSerializer.Serialize(new GitHubOAuthState
        {
            Nonce = state,
            ReturnUrl = returnUrl,
            ExpiresUtc = _timeProvider.GetUtcNow().AddMinutes(10),

            // The state belongs to the user who started the flow. A valid state cookie planted from elsewhere is then
            // useless against a different user.
            UserId = GetUserId(httpContext),
        });
        var protectedState = stateProtector.Protect(statePayload);
        var cookieOptions = CreateStateCookieOptions(httpContext);

        cookieOptions.Expires = _timeProvider.GetUtcNow().AddMinutes(10);

        httpContext.Response.Cookies.Append(GetStateCookieName(httpContext), protectedState, cookieOptions);

        var queryParams = HttpUtility.ParseQueryString(string.Empty);
        queryParams["client_id"] = settings.ClientId;
        queryParams["redirect_uri"] = callbackUrl;
        queryParams["scope"] = scopes;
        queryParams["state"] = state;

        return $"https://github.com/login/oauth/authorize?{queryParams}";
    }

    private static string GetStateCookieName(HttpContext httpContext)
    {
        return httpContext.Request.IsHttps ? HostStateCookieName : StateCookieName;
    }

    private static string GetUserId(HttpContext httpContext)
    {
        var user = httpContext.User;

        return user?.Identity?.IsAuthenticated == true
            ? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.Identity.Name
            : null;
    }

    // The attributes that write the state cookie and the ones that delete it must agree, or a browser keeps the cookie.
    private static CookieOptions CreateStateCookieOptions(HttpContext httpContext)
    {
        return new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            Secure = httpContext.Request.IsHttps,
        };
    }

    /// <summary>
    /// Validates the callback state and extracts the safe return URL. The state cookie is deleted once the state
    /// validates, so one authorization round trip cannot be replayed. Without an <see cref="HttpContext"/> there is
    /// nothing to validate the state against, so validation fails.
    /// </summary>
    /// <param name="state">The callback state.</param>
    /// <param name="validatedReturnUrl">The validated return URL when the state is valid.</param>
    /// <returns><see langword="true"/> when the state contains a safe return URL; otherwise, <see langword="false"/>.</returns>
    public bool TryValidateCallbackState(string state, out string validatedReturnUrl)
    {
        var httpContext = _httpContextAccessor?.HttpContext;

        if (httpContext == null)
        {
            // Without a request there is no state cookie to compare the callback with, and a state that is only
            // its own return URL proves nothing: anyone can send a victim to the callback with a state they chose.
            validatedReturnUrl = null;

            return false;
        }

        if (string.IsNullOrWhiteSpace(state) || !httpContext.Request.Cookies.TryGetValue(GetStateCookieName(httpContext), out var protectedState) || string.IsNullOrWhiteSpace(protectedState))
        {
            validatedReturnUrl = null;

            return false;
        }

        try
        {
            var stateProtector = _dataProtectionProvider.CreateProtector(StateProtectorPurpose);
            var payload = JsonSerializer.Deserialize<GitHubOAuthState>(stateProtector.Unprotect(protectedState));

            if (payload == null ||
                !string.Equals(payload.Nonce, state, StringComparison.Ordinal) ||
                payload.ExpiresUtc < _timeProvider.GetUtcNow() ||
                !string.Equals(payload.UserId, GetUserId(httpContext), StringComparison.Ordinal))
            {
                validatedReturnUrl = null;

                return false;
            }

            if (string.Equals(payload.ReturnUrl, "__popup__", StringComparison.Ordinal) || IsLocalUrl(payload.ReturnUrl))
            {
                // The state is good for one callback. Left in the browser, the same cookie and state could be
                // replayed until the cookie expired.
                httpContext.Response.Cookies.Delete(GetStateCookieName(httpContext), CreateStateCookieOptions(httpContext));

                validatedReturnUrl = payload.ReturnUrl;

                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GitHub OAuth callback state validation failed.");
        }

        validatedReturnUrl = null;

        return false;
    }

    /// <summary>
    /// Exchanges code for token.
    /// </summary>
    /// <param name="code">The code.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<GitHubOAuthCredential> ExchangeCodeForTokenAsync(
        string code,
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var settings = _options.CurrentValue;

        if (string.IsNullOrWhiteSpace(settings.ClientId) || string.IsNullOrWhiteSpace(settings.ClientSecret))
        {
            throw new InvalidOperationException("GitHub OAuth credentials are not configured. Please configure Copilot settings.");
        }

        // Exchange authorization code for access token.
        var httpClient = _httpClientFactory.CreateClient(CopilotOrchestrator.HttpClientName);

        var tokenRequest = new Dictionary<string, string>
        {
            ["client_id"] = settings.ClientId,
            ["client_secret"] = settings.ClientSecret,
            ["code"] = code
        };

        using var tokenRequestMessage = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token")
        {
            Content = JsonContent.Create(tokenRequest),
        };
        tokenRequestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        tokenRequestMessage.Headers.UserAgent.ParseAdd("CrestApps-Core-Copilot/1.0");

        var tokenResponse = await httpClient.SendAsync(tokenRequestMessage, cancellationToken);
        tokenResponse.EnsureSuccessStatusCode();

        var tokenData = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);

        var accessToken = tokenData.GetProperty("access_token").GetString();

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException("Failed to retrieve access token from GitHub.");
        }

        // Get user information from GitHub.
        using var userRequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
        userRequestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        userRequestMessage.Headers.UserAgent.ParseAdd("CrestApps-Core-Copilot/1.0");
        userRequestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var userResponse = await httpClient.SendAsync(userRequestMessage, cancellationToken);
        userResponse.EnsureSuccessStatusCode();

        var userData = await userResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
        var username = userData.GetProperty("login").GetString();

        // Protect tokens.
        var tokenProtector = _dataProtectionProvider.CreateProtector(ProtectorPurpose);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var credential = new CopilotProtectedCredential
        {
            GitHubUsername = username,
            ProtectedAccessToken = tokenProtector.Protect(accessToken),
            ProtectedRefreshToken = null, // GitHub OAuth doesn't provide refresh tokens
            ExpiresAt = null, // GitHub tokens don't have explicit expiration
            UpdatedUtc = now,
        };

        await _credentialStore.SaveProtectedCredentialAsync(userId, credential, cancellationToken);

        return new GitHubOAuthCredential
        {
            UserId = userId,
            GitHubUsername = username,
            ExpiresAt = null,
            ModifiedUtc = now,
        };
    }

    /// <summary>
    /// Gets credential.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<GitHubOAuthCredential> GetCredentialAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var credential = await _credentialStore.GetProtectedCredentialAsync(userId, cancellationToken);

        if (credential is null || string.IsNullOrEmpty(credential.ProtectedAccessToken))
        {
            return null;
        }

        return new GitHubOAuthCredential
        {
            UserId = userId,
            GitHubUsername = credential.GitHubUsername,
            ExpiresAt = credential.ExpiresAt,
            ModifiedUtc = credential.UpdatedUtc,
        };
    }

    /// <summary>
    /// Gets the raw protected (encrypted) credentials for the specified user.
    /// These can be stored on an AIProfile entity for reuse across sessions.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<CopilotProtectedCredential> GetProtectedCredentialsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var credential = await _credentialStore.GetProtectedCredentialAsync(userId, cancellationToken);

        if (credential is not null && !string.IsNullOrEmpty(credential.ProtectedAccessToken))
        {
            return credential;
        }

        return null;
    }

    /// <summary>
    /// Gets valid access token.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<string> GetValidAccessTokenAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var credential = await _credentialStore.GetProtectedCredentialAsync(userId, cancellationToken);

        if (credential is null || string.IsNullOrEmpty(credential.ProtectedAccessToken))
        {
            return null;
        }

        var protector = _dataProtectionProvider.CreateProtector(ProtectorPurpose);

        try
        {
            var accessToken = protector.Unprotect(credential.ProtectedAccessToken);

            return accessToken;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to unprotect access token for user {UserId}", userId);

            return null;
        }
    }

    /// <summary>
    /// Unprotects a stored access token from a <see cref="CopilotSessionMetadata"/>,
    /// typically stored on an <see cref="AI.Models.AIProfile"/> entity.
    /// Returns <c>null</c> if the token is missing, expired, or cannot be unprotected.
    /// </summary>
    internal string UnprotectAccessToken(CopilotSessionMetadata metadata)
    {
        if (metadata is null || string.IsNullOrEmpty(metadata.ProtectedAccessToken))
        {
            return null;
        }

        var protector = _dataProtectionProvider.CreateProtector(ProtectorPurpose);

        try
        {
            return protector.Unprotect(metadata.ProtectedAccessToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to unprotect access token from profile metadata for user {Username}", metadata.GitHubUsername);

            return null;
        }
    }

    /// <summary>
    /// Disconnects the operation.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task DisconnectAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        await _credentialStore.ClearCredentialAsync(userId, cancellationToken);
    }

    /// <summary>
    /// Determines whether authenticated.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<bool> IsAuthenticatedAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var credential = await GetCredentialAsync(userId, cancellationToken);

        if (credential == null)
        {
            return false;
        }

        // Check if token is not expired.

        if (credential.ExpiresAt.HasValue && credential.ExpiresAt.Value < _timeProvider.GetUtcNow().UtcDateTime)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Lists models.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyCollection<CopilotModelInfo>> ListModelsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var accessToken = await GetValidAccessTokenAsync(userId, cancellationToken);

        if (string.IsNullOrEmpty(accessToken))
        {
            return [];
        }

        string directory = null;

        try
        {
            directory = CopilotOrchestrator.CreateSessionDirectory();

            // Use the Copilot SDK to list models. The SDK's CLI server handles
            // authentication and returns only models the user actually has access to.
            await using var client = new CopilotClient(CreateModelListingClientOptions(accessToken, directory, _logger));

            var models = await client.ListModelsAsync(cancellationToken);

            return models
                            .Where(m => !string.IsNullOrEmpty(m.Id))
                            .Select(m => new CopilotModelInfo
                            {
                                Id = m.Id,
                                Name = !string.IsNullOrEmpty(m.Name) ? m.Name : m.Id,
                                CostMultiplier = m.Billing?.Multiplier ?? 0,
                            })
                            .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error listing Copilot models for user {UserId}", userId);

            return [];
        }
        finally
        {
            if (directory is not null)
            {
                CopilotOrchestrator.DeleteSessionDirectory(directory, _logger);
            }
        }
    }

    /// <summary>
    /// Creates the options of the Copilot client that lists the models a user may use. The client is kept from the host
    /// as a session's is: it runs in the SDK's empty mode, with a private directory of its own as its base and working
    /// directory, and signs in only with the user's token, never with the GitHub login of the account the site runs as.
    /// </summary>
    /// <param name="accessToken">The user's GitHub access token.</param>
    /// <param name="directory">The empty directory of the runtime, from <see cref="CopilotOrchestrator.CreateSessionDirectory"/>.</param>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    /// <returns>The client options.</returns>
    internal static CopilotClientOptions CreateModelListingClientOptions(string accessToken, string directory, ILogger logger)
    {
        var clientOptions = new CopilotClientOptions
        {
            GitHubToken = accessToken,
            Logger = logger,
        };

        CopilotOrchestrator.IsolateClientFromHost(clientOptions, directory);

        return clientOptions;
    }

    private static bool IsLocalUrl(string url)
    {
        return !string.IsNullOrEmpty(url) &&
            ((url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'))) ||
            (url[0] == '~' && url.Length > 1 && url[1] == '/'));
    }

    private sealed class GitHubOAuthState
    {
        public string Nonce { get; set; }

        public string ReturnUrl { get; set; }

        public DateTimeOffset ExpiresUtc { get; set; }

        public string UserId { get; set; }
    }
}
