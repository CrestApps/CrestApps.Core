using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CrestApps.Core.AI.Http;
using CrestApps.Core.AI.Tooling.Parameters;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Tooling.Instances;

/// <summary>
/// An <see cref="AIFunction"/> that issues an HTTP request to a user-configured endpoint. The endpoint,
/// HTTP method, authentication, and static headers are captured up front in
/// <see cref="HttpApiRequestToolSettings"/>; the AI model only supplies the open arguments (relative
/// path, query parameters, and request body) that the settings allow.
/// </summary>
public sealed class HttpApiRequestToolFunction : AIFunction
{
    private const int _maxResponseLength = 16000;

    // How many times a path is unescaped to look for one that climbs; a path escaped more often is refused.
    private const int MaxPathEscapes = 4;

    // A token endpoint answers with a small JSON document; anything larger is not one.
    private const long MaxTokenResponseBytes = 1024 * 1024;
    private static readonly char[] _headerLineBreaks = ['\r', '\n'];
    private static readonly char[] _pathSeparators = ['/', '\\'];
    private static readonly char[] _pathEnds = ['?', '#'];
    private static readonly HashSet<string> _bodyMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "POST",
        "PUT",
        "PATCH",
        "DELETE",
    };

    private readonly string _name;
    private readonly string _description;
    private readonly HttpApiRequestToolSettings _settings;
    private readonly AIToolInstance _instance;
    private readonly IReadOnlyList<AIToolInstanceParameter> _parameters;
    private readonly JsonElement _jsonSchema;
    private readonly Dictionary<string, object> _additionalProperties;
    private readonly bool _exposePath;
    private readonly bool _exposeQuery;
    private readonly bool _exposeBody;

    /// <summary>
    /// Initializes a new instance of the <see cref="HttpApiRequestToolFunction"/> class.
    /// </summary>
    /// <param name="name">The function name exposed to the AI model.</param>
    /// <param name="description">The description exposed to the AI model.</param>
    /// <param name="settings">The user-provided settings that configure the request.</param>
    /// <param name="instance">
    /// The configured tool instance the function belongs to. Used to cache OAuth 2.0 token state across
    /// requests. May be <see langword="null"/> (for example in tests), in which case token caching is
    /// performed in-memory for the lifetime of the function only.
    /// </param>
    public HttpApiRequestToolFunction(
        string name,
        string description,
        HttpApiRequestToolSettings settings,
        AIToolInstance instance = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(settings);

        _name = name;
        _description = string.IsNullOrWhiteSpace(description)
            ? name
            : description;
        _settings = settings;
        _instance = instance;
        _parameters = AIToolParameterBinder.GetParameters(instance);

        // A placement the user has bound a parameter to is no longer left open for the model to fill
        // freely. A typed, described parameter is strictly better than an untyped bag, and closing the
        // free-form argument is what makes strict schema mode reachable.
        _exposePath = settings.AllowModelProvidedPath && !HasBinding(HttpApiRequestParameterBindings.Path);
        _exposeQuery = settings.AllowModelProvidedQuery && !HasBinding(HttpApiRequestParameterBindings.Query);
        _exposeBody = settings.AllowModelProvidedBody && !HasBinding(HttpApiRequestParameterBindings.Body);

        _jsonSchema = AIToolParameterSchemaBuilder.Merge(
            BuildBaseSchema(_exposePath, _exposeQuery, _exposeBody),
            _parameters);

        _additionalProperties = new Dictionary<string, object>
        {
            ["Strict"] = AIToolParameterSchemaBuilder.IsStrictEligible(_exposePath || _exposeQuery || _exposeBody, _parameters),
        };
    }

    /// <summary>
    /// Gets the function name exposed to the AI model.
    /// </summary>
    public override string Name => _name;

    /// <summary>
    /// Gets the description exposed to the AI model.
    /// </summary>
    public override string Description => _description;

    /// <summary>
    /// Gets the JSON schema describing the open arguments the model may supply.
    /// </summary>
    public override JsonElement JsonSchema => _jsonSchema;

    /// <summary>
    /// Gets additional metadata applied to the function. Strict mode is enabled only when every argument
    /// is a required declared parameter; the open-ended path, query, and body arguments cannot be
    /// expressed under a strict schema.
    /// </summary>
    public override IReadOnlyDictionary<string, object> AdditionalProperties => _additionalProperties;

    /// <summary>
    /// Issues the configured HTTP request, merging the model-provided arguments with the stored settings.
    /// </summary>
    /// <param name="arguments">The arguments supplied by the AI model.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var services = arguments.Services;
        var logger = services?.GetService<ILoggerFactory>()?.CreateLogger<HttpApiRequestToolFunction>();

        if (string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            return Error("This tool instance is missing its base URL configuration.");
        }

        var resolution = AIToolParameterBinder.Resolve(
            _parameters,
            arguments,
            services,
            value => Unprotect(services, value));

        if (!resolution.Succeeded)
        {
            // Reported back to the model rather than thrown, so it can correct the call and retry.
            if (logger?.IsEnabled(LogLevel.Debug) == true)
            {
                logger.LogDebug(
                    "AI tool '{ToolName}' rejected a call with unusable parameters: {Errors}",
                    _name, string.Join(" ", resolution.Errors));
            }

            return Error(string.Join(" ", resolution.Errors));
        }

        Uri requestUri;

        try
        {
            requestUri = BuildRequestUri(arguments, resolution);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "AI tool '{ToolName}' could not build the request URI.", _name);

            return Error($"The request URL could not be built: {ex.Message}");
        }

        var method = ResolveMethod();
        using var request = new HttpRequestMessage(method, requestUri);

        await ApplyAuthenticationAsync(request, services, logger, cancellationToken);
        ApplyDefaultHeaders(request, resolution, logger);
        ApplyBody(request, method, arguments, resolution);

        var httpClient = CreateHttpClient(services);

        using var timeoutCts = CreateTimeoutScope(cancellationToken, out var effectiveToken);

        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, effectiveToken);

            if (IsRedirect(response.StatusCode))
            {
                var statusCode = (int)response.StatusCode;

                logger?.LogWarning(
                    "AI tool '{ToolName}' called {Uri}, which answered with a redirect ({StatusCode}) to {Location}. It was not followed, because the request carries the tool's credential.",
                    _name, GetLoggedAddress(requestUri), statusCode, GetLoggedRedirect(requestUri, response.Headers.Location));

                return JsonSerializer.Serialize(new
                {
                    success = false,
                    statusCode,
                    reasonPhrase = response.ReasonPhrase,
                    error = $"The API answered with a redirect ({statusCode}), which this tool does not follow. Its administrator must set the final address as the tool's base URL.",
                });
            }

            // Only what the tool returns is read: a response of any size would otherwise be buffered to be cut. A UTF-8
            // character is at most four bytes, so this is never less than the characters that are kept.
            var (body, bodyTruncated) = response.Content is null
                ? (string.Empty, false)
                : await BoundedHttpContent.ReadStringTruncatedAsync(response.Content, _maxResponseLength * 4L, effectiveToken);
            var truncated = bodyTruncated || body.Length > _maxResponseLength;

            if (body.Length > _maxResponseLength)
            {
                body = body[.._maxResponseLength];
            }

            if (logger?.IsEnabled(LogLevel.Debug) == true)
            {
                logger.LogDebug("AI tool '{ToolName}' called {Method} {Uri} -> {StatusCode}.", _name, method.Method, GetLoggedAddress(requestUri), (int)response.StatusCode);
            }

            return JsonSerializer.Serialize(new
            {
                success = response.IsSuccessStatusCode,
                statusCode = (int)response.StatusCode,
                reasonPhrase = response.ReasonPhrase,
                contentType = response.Content?.Headers?.ContentType?.ToString(),
                truncated,
                body,
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "AI tool '{ToolName}' failed calling {Uri}.", _name, GetLoggedAddress(requestUri));

            return Error($"The request failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets what the log shows of a request's address: the server only. The path and the query may hold a secret
    /// parameter, and the user information may hold a password.
    /// </summary>
    private static string GetLoggedAddress(Uri requestUri)
    {
        return requestUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
    }

    /// <summary>
    /// Gets what the log shows of where a redirect points: the server only, as <see cref="GetLoggedAddress"/> does.
    /// </summary>
    private static string GetLoggedRedirect(Uri requestUri, Uri location)
    {
        return location is not null && Uri.TryCreate(requestUri, location, out var target)
            ? GetLoggedAddress(target)
            : "an unknown address";
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
    {
        return statusCode is
            HttpStatusCode.MovedPermanently or
            HttpStatusCode.Found or
            HttpStatusCode.SeeOther or
            HttpStatusCode.TemporaryRedirect or
            HttpStatusCode.PermanentRedirect;
    }

    private Uri BuildRequestUri(AIFunctionArguments arguments, AIToolParameterResolution resolution)
    {
        var baseUri = new Uri(_settings.BaseUrl.Trim(), UriKind.Absolute);
        var url = baseUri.ToString();

        if (!string.IsNullOrWhiteSpace(_settings.PathTemplate))
        {
            url = CombineUrl(url, ApplyPathTemplate(_settings.PathTemplate.Trim(), resolution));
        }

        // The base URL and the path template are the administrator's: what the model adds stays below them.
        var configuredUri = new Uri(url, UriKind.Absolute);

        if (_exposePath &&
            TryGetString(arguments, "path", out var path) &&
            !string.IsNullOrWhiteSpace(path))
        {
            url = AppendModelPath(url, path.Trim(), configuredUri);
        }

        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);

        if (_exposeQuery &&
            arguments.TryGetValue("query", out var queryValue) &&
            TryReadObject(queryValue, out var query))
        {
            foreach (var pair in query)
            {
                if (pair.Value is not null)
                {
                    pairs[pair.Key] = pair.Value.ToString();
                }
            }

            EnsureNotConfigured(configuredUri, pairs.Keys);
        }

        // The model has no free-form query here, in its path either: a parameter bound to the query closes it.
        foreach (var resolved in resolution.ForTarget(HttpApiRequestParameterBindings.Query))
        {
            var value = resolved.StringValue;

            if (value is not null && !string.IsNullOrEmpty(resolved.Binding.Name))
            {
                pairs[resolved.Binding.Name] = value;
            }
        }

        if (pairs.Count > 0)
        {
            url = QueryHelpers.AddQueryString(url, pairs);
        }

        var requestUri = new Uri(url, UriKind.Absolute);

        // The endpoint is fixed by the instance configuration; the model may only extend the path/query.
        // Reject any request that would leave the configured scheme/host/port to prevent SSRF redirection
        // to arbitrary (for example internal) hosts.
        if (requestUri.Scheme != baseUri.Scheme ||
            !string.Equals(requestUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            requestUri.Port != baseUri.Port)
        {
            throw new InvalidOperationException("The resolved request URL must stay on the configured base host.");
        }

        // The credential is meant for the configured path too, not for everything else the host serves.
        if (!IsAtOrBelow(configuredUri.AbsolutePath, requestUri.AbsolutePath))
        {
            throw new InvalidOperationException("The path must stay below the address configured for this tool.");
        }

        return requestUri;
    }

    /// <summary>
    /// Adds the path the model gives to the path of the configured address, before the query of that address, and the
    /// query the model's path may hold after it. That query is the model's free-form query in another place, so it is
    /// refused when the free-form query is closed.
    /// </summary>
    /// <param name="url">The configured address.</param>
    /// <param name="path">The path the model gives.</param>
    /// <param name="configuredUri">The configured address, parsed.</param>
    private string AppendModelPath(string url, string path, Uri configuredUri)
    {
        // A fragment is never sent.
        var (address, configuredQuery) = SplitQuery(url.Split('#')[0]);
        var (modelPath, modelQuery) = SplitQuery(path.Split('#')[0]);

        if (modelQuery.Length > 0)
        {
            if (!_exposeQuery)
            {
                throw new InvalidOperationException("The path cannot contain a query string.");
            }

            // Some servers separate parameters at a semicolon too.
            EnsureNotConfigured(configuredUri, QueryHelpers.ParseQuery(modelQuery.Replace(';', '&')).Keys);
        }

        var query = string.Join('&', new[] { configuredQuery, modelQuery }.Where(part => part.Length > 0));
        var combined = CombineUrl(address, modelPath);

        return query.Length > 0
            ? $"{combined}?{query}"
            : combined;
    }

    private static (string Path, string Query) SplitQuery(string address)
    {
        var start = address.IndexOf('?');

        return start < 0
            ? (address, string.Empty)
            : (address[..start], address[(start + 1)..]);
    }

    /// <summary>
    /// Refuses a query parameter of the model that the configured address already sets. Sent twice, the server may read
    /// the model's value instead of the administrator's.
    /// </summary>
    /// <param name="configuredUri">The configured address.</param>
    /// <param name="names">The names of the model's query parameters.</param>
    private static void EnsureNotConfigured(Uri configuredUri, IEnumerable<string> names)
    {
        // The names are compared without case, as many servers do.
        var configured = QueryHelpers.ParseQuery(configuredUri.Query);
        var conflict = names.FirstOrDefault(name => configured.ContainsKey(name.Trim()));

        if (conflict is not null)
        {
            throw new InvalidOperationException($"The query parameter '{conflict.Trim()}' is configured for this tool and cannot be given.");
        }
    }

    /// <summary>
    /// Determines whether a request's path is the configured path or below it, segment by segment. <see cref="Uri"/> has
    /// already resolved the dot segments it knows. A server or a proxy on the way may resolve others, such as
    /// <c>..%2f</c>, <c>%252e%252e</c> or <c>..;</c>, and how far one climbs depends on what it does with empty segments
    /// and path parameters, so the part below the configured path must not hold any.
    /// </summary>
    /// <param name="configuredPath">The path the administrator configured.</param>
    /// <param name="requestPath">The path of the request.</param>
    private static bool IsAtOrBelow(string configuredPath, string requestPath)
    {
        var root = configuredPath.TrimEnd('/');

        if (!requestPath.StartsWith(root, StringComparison.Ordinal) ||
            (requestPath.Length > root.Length && requestPath[root.Length] != '/'))
        {
            return false;
        }

        return CountDotSegments(requestPath[root.Length..]) == 0;
    }

    /// <summary>
    /// Counts the <c>.</c> and <c>..</c> segments of a path once it is fully unescaped, as the servers and proxies on the
    /// way may read it. A path that is still escaped after <see cref="MaxPathEscapes"/> rounds has the largest count.
    /// </summary>
    /// <param name="path">The path, which may be followed by a query or a fragment.</param>
    private static int CountDotSegments(string path)
    {
        var end = path.IndexOfAny(_pathEnds);
        var current = end < 0 ? path : path[..end];

        for (var i = 0; i < MaxPathEscapes; i++)
        {
            var unescaped = Uri.UnescapeDataString(current);

            if (string.Equals(unescaped, current, StringComparison.Ordinal))
            {
                // Some servers drop what follows a semicolon before they resolve the segment.
                return current
                    .Split(_pathSeparators)
                    .Count(segment => segment.Split(';')[0] is "." or "..");
            }

            current = unescaped;
        }

        return int.MaxValue;
    }

    private HttpMethod ResolveMethod()
    {
        return string.IsNullOrWhiteSpace(_settings.HttpMethod)
            ? HttpMethod.Get
            : HttpMethod.Parse(_settings.HttpMethod.Trim().ToUpperInvariant());
    }

    private async Task ApplyAuthenticationAsync(
        HttpRequestMessage request,
        IServiceProvider services,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        switch (_settings.AuthenticationType)
        {
            case HttpApiRequestAuthenticationType.ApiKey:
                var apiKey = await ReadCredentialToSendAsync(services, nameof(_settings.ApiKey), _settings.ApiKey, logger, cancellationToken);

                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    var headerName = string.IsNullOrWhiteSpace(_settings.ApiKeyHeaderName)
                        ? "X-Api-Key"
                        : _settings.ApiKeyHeaderName.Trim();

                    request.Headers.TryAddWithoutValidation(headerName, apiKey);
                }

                break;

            case HttpApiRequestAuthenticationType.Bearer:
                var token = await ReadCredentialToSendAsync(services, nameof(_settings.BearerToken), _settings.BearerToken, logger, cancellationToken);

                if (!string.IsNullOrWhiteSpace(token))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                break;

            case HttpApiRequestAuthenticationType.Basic:
                if (!string.IsNullOrWhiteSpace(_settings.Username))
                {
                    var password = await ReadCredentialToSendAsync(services, nameof(_settings.Password), _settings.Password, logger, cancellationToken);
                    var raw = $"{_settings.Username}:{password}";
                    var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));

                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
                }

                break;

            case HttpApiRequestAuthenticationType.OAuth2:
                var accessToken = await EnsureAccessTokenAsync(services, logger, cancellationToken);

                if (!string.IsNullOrWhiteSpace(accessToken))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                }

                break;
        }
    }

    private async Task<string> EnsureAccessTokenAsync(
        IServiceProvider services,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.TokenEndpoint))
        {
            logger?.LogWarning("AI tool '{ToolName}' is configured for OAuth2 but has no token endpoint.", _name);

            return null;
        }

        var timeProvider = services?.GetService<TimeProvider>() ?? TimeProvider.System;
        var now = timeProvider.GetUtcNow();

        HttpApiRequestTokenState state = null;

        if (_instance is not null && _instance.TryGet<HttpApiRequestTokenState>(out var cached))
        {
            // A token is only good for the addresses it was issued for. A state left from before the base URL
            // or the token endpoint changed (or one stored before the addresses were recorded) is ignored, so
            // its access token is not sent to the new host and its refresh token is not posted to the new endpoint.
            if (IsIssuedFor(cached, _settings))
            {
                state = cached;
            }
            else if (logger?.IsEnabled(LogLevel.Debug) == true)
            {
                logger.LogDebug(
                    "AI tool '{ToolName}' ignored a cached OAuth2 token state issued for other addresses.",
                    _name);
            }
        }

        if (state is not null &&
            !string.IsNullOrEmpty(state.AccessToken) &&
            state.ExpiresAtUtc is { } expiresAt &&
            expiresAt > now.AddSeconds(30))
        {
            return Unprotect(services, state.AccessToken);
        }

        var refreshToken = state is not null && !string.IsNullOrEmpty(state.RefreshToken)
            ? Unprotect(services, state.RefreshToken)
            : null;

        var result = await RequestTokenAsync(services, refreshToken, logger, cancellationToken);

        if (result is null || string.IsNullOrEmpty(result.AccessToken))
        {
            // Only a cached token that has not expired yet (one inside the renewal margin) is still usable. An
            // expired token is never sent: the request goes out without credentials and the API answers for itself.
            return state is not null &&
                !string.IsNullOrEmpty(state.AccessToken) &&
                state.ExpiresAtUtc is { } cachedExpiresAt &&
                cachedExpiresAt > now
                ? Unprotect(services, state.AccessToken)
                : null;
        }

        var expiresAtUtc = result.ExpiresInSeconds is > 0
            ? now.AddSeconds(result.ExpiresInSeconds.Value)
            : now.AddMinutes(55);

        var newState = new HttpApiRequestTokenState
        {
            AccessToken = Protect(services, result.AccessToken),
            RefreshToken = string.IsNullOrEmpty(result.RefreshToken)
                ? state?.RefreshToken
                : Protect(services, result.RefreshToken),
            TokenType = result.TokenType,
            ExpiresAtUtc = expiresAtUtc,
            BaseUrl = NormalizeAddress(_settings.BaseUrl),
            TokenEndpoint = NormalizeAddress(_settings.TokenEndpoint),
        };

        await PersistTokenStateAsync(services, newState, logger, cancellationToken);

        return result.AccessToken;
    }

    private async Task<OAuthTokenResult> RequestTokenAsync(
        IServiceProvider services,
        string refreshToken,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(refreshToken))
        {
            var refreshed = await PostTokenRequestAsync(services, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
            }, logger, cancellationToken);

            if (refreshed is not null)
            {
                return refreshed;
            }
        }

        // When a resource owner username is configured, use the OAuth 2.0 password grant; otherwise fall
        // back to the client credentials grant.
        if (!string.IsNullOrWhiteSpace(_settings.Username))
        {
            return await PostTokenRequestAsync(services, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "password",
                ["username"] = _settings.Username.Trim(),
                ["password"] = await ReadCredentialToSendAsync(services, nameof(_settings.Password), _settings.Password, logger, cancellationToken) ?? string.Empty,
            }, logger, cancellationToken);
        }

        return await PostTokenRequestAsync(services, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "client_credentials",
        }, logger, cancellationToken);
    }

    private async Task<OAuthTokenResult> PostTokenRequestAsync(
        IServiceProvider services,
        Dictionary<string, string> parameters,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var clientId = _settings.ClientId;
        var clientSecret = await ReadCredentialToSendAsync(services, nameof(_settings.ClientSecret), _settings.ClientSecret, logger, cancellationToken);

        if (!string.IsNullOrEmpty(clientId))
        {
            parameters["client_id"] = clientId;
        }

        if (!string.IsNullOrEmpty(clientSecret))
        {
            parameters["client_secret"] = clientSecret;
        }

        if (!string.IsNullOrWhiteSpace(_settings.Scope))
        {
            parameters["scope"] = _settings.Scope.Trim();
        }

        try
        {
            var httpClient = CreateHttpClient(services);
            using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, _settings.TokenEndpoint.Trim())
            {
                Content = new FormUrlEncodedContent(parameters),
            };

            using var response = await httpClient.SendAsync(tokenRequest, cancellationToken);
            var payload = response.Content is null
                ? string.Empty
                : await BoundedHttpContent.ReadStringAsync(response.Content, MaxTokenResponseBytes, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning(
                    "AI tool '{ToolName}' token request to {Endpoint} failed with status {StatusCode}.",
                    _name, _settings.TokenEndpoint, (int)response.StatusCode);

                return null;
            }

            return ParseTokenResponse(payload);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "AI tool '{ToolName}' token request to {Endpoint} failed.", _name, _settings.TokenEndpoint);

            return null;
        }
    }

    private static OAuthTokenResult ParseTokenResponse(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("access_token", out var accessTokenElement) ||
                accessTokenElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var result = new OAuthTokenResult
            {
                AccessToken = accessTokenElement.GetString(),
            };

            if (root.TryGetProperty("refresh_token", out var refreshElement) && refreshElement.ValueKind == JsonValueKind.String)
            {
                result.RefreshToken = refreshElement.GetString();
            }

            if (root.TryGetProperty("token_type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
            {
                result.TokenType = typeElement.GetString();
            }

            if (root.TryGetProperty("expires_in", out var expiresElement))
            {
                if (expiresElement.ValueKind == JsonValueKind.Number && expiresElement.TryGetInt32(out var seconds))
                {
                    result.ExpiresInSeconds = seconds;
                }
                else if (expiresElement.ValueKind == JsonValueKind.String &&
                    int.TryParse(expiresElement.GetString(), out var parsedSeconds))
                {
                    result.ExpiresInSeconds = parsedSeconds;
                }
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task PersistTokenStateAsync(
        IServiceProvider services,
        HttpApiRequestTokenState state,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (_instance is null)
        {
            return;
        }

        var catalog = services?.GetService<ICatalog<AIToolInstance>>();

        if (catalog is null)
        {
            // Cache in-memory so a subsequent tool call within the same request reuses the token.
            _instance.Put(state);

            return;
        }

        try
        {
            // The token request can take a while, and the instance may have been edited meanwhile. The stored
            // instance is read again so the state is written onto the current settings (saving this call's copy
            // would undo the edit), and it is not written at all when the settings the token depends on changed:
            // the token was issued for the old ones.
            var current = string.IsNullOrEmpty(_instance.ItemId)
                ? null
                : await catalog.FindByIdAsync(_instance.ItemId, cancellationToken);

            if (current is null)
            {
                if (logger?.IsEnabled(LogLevel.Debug) == true)
                {
                    logger.LogDebug(
                        "AI tool '{ToolName}' did not cache the OAuth2 token state because the instance no longer exists.",
                        _name);
                }

                return;
            }

            if (!current.TryGet<HttpApiRequestToolSettings>(out var currentSettings) ||
                !HasSameTokenSettings(currentSettings, _settings) ||
                !await HasSameTokenCredentialsAsync(services, current, currentSettings, cancellationToken))
            {
                if (logger?.IsEnabled(LogLevel.Debug) == true)
                {
                    logger.LogDebug(
                        "AI tool '{ToolName}' did not cache the OAuth2 token state because the instance's settings changed during the call.",
                        _name);
                }

                return;
            }

            _instance.Put(state);

            if (!ReferenceEquals(current, _instance))
            {
                current.Put(state);
            }

            await catalog.UpdateAsync(current, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "AI tool '{ToolName}' could not persist the cached OAuth2 token state.", _name);
        }
    }

    private static bool IsIssuedFor(HttpApiRequestTokenState state, HttpApiRequestToolSettings settings)
    {
        return state.BaseUrl is not null &&
            state.TokenEndpoint is not null &&
            string.Equals(state.BaseUrl, NormalizeAddress(settings.BaseUrl), StringComparison.Ordinal) &&
            string.Equals(state.TokenEndpoint, NormalizeAddress(settings.TokenEndpoint), StringComparison.Ordinal);
    }

    private static bool HasSameTokenSettings(HttpApiRequestToolSettings current, HttpApiRequestToolSettings original)
    {
        // Every setting the access token depends on: where it is used, where it comes from, and the credentials
        // and scope it was requested with. The secrets are compared as stored (protected), which only changes
        // when one is entered again.
        return current.AuthenticationType == original.AuthenticationType &&
            string.Equals(NormalizeAddress(current.BaseUrl), NormalizeAddress(original.BaseUrl), StringComparison.Ordinal) &&
            string.Equals(NormalizeAddress(current.TokenEndpoint), NormalizeAddress(original.TokenEndpoint), StringComparison.Ordinal) &&
            string.Equals(current.ClientId?.Trim(), original.ClientId?.Trim(), StringComparison.Ordinal) &&
            string.Equals(current.ClientSecret, original.ClientSecret, StringComparison.Ordinal) &&
            string.Equals(current.Username?.Trim(), original.Username?.Trim(), StringComparison.Ordinal) &&
            string.Equals(current.Password, original.Password, StringComparison.Ordinal) &&
            string.Equals(current.Scope?.Trim(), original.Scope?.Trim(), StringComparison.Ordinal);
    }

    private async ValueTask<bool> HasSameTokenCredentialsAsync(
        IServiceProvider services,
        AIToolInstance current,
        HttpApiRequestToolSettings currentSettings,
        CancellationToken cancellationToken)
    {
        // A host that keeps the credentials itself can point the instance at another one without changing the settings,
        // so what the two instances resolve to is compared as well. A failed read is thrown: a token that can't be checked
        // is not saved.
        return ReferenceEquals(current, _instance) ||
            (string.Equals(
                await ReadCredentialAsync(services, current, nameof(currentSettings.ClientSecret), currentSettings.ClientSecret, cancellationToken),
                await ReadCredentialAsync(services, _instance, nameof(_settings.ClientSecret), _settings.ClientSecret, cancellationToken),
                StringComparison.Ordinal) &&
            string.Equals(
                await ReadCredentialAsync(services, current, nameof(currentSettings.Password), currentSettings.Password, cancellationToken),
                await ReadCredentialAsync(services, _instance, nameof(_settings.Password), _settings.Password, cancellationToken),
                StringComparison.Ordinal));
    }

    private static string NormalizeAddress(string address)
    {
        return string.IsNullOrWhiteSpace(address)
            ? string.Empty
            : address.Trim();
    }

    private void ApplyDefaultHeaders(HttpRequestMessage request, AIToolParameterResolution resolution, ILogger logger)
    {
        if (_settings.DefaultHeaders is not null)
        {
            foreach (var header in _settings.DefaultHeaders)
            {
                if (!string.IsNullOrWhiteSpace(header.Key))
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
        }

        foreach (var resolved in resolution.ForTarget(HttpApiRequestParameterBindings.Header))
        {
            var value = resolved.StringValue;

            if (string.IsNullOrEmpty(resolved.Binding.Name) || value is null)
            {
                continue;
            }

            // A line break in a header value splits the request. The source never accepts model-supplied
            // header values, but a context or fixed value is still checked before it reaches the wire.
            if (value.AsSpan().IndexOfAny(_headerLineBreaks) >= 0)
            {
                logger?.LogWarning(
                    "AI tool '{ToolName}' skipped header '{HeaderName}' because its value contained a line break.",
                    _name, resolved.Binding.Name);

                continue;
            }

            request.Headers.TryAddWithoutValidation(resolved.Binding.Name, value);
        }
    }

    private void ApplyBody(
        HttpRequestMessage request,
        HttpMethod method,
        AIFunctionArguments arguments,
        AIToolParameterResolution resolution)
    {
        if (!_bodyMethods.Contains(method.Method))
        {
            return;
        }

        object bodyValue = null;
        var hasModelBody = _exposeBody &&
            arguments.TryGetValue("body", out bodyValue) &&
            bodyValue is not null;

        var bound = new List<AIToolResolvedParameter>();

        foreach (var resolved in resolution.ForTarget(HttpApiRequestParameterBindings.Body))
        {
            bound.Add(resolved);
        }

        if (bound.Count == 0)
        {
            if (!hasModelBody)
            {
                return;
            }

            // No bound parameters, so the model's body is forwarded exactly as it was before parameter
            // support existed.
            var json = bodyValue switch
            {
                JsonElement element => element.GetRawText(),
                JsonNode node => node.ToJsonString(),
                string text => text,
                _ => JsonSerializer.Serialize(bodyValue),
            };

            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            return;
        }

        var target = hasModelBody
            ? ToJsonNode(bodyValue) as JsonObject ?? []
            : [];

        // Bound parameters are written last so a configured parameter wins over the same field supplied
        // by the model.
        foreach (var resolved in bound)
        {
            WriteBodyValue(target, resolved);
        }

        request.Content = new StringContent(target.ToJsonString(), Encoding.UTF8, "application/json");
    }

    private static string ApplyPathTemplate(string template, AIToolParameterResolution resolution)
    {
        var result = template;

        foreach (var resolved in resolution.ForTarget(HttpApiRequestParameterBindings.Path))
        {
            if (string.IsNullOrEmpty(resolved.Binding.Name))
            {
                continue;
            }

            // Escaping the value as a single data segment stops it adding path segments on a server that keeps the
            // escapes. One that unescapes them first would still climb, so a dot segment in a value is refused below.
            result = result.Replace(
                "{" + resolved.Binding.Name + "}",
                Uri.EscapeDataString(resolved.StringValue ?? string.Empty),
                StringComparison.OrdinalIgnoreCase);
        }

        if (result.Contains('{', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The path template contains a token with no matching parameter value.");
        }

        if (CountDotSegments(result) > CountDotSegments(template))
        {
            throw new InvalidOperationException("The value of a path parameter cannot contain a '.' or '..' segment.");
        }

        return result;
    }

    private static void WriteBodyValue(JsonObject target, AIToolResolvedParameter resolved)
    {
        var segments = resolved.Binding.Name?.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (segments is not { Length: > 0 })
        {
            return;
        }

        var current = target;

        // A dotted binding such as customer.id creates the intermediate objects it needs.
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (current[segments[i]] is JsonObject existing)
            {
                current = existing;

                continue;
            }

            var child = new JsonObject();
            current[segments[i]] = child;
            current = child;
        }

        current[segments[^1]] = ToJsonNode(resolved.Value);
    }

    private static JsonNode ToJsonNode(object value)
    {
        return value switch
        {
            null => null,
            JsonElement element => JsonNode.Parse(element.GetRawText()),
            JsonNode node => node.DeepClone(),
            string text => JsonValue.Create(text),
            _ => JsonSerializer.SerializeToNode(value),
        };
    }

    private static HttpClient CreateHttpClient(IServiceProvider services)
    {
        var factory = services?.GetService<IHttpClientFactory>();

        // The factory's client neither follows redirects nor keeps cookies either (HttpApiRequestHttpClientOptionsSetup).
        return factory is not null
            ? factory.CreateClient(HttpApiRequestToolConstants.HttpClientName)
            : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    private IDisposable CreateTimeoutScope(CancellationToken cancellationToken, out CancellationToken effectiveToken)
    {
        if (_settings.TimeoutSeconds is > 0)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(_settings.TimeoutSeconds.Value));
            effectiveToken = cts.Token;

            return cts;
        }

        effectiveToken = cancellationToken;

        return new NoopDisposable();
    }

    private static string Protect(IServiceProvider services, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var provider = services?.GetService<IDataProtectionProvider>();

        if (provider is null)
        {
            return value;
        }

        return provider
            .CreateProtector(HttpApiRequestToolConstants.DataProtectionPurpose)
            .Protect(value);
    }

    private async ValueTask<string> ReadCredentialToSendAsync(
        IServiceProvider services,
        string name,
        string storedValue,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadCredentialAsync(services, _instance, name, storedValue, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The request goes out without the credential and the API answers for itself.
            logger?.LogWarning(ex, "AI tool '{ToolName}' could not read its credential '{CredentialName}'.", _name, name);

            return null;
        }
    }

    private static async ValueTask<string> ReadCredentialAsync(
        IServiceProvider services,
        AIToolInstance instance,
        string name,
        string storedValue,
        CancellationToken cancellationToken)
    {
        var credentialReader = services?.GetService<ICredentialReader>();

        if (credentialReader is null)
        {
            return Unprotect(services, storedValue);
        }

        try
        {
            return await credentialReader.ReadAsync(
                new CredentialContext(instance, name, storedValue, HttpApiRequestToolConstants.DataProtectionPurpose),
                cancellationToken);
        }
        catch (CredentialDecryptionException)
        {
            // The value was not protected (for example, seeded from configuration); use it as-is.
            return storedValue;
        }
    }

    private static string Unprotect(IServiceProvider services, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var provider = services?.GetService<IDataProtectionProvider>();

        if (provider is null)
        {
            return value;
        }

        try
        {
            return provider
                .CreateProtector(HttpApiRequestToolConstants.DataProtectionPurpose)
                .Unprotect(value);
        }
        catch (CryptographicException)
        {
            // The value was not protected (for example, seeded from configuration); use it as-is.
            return value;
        }
    }

    private static string CombineUrl(string baseUrl, string path)
    {
        // The model-provided path is always treated as a relative segment appended to the configured base
        // URL. Absolute URLs are never honored here so the model cannot redirect the request to a different
        // host; BuildRequestUri additionally verifies the final host matches the configured base host.
        return $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
    }

    private static bool TryGetString(AIFunctionArguments arguments, string key, out string value)
    {
        if (arguments.TryGetValue(key, out var raw) && raw is not null)
        {
            value = raw is JsonElement { ValueKind: JsonValueKind.String } element
                ? element.GetString()
                : raw.ToString();

            return !string.IsNullOrEmpty(value);
        }

        value = null;

        return false;
    }

    private static bool TryReadObject(object value, out IReadOnlyDictionary<string, object> result)
    {
        switch (value)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                var fromElement = new Dictionary<string, object>(StringComparer.Ordinal);

                foreach (var property in element.EnumerateObject())
                {
                    fromElement[property.Name] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()
                        : property.Value.GetRawText();
                }

                result = fromElement;

                return true;

            case IReadOnlyDictionary<string, object> dictionary:
                result = dictionary;

                return true;

            default:
                result = null;

                return false;
        }
    }

    private static string Error(string message)
    {
        AIToolInvocation.ReportFailure();

        return JsonSerializer.Serialize(new { success = false, error = message });
    }

    private static JsonObject BuildBaseSchema(bool exposePath, bool exposeQuery, bool exposeBody)
    {
        var properties = new JsonObject();

        if (exposePath)
        {
            properties["path"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional relative path appended to the configured base URL.",
            };
        }

        if (exposeQuery)
        {
            properties["query"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Optional query string parameters to append to the request.",
                ["additionalProperties"] = new JsonObject { ["type"] = "string" },
            };
        }

        if (exposeBody)
        {
            properties["body"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Optional JSON request body to send for POST/PUT/PATCH/DELETE requests.",
                ["additionalProperties"] = true,
            };
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
        };
    }

    private bool HasBinding(string target)
    {
        foreach (var parameter in _parameters)
        {
            if (parameter is not null &&
                AIToolParameterBinding.TryParse(parameter.Binding, parameter.Name, out var binding) &&
                binding.Is(target))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class OAuthTokenResult
    {
        public string AccessToken { get; set; }

        public string RefreshToken { get; set; }

        public string TokenType { get; set; }

        public int? ExpiresInSeconds { get; set; }
    }
}
