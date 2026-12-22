using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json.Nodes;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Handlers;
using CrestApps.Core.Models;
using CrestApps.Core.Security;
using CrestApps.Core.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace CrestApps.Core.AI.Mcp.Handlers;

internal sealed class SseMcpConnectionSettingsHandler : CatalogEntryHandlerBase<McpConnection>
{
    private static readonly string[] _sseSettingNames = [.. typeof(SseMcpConnectionMetadata).GetProperties().Select(property => property.Name)];

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly ICredentialReader _credentialReader;

    /// <summary>
    /// Initializes a new instance of the <see cref="SseMcpConnectionSettingsHandler"/> class.
    /// </summary>
    /// <param name="httpContextAccessor">The HTTP context accessor.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="dataProtectionProvider">The data protection provider.</param>
    /// <param name="credentialReader">The reader of the connection's credentials.</param>
    public SseMcpConnectionSettingsHandler(
        IHttpContextAccessor httpContextAccessor,
        TimeProvider timeProvider,
        IDataProtectionProvider dataProtectionProvider,
        ICredentialReader credentialReader)
    {
        _httpContextAccessor = httpContextAccessor;
        _timeProvider = timeProvider;
        _dataProtectionProvider = dataProtectionProvider;
        _credentialReader = credentialReader;
    }

    /// <summary>
    /// Initializings the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override Task InitializingAsync(InitializingContext<McpConnection> context, CancellationToken cancellationToken = default)
        => PopulateAsync(context.Model, context.Data);

    /// <summary>
    /// Updatings the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override async Task UpdatingAsync(UpdatingContext<McpConnection> context, CancellationToken cancellationToken = default)
    {
        await PopulateAsync(context.Model, context.Data);
        context.Model.ModifiedUtc = _timeProvider.GetUtcNow().UtcDateTime;
    }

    /// <summary>
    /// Initializeds the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override Task InitializedAsync(InitializedContext<McpConnection> context, CancellationToken cancellationToken = default)
    {
        EnsureCreatedDefaults(context.Model);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Creatings the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override Task CreatingAsync(CreatingContext<McpConnection> context, CancellationToken cancellationToken = default)
    {
        EnsureCreatedDefaults(context.Model);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Validatings the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override async Task ValidatingAsync(ValidatingContext<McpConnection> context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Model.DisplayText))
        {
            context.Result.Fail(new ValidationResult("Display text is required.", [nameof(McpConnection.DisplayText)]));
        }

        if (string.IsNullOrWhiteSpace(context.Model.Source))
        {
            context.Result.Fail(new ValidationResult("Source is required.", [nameof(McpConnection.Source)]));

            return;
        }

        if (string.Equals(context.Model.Source, McpConstants.TransportTypes.Sse, StringComparison.Ordinal))
        {
            await ValidateSseConnectionAsync(context.Model, context.Result, cancellationToken);
        }
        else if (string.Equals(context.Model.Source, McpConstants.TransportTypes.StdIo, StringComparison.Ordinal))
        {
            ValidateStdIoConnection(context.Model, context.Result);
        }
    }

    private void EnsureCreatedDefaults(McpConnection connection)
    {
        if (connection.CreatedUtc == default)
        {
            connection.CreatedUtc = _timeProvider.GetUtcNow().UtcDateTime;
        }

        var user = _httpContextAccessor.HttpContext?.User;

        if (user == null)
        {
            return;
        }

        connection.OwnerId ??= user.FindFirstValue(ClaimTypes.NameIdentifier);
        connection.Author ??= user.Identity?.Name;
    }

    private Task PopulateAsync(McpConnection connection, JsonNode data)
    {
        if (data is not JsonObject json)
        {
            return Task.CompletedTask;
        }

        var existingSource = connection.Source;

        json.TryUpdateTrimmedStringValue(nameof(McpConnection.DisplayText), value => connection.DisplayText = value);
        json.TryUpdateTrimmedStringValue(nameof(McpConnection.Source), value => connection.Source = value);
        json.TryUpdateTrimmedStringValue(nameof(McpConnection.OwnerId), value => connection.OwnerId = value);
        json.TryUpdateTrimmedStringValue(nameof(McpConnection.Author), value => connection.Author = value);

        if (json.TryGetDateTimeValue(nameof(McpConnection.CreatedUtc), out var createdUtc))
        {
            connection.CreatedUtc = createdUtc;
        }

        // Another transport reaches another server, so the tools accepted from the previous one have to be reviewed.
        if (!string.IsNullOrWhiteSpace(existingSource) &&
            !string.Equals(existingSource, connection.Source, StringComparison.Ordinal))
        {
            RemoveAcceptedTools(connection);
        }

        if (string.Equals(connection.Source, McpConstants.TransportTypes.Sse, StringComparison.Ordinal))
        {
            PopulateSseConnection(connection, json);
        }
        else if (string.Equals(connection.Source, McpConstants.TransportTypes.StdIo, StringComparison.Ordinal))
        {
            PopulateStdIoConnection(connection, json);
        }

        return Task.CompletedTask;
    }

    private void PopulateSseConnection(McpConnection connection, JsonObject json)
    {
        var metadataNode = GetMetadataNode<SseMcpConnectionMetadata>(json);

        // Settings the data gives replace the stored ones as a whole. Data without any, such as the update of an editor that
        // changed the connection itself or a recipe that only sets the title, leaves the stored ones as they are.
        if (!_sseSettingNames.Any(name => json.ContainsKey(name) || metadataNode?.ContainsKey(name) == true))
        {
            return;
        }

        var metadata = connection.GetOrCreate<SseMcpConnectionMetadata>();
        var protector = _dataProtectionProvider.CreateProtector(McpConstants.DataProtectionPurpose);
        var existingApiKey = metadata.ApiKey;
        var existingBasicPassword = metadata.BasicPassword;
        var existingOAuth2ClientSecret = metadata.OAuth2ClientSecret;
        var existingOAuth2PrivateKey = metadata.OAuth2PrivateKey;
        var existingCertificate = metadata.OAuth2ClientCertificate;
        var existingCertificatePassword = metadata.OAuth2ClientCertificatePassword;
        var existingHeaders = metadata.AdditionalHeaders;
        var existingTokenEndpoint = metadata.OAuth2TokenEndpoint;
        var existingEndpoint = metadata.Endpoint;

        if (json.TryGetUriValue(metadataNode, nameof(SseMcpConnectionMetadata.Endpoint), out var endpoint))
        {
            metadata.Endpoint = endpoint;
        }

        // A stored credential is reused when the data leaves it blank, but only for the server it was entered for: data
        // that moves the connection must not send it, or keep the tools accepted there, to another server.
        if (!McpServerAddress.IsSameServer(existingEndpoint, metadata.Endpoint))
        {
            existingApiKey = null;
            existingBasicPassword = null;
            existingOAuth2ClientSecret = null;
            existingOAuth2PrivateKey = null;
            existingCertificate = null;
            existingCertificatePassword = null;
            existingHeaders = null;
            RemoveAcceptedTools(connection);
        }

        if (json.TryGetEnumValue(metadataNode, nameof(SseMcpConnectionMetadata.AuthenticationType), out ClientAuthenticationType authenticationType))
        {
            metadata.AuthenticationType = authenticationType;
        }

        metadata.ApiKeyHeaderName = null;
        metadata.ApiKeyPrefix = null;
        metadata.ApiKey = null;
        metadata.BasicUsername = null;
        metadata.BasicPassword = null;
        metadata.OAuth2TokenEndpoint = null;
        metadata.OAuth2ClientId = null;
        metadata.OAuth2ClientSecret = null;
        metadata.OAuth2Scopes = null;
        metadata.OAuth2PrivateKey = null;
        metadata.OAuth2KeyId = null;
        metadata.OAuth2ClientCertificate = null;
        metadata.OAuth2ClientCertificatePassword = null;
        metadata.AdditionalHeaders = null;

        switch (metadata.AuthenticationType)
        {
            case ClientAuthenticationType.Anonymous:
                break;
            case ClientAuthenticationType.ApiKey:
                json.TryUpdateTrimmedStringValue(metadataNode, nameof(SseMcpConnectionMetadata.ApiKeyHeaderName), value => metadata.ApiKeyHeaderName = value);
                json.TryUpdateTrimmedStringValue(metadataNode, nameof(SseMcpConnectionMetadata.ApiKeyPrefix), value => metadata.ApiKeyPrefix = value);
                metadata.ApiKey = ProtectOrReuse(GetStringValue(json, metadataNode, nameof(SseMcpConnectionMetadata.ApiKey)), existingApiKey, protector);
                break;
            case ClientAuthenticationType.Basic:
                json.TryUpdateTrimmedStringValue(metadataNode, nameof(SseMcpConnectionMetadata.BasicUsername), value => metadata.BasicUsername = value);
                metadata.BasicPassword = ProtectOrReuse(GetStringValue(json, metadataNode, nameof(SseMcpConnectionMetadata.BasicPassword)), existingBasicPassword, protector);
                break;
            case ClientAuthenticationType.OAuth2ClientCredentials:
                PopulateOAuthCommon(metadata, json, metadataNode);
                metadata.OAuth2ClientSecret = ProtectOrReuse(GetStringValue(json, metadataNode, nameof(SseMcpConnectionMetadata.OAuth2ClientSecret)), ForTokenEndpoint(existingOAuth2ClientSecret), protector);
                break;
            case ClientAuthenticationType.OAuth2PrivateKeyJwt:
                PopulateOAuthCommon(metadata, json, metadataNode);
                json.TryUpdateTrimmedStringValue(metadataNode, nameof(SseMcpConnectionMetadata.OAuth2KeyId), value => metadata.OAuth2KeyId = value);
                metadata.OAuth2PrivateKey = ProtectOrReuse(GetStringValue(json, metadataNode, nameof(SseMcpConnectionMetadata.OAuth2PrivateKey)), ForTokenEndpoint(existingOAuth2PrivateKey), protector);
                break;
            case ClientAuthenticationType.OAuth2Mtls:
                PopulateOAuthCommon(metadata, json, metadataNode);
                metadata.OAuth2ClientCertificate = ProtectOrReuse(GetStringValue(json, metadataNode, nameof(SseMcpConnectionMetadata.OAuth2ClientCertificate)), ForTokenEndpoint(existingCertificate), protector);
                metadata.OAuth2ClientCertificatePassword = ProtectOrReuse(GetStringValue(json, metadataNode, nameof(SseMcpConnectionMetadata.OAuth2ClientCertificatePassword)), ForTokenEndpoint(existingCertificatePassword), protector);
                break;
            case ClientAuthenticationType.CustomHeaders:
                if (json.TryGetDictionaryValue(metadataNode, nameof(SseMcpConnectionMetadata.AdditionalHeaders), out var headers))
                {
                    metadata.AdditionalHeaders = KeepBlankValues(headers, existingHeaders);
                }

                break;
        }

        connection.Put(metadata);

        string ForTokenEndpoint(string existingValue)
        {
            return McpServerAddress.IsSameServer(existingTokenEndpoint, metadata.OAuth2TokenEndpoint) ? existingValue : null;
        }
    }

    private static void PopulateStdIoConnection(McpConnection connection, JsonObject json)
    {
        var metadataNode = GetMetadataNode<StdioMcpConnectionMetadata>(json);
        var metadata = connection.GetOrCreate<StdioMcpConnectionMetadata>();
        var existing = new StdioMcpConnectionMetadata
        {
            Command = metadata.Command,
            Arguments = metadata.Arguments,
            WorkingDirectory = metadata.WorkingDirectory,
            EnvironmentVariables = metadata.EnvironmentVariables,
        };

        json.TryUpdateTrimmedStringValue(metadataNode, nameof(StdioMcpConnectionMetadata.Command), value => metadata.Command = value);
        json.TryUpdateTrimmedStringValue(metadataNode, nameof(StdioMcpConnectionMetadata.WorkingDirectory), value => metadata.WorkingDirectory = value);

        if (json.TryGetStringArrayValue(metadataNode, nameof(StdioMcpConnectionMetadata.Arguments), out var arguments))
        {
            metadata.Arguments = arguments;
        }

        // The stored variables may hold a credential of the program they were entered for. Whoever sets another command may
        // not know it, so that program does not get them; other arguments of the same command are still its own.
        if (!string.IsNullOrWhiteSpace(existing.Command) &&
            !string.Equals(existing.Command.Trim(), metadata.Command?.Trim(), StringComparison.Ordinal))
        {
            metadata.EnvironmentVariables = [];
        }

        if (json.TryGetDictionaryValue(metadataNode, nameof(StdioMcpConnectionMetadata.EnvironmentVariables), out var environmentVariables))
        {
            metadata.EnvironmentVariables = KeepBlankValues(environmentVariables, metadata.EnvironmentVariables);
        }

        // The tools were accepted from the program the connection started before; those of another one have to be reviewed.
        if (!string.IsNullOrWhiteSpace(existing.Command) && !existing.StartsSameProgram(metadata))
        {
            RemoveAcceptedTools(connection);
        }

        connection.Put(metadata);
    }

    private async Task ValidateSseConnectionAsync(McpConnection connection, ValidationResultDetails result, CancellationToken cancellationToken)
    {
        var metadata = connection.GetOrCreate<SseMcpConnectionMetadata>();

        if (metadata.Endpoint == null)
        {
            result.Fail(new ValidationResult("Endpoint is required.", [nameof(SseMcpConnectionMetadata.Endpoint)]));
        }

        switch (metadata.AuthenticationType)
        {
            case ClientAuthenticationType.ApiKey:
                if (!await HasCredentialAsync(connection, nameof(metadata.ApiKey), metadata.ApiKey, cancellationToken))
                {
                    result.Fail(new ValidationResult("API key is required.", [nameof(SseMcpConnectionMetadata.ApiKey)]));
                }

                break;
            case ClientAuthenticationType.Basic:
                if (string.IsNullOrWhiteSpace(metadata.BasicUsername))
                {
                    result.Fail(new ValidationResult("Basic username is required.", [nameof(SseMcpConnectionMetadata.BasicUsername)]));
                }

                if (!await HasCredentialAsync(connection, nameof(metadata.BasicPassword), metadata.BasicPassword, cancellationToken))
                {
                    result.Fail(new ValidationResult("Basic password is required.", [nameof(SseMcpConnectionMetadata.BasicPassword)]));
                }

                break;
            case ClientAuthenticationType.OAuth2ClientCredentials:
                ValidateOAuthCommon(metadata, result);

                if (!await HasCredentialAsync(connection, nameof(metadata.OAuth2ClientSecret), metadata.OAuth2ClientSecret, cancellationToken))
                {
                    result.Fail(new ValidationResult("OAuth2 client secret is required.", [nameof(SseMcpConnectionMetadata.OAuth2ClientSecret)]));
                }

                break;
            case ClientAuthenticationType.OAuth2PrivateKeyJwt:
                ValidateOAuthCommon(metadata, result);

                if (!await HasCredentialAsync(connection, nameof(metadata.OAuth2PrivateKey), metadata.OAuth2PrivateKey, cancellationToken))
                {
                    result.Fail(new ValidationResult("OAuth2 private key is required.", [nameof(SseMcpConnectionMetadata.OAuth2PrivateKey)]));
                }

                break;
            case ClientAuthenticationType.OAuth2Mtls:
                ValidateOAuthCommon(metadata, result);

                if (!await HasCredentialAsync(connection, nameof(metadata.OAuth2ClientCertificate), metadata.OAuth2ClientCertificate, cancellationToken))
                {
                    result.Fail(new ValidationResult("OAuth2 client certificate is required.", [nameof(SseMcpConnectionMetadata.OAuth2ClientCertificate)]));
                }

                break;
            default:
                break;
        }
    }

    private ValueTask<bool> HasCredentialAsync(McpConnection connection, string name, string storedValue, CancellationToken cancellationToken)
    {
        return _credentialReader.HasCredentialAsync(
            new CredentialContext(connection, name, storedValue, McpConstants.DataProtectionPurpose),
            cancellationToken);
    }

    private static void ValidateStdIoConnection(McpConnection connection, ValidationResultDetails result)
    {
        var metadata = connection.GetOrCreate<StdioMcpConnectionMetadata>();

        if (string.IsNullOrWhiteSpace(metadata.Command))
        {
            result.Fail(new ValidationResult("Command is required.", [nameof(StdioMcpConnectionMetadata.Command)]));
        }
    }

    private static void ValidateOAuthCommon(SseMcpConnectionMetadata metadata, ValidationResultDetails result)
    {
        if (string.IsNullOrWhiteSpace(metadata.OAuth2TokenEndpoint))
        {
            result.Fail(new ValidationResult("OAuth2 token endpoint is required.", [nameof(SseMcpConnectionMetadata.OAuth2TokenEndpoint)]));
        }

        if (string.IsNullOrWhiteSpace(metadata.OAuth2ClientId))
        {
            result.Fail(new ValidationResult("OAuth2 client ID is required.", [nameof(SseMcpConnectionMetadata.OAuth2ClientId)]));
        }
    }

    private static void PopulateOAuthCommon(
        SseMcpConnectionMetadata metadata,
        JsonObject json,
        JsonObject metadataNode)
    {
        json.TryUpdateTrimmedStringValue(metadataNode, nameof(SseMcpConnectionMetadata.OAuth2TokenEndpoint), value => metadata.OAuth2TokenEndpoint = value);
        json.TryUpdateTrimmedStringValue(metadataNode, nameof(SseMcpConnectionMetadata.OAuth2ClientId), value => metadata.OAuth2ClientId = value);
        json.TryUpdateTrimmedStringValue(metadataNode, nameof(SseMcpConnectionMetadata.OAuth2Scopes), value => metadata.OAuth2Scopes = value);
    }

    private static JsonObject GetMetadataNode<TMetadata>(JsonObject json)
    {
        if (!json.TryGetObjectValue(nameof(McpConnection.Properties), out var propertiesNode) || propertiesNode is null)
        {
            return null;
        }

        _ = propertiesNode.TryGetObjectValue(typeof(TMetadata).Name, out var metadataNode);

        return metadataNode;
    }

    private static string GetStringValue(JsonObject json, JsonObject metadataNode, string propertyName)
    {
        return json.TryGetTrimmedStringValue(metadataNode, propertyName, out var value) ? value : null;
    }

    private static void RemoveAcceptedTools(McpConnection connection)
    {
        connection.Properties?.Remove(nameof(McpConnectionToolPins));
    }

    // An export writes only the names of headers and environment variables, because their values may be tokens. A blank
    // value keeps the stored one, as a blank credential does.
    private static Dictionary<string, string> KeepBlankValues(Dictionary<string, string> values, Dictionary<string, string> existingValues)
    {
        if (values is null || existingValues is null)
        {
            return values;
        }

        foreach (var name in values.Where(value => string.IsNullOrWhiteSpace(value.Value)).Select(value => value.Key).ToArray())
        {
            if (existingValues.TryGetValue(name, out var existingValue))
            {
                values[name] = existingValue;
            }
        }

        return values;
    }

    private static string ProtectOrReuse(string newValue, string existingValue, IDataProtector protector)
    {
        return string.IsNullOrWhiteSpace(newValue)
            ? existingValue
            : protector.Protect(newValue);
    }
}
