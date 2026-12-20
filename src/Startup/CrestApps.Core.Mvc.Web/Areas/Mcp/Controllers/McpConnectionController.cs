using System.Text.Json;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Mvc.Web.Areas.Mcp.ViewModels;
using CrestApps.Core.Services;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace CrestApps.Core.Mvc.Web.Areas.Mcp.Controllers;

[Area("Mcp")]
[Authorize(Policy = "Admin")]
public sealed class McpConnectionController : Controller
{
    private enum McpTransportKind
    {
        Sse,
        StdIo,
    }

    private static readonly JsonSerializerOptions _indentedJsonOptions = new()
    {
        WriteIndented = true
    };
    private readonly ICatalog<McpConnection> _catalog;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly TimeProvider _timeProvider;
    private readonly IMcpServerMetadataCacheProvider _metadataProvider;
    private readonly IMcpToolPinService _pinService;

    public McpConnectionController(
        ICatalog<McpConnection> catalog,
        IDataProtectionProvider dataProtectionProvider,
        TimeProvider timeProvider,
        IMcpServerMetadataCacheProvider metadataProvider,
        IMcpToolPinService pinService)
    {
        _catalog = catalog;
        _dataProtectionProvider = dataProtectionProvider;
        _timeProvider = timeProvider;
        _metadataProvider = metadataProvider;
        _pinService = pinService;
    }

    public async Task<IActionResult> Index()
    {
        var items = (await _catalog.GetAllAsync())
            .OrderBy(connection => connection.DisplayText, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return View(items);
    }

    public IActionResult Create()
    {
        return View(new McpConnectionViewModel());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(McpConnectionViewModel model)
    {
        Validate(model, false);
        if (!ModelState.IsValid)
        {
            return View(model);
        }

        var connection = new McpConnection
        {
            ItemId = UniqueId.GenerateId(),
            CreatedUtc = _timeProvider.GetUtcNow().UtcDateTime,
        };

        Apply(model, connection);

        await _catalog.CreateAsync(connection);

        // A connection offers no tools until they are accepted, so creating one opens its tools page.
        return RedirectToAction(nameof(Tools), new { id = connection.ItemId });
    }

    public async Task<IActionResult> Edit(string id)
    {
        var connection = await _catalog.FindByIdAsync(id);

        if (connection == null)
        {
            return NotFound();
        }

        return View(ToViewModel(connection));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(McpConnectionViewModel model)
    {
        var connection = await _catalog.FindByIdAsync(model.ItemId);

        if (connection == null)
        {
            return NotFound();
        }

        Validate(model, true);

        if (!ModelState.IsValid)
        {
            return View(model);
        }

        Apply(model, connection);

        await _catalog.UpdateAsync(connection);

        return RedirectToAction(nameof(Index));
    }

    /// <summary>
    /// Shows what the connection's server lists now, compared with the accepted tools. Only accepted tools are offered to
    /// the AI, exactly as they were accepted.
    /// </summary>
    public async Task<IActionResult> Tools(string id)
    {
        var connection = await _catalog.FindByIdAsync(id);

        if (connection == null)
        {
            return NotFound();
        }

        var changes = await McpToolReview.GetChangesAsync(_metadataProvider, _pinService, connection);
        var capabilities = await _metadataProvider.GetCapabilitiesAsync(connection);

        return View(new McpConnectionToolsViewModel
        {
            ItemId = connection.ItemId,
            DisplayText = connection.DisplayText,
            IsHealthy = capabilities?.IsHealthy ?? false,
            Changes = changes,
        });
    }

    /// <summary>
    /// Accepts the selected tools as the page showed them, or revokes them.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Tools(string id, string decision, string[] selected)
    {
        var connection = await _catalog.FindByIdAsync(id);

        if (connection == null)
        {
            return NotFound();
        }

        var count = string.Equals(decision, "revoke", StringComparison.Ordinal)
            ? await McpToolReview.RevokeAsync(_pinService, connection, selected, HttpContext.RequestAborted)
            : await McpToolReview.AcceptAsync(_metadataProvider, _pinService, connection, selected, HttpContext.RequestAborted);

        if (count == 0)
        {
            TempData["ErrorMessage"] = "Select the tools first.";
        }
        else
        {
            // The pin service saved the connection.
            TempData["SuccessMessage"] = string.Equals(decision, "revoke", StringComparison.Ordinal)
                ? $"{count} tool(s) revoked."
                : $"{count} tool(s) accepted.";
        }

        return RedirectToAction(nameof(Tools), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(string id)
    {
        var connection = await _catalog.FindByIdAsync(id);

        if (connection == null)
        {
            return NotFound();
        }

        await _catalog.DeleteAsync(connection);

        return RedirectToAction(nameof(Index));
    }

    private void Validate(McpConnectionViewModel model, bool isEditing)
    {
        if (string.IsNullOrWhiteSpace(model.DisplayText))
        {
            ModelState.AddModelError(nameof(model.DisplayText), "Display text is required.");
        }

        if (!TryResolveTransportKind(model.Source, out var transportKind))
        {
            ModelState.AddModelError(nameof(model.Source), "Connection type is not supported.");

            return;
        }

        switch (transportKind)
        {
            case McpTransportKind.Sse:
                ValidateSseTransport(model, isEditing);
                break;
            case McpTransportKind.StdIo:
                ValidateStdIoTransport(model);
                break;
            default:
                break;
        }
    }

    private void ValidateSseTransport(McpConnectionViewModel model, bool isEditing)
    {
        if (string.IsNullOrWhiteSpace(model.Endpoint))
        {
            ModelState.AddModelError(nameof(model.Endpoint), "Endpoint is required.");
        }
        else if (!Uri.TryCreate(model.Endpoint, UriKind.Absolute, out _))
        {
            ModelState.AddModelError(nameof(model.Endpoint), "Endpoint must be a valid absolute URL.");
        }

        if (!Enum.IsDefined(model.AuthenticationType))
        {
            ModelState.AddModelError(nameof(model.AuthenticationType), "Authentication type is not supported.");

            return;
        }

        switch (model.AuthenticationType)
        {
            case ClientAuthenticationType.ApiKey:
                if ((!isEditing || !model.HasApiKey) && string.IsNullOrWhiteSpace(model.ApiKey))
                {
                    ModelState.AddModelError(nameof(model.ApiKey), "API key is required.");
                }

                break;
            case ClientAuthenticationType.Basic:
                if (string.IsNullOrWhiteSpace(model.BasicUsername))
                {
                    ModelState.AddModelError(nameof(model.BasicUsername), "Username is required.");
                }

                if ((!isEditing || !model.HasBasicPassword) && string.IsNullOrWhiteSpace(model.BasicPassword))
                {
                    ModelState.AddModelError(nameof(model.BasicPassword), "Password is required.");
                }

                break;
            case ClientAuthenticationType.OAuth2ClientCredentials:
                ValidateOAuth2Common(model);
                if ((!isEditing || !model.HasOAuth2ClientSecret) && string.IsNullOrWhiteSpace(model.OAuth2ClientSecret))
                {
                    ModelState.AddModelError(nameof(model.OAuth2ClientSecret), "Client secret is required.");
                }

                break;
            case ClientAuthenticationType.OAuth2PrivateKeyJwt:
                ValidateOAuth2Common(model);
                if ((!isEditing || !model.HasOAuth2PrivateKey) && string.IsNullOrWhiteSpace(model.OAuth2PrivateKey))
                {
                    ModelState.AddModelError(nameof(model.OAuth2PrivateKey), "Private key is required.");
                }

                break;
            case ClientAuthenticationType.OAuth2Mtls:
                ValidateOAuth2Common(model);
                if ((!isEditing || !model.HasOAuth2ClientCertificate) && string.IsNullOrWhiteSpace(model.OAuth2ClientCertificate))
                {
                    ModelState.AddModelError(nameof(model.OAuth2ClientCertificate), "Client certificate is required.");
                }

                break;
            case ClientAuthenticationType.CustomHeaders:
                if (!string.IsNullOrWhiteSpace(model.AdditionalHeaders))
                {
                    try
                    {
                        _ = JsonSerializer.Deserialize<Dictionary<string, string>>(model.AdditionalHeaders);
                    }
                    catch (JsonException)
                    {
                        ModelState.AddModelError(nameof(model.AdditionalHeaders), "Additional headers must be valid JSON.");
                    }
                }

                break;
        }
    }

    private void ValidateStdIoTransport(McpConnectionViewModel model)
    {
        if (string.IsNullOrWhiteSpace(model.Command))
        {
            ModelState.AddModelError(nameof(model.Command), "Command is required.");
        }

        ValidateJsonArray(model.Arguments, nameof(model.Arguments), "Arguments must be a valid JSON string array.");
        ValidateJsonObject(model.EnvironmentVariables, nameof(model.EnvironmentVariables), "Environment variables must be valid JSON.");
    }

    private static bool TryResolveTransportKind(string source, out McpTransportKind transportKind)
    {
        if (string.Equals(source, McpConstants.TransportTypes.Sse, StringComparison.Ordinal))
        {
            transportKind = McpTransportKind.Sse;

            return true;
        }

        if (string.Equals(source, McpConstants.TransportTypes.StdIo, StringComparison.Ordinal))
        {
            transportKind = McpTransportKind.StdIo;

            return true;
        }

        transportKind = default;

        return false;
    }

    private static string GetTransportSource(McpTransportKind transportKind)
    {
        return transportKind switch
        {
            McpTransportKind.Sse => McpConstants.TransportTypes.Sse,
            McpTransportKind.StdIo => McpConstants.TransportTypes.StdIo,
            _ => throw new InvalidOperationException("Connection type is not supported."),
        };
    }

    private static McpTransportKind ResolveTransportKind(string source)
    {
        return TryResolveTransportKind(source, out var transportKind) ? transportKind : throw new InvalidOperationException("Connection type is not supported.");
    }

    private void Apply(McpConnectionViewModel model, McpConnection connection)
    {
        var transportKind = ResolveTransportKind(model.Source);
        connection.DisplayText = model.DisplayText.Trim();
        connection.Source = GetTransportSource(transportKind);
        switch (transportKind)
        {
            case McpTransportKind.Sse:
                ApplySseTransport(model, connection);
                break;
            case McpTransportKind.StdIo:
                ApplyStdIoTransport(model, connection);
                break;
        }
    }

    private void ApplySseTransport(McpConnectionViewModel model, McpConnection connection)
    {
        if (!Enum.IsDefined(model.AuthenticationType))
        {
            throw new InvalidOperationException("Authentication type is not supported.");
        }

        var metadata = connection.GetOrCreate<SseMcpConnectionMetadata>();
        var protector = _dataProtectionProvider.CreateProtector(McpConstants.DataProtectionPurpose);
        var existingApiKey = metadata.ApiKey;
        var existingBasicPassword = metadata.BasicPassword;
        var existingOAuth2ClientSecret = metadata.OAuth2ClientSecret;
        var existingOAuth2PrivateKey = metadata.OAuth2PrivateKey;
        var existingCertificate = metadata.OAuth2ClientCertificate;
        var existingCertificatePassword = metadata.OAuth2ClientCertificatePassword;
        metadata.Endpoint = Uri.TryCreate(model.Endpoint, UriKind.Absolute, out var endpoint) ? endpoint : null;
        metadata.AuthenticationType = model.AuthenticationType;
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

        switch (model.AuthenticationType)
        {
            case ClientAuthenticationType.Anonymous:
                break;
            case ClientAuthenticationType.ApiKey:
                metadata.ApiKeyHeaderName = model.ApiKeyHeaderName?.Trim();
                metadata.ApiKeyPrefix = model.ApiKeyPrefix?.Trim();
                metadata.ApiKey = ProtectOrReuse(model.ApiKey, existingApiKey, protector);
                break;
            case ClientAuthenticationType.Basic:
                metadata.BasicUsername = model.BasicUsername?.Trim();
                metadata.BasicPassword = ProtectOrReuse(model.BasicPassword, existingBasicPassword, protector);
                break;
            case ClientAuthenticationType.OAuth2ClientCredentials:
                PopulateOAuthCommon(model, metadata);
                metadata.OAuth2ClientSecret = ProtectOrReuse(model.OAuth2ClientSecret, existingOAuth2ClientSecret, protector);
                break;
            case ClientAuthenticationType.OAuth2PrivateKeyJwt:
                PopulateOAuthCommon(model, metadata);
                metadata.OAuth2KeyId = model.OAuth2KeyId?.Trim();
                metadata.OAuth2PrivateKey = ProtectOrReuse(model.OAuth2PrivateKey, existingOAuth2PrivateKey, protector);
                break;
            case ClientAuthenticationType.OAuth2Mtls:
                PopulateOAuthCommon(model, metadata);
                metadata.OAuth2ClientCertificate = ProtectOrReuse(model.OAuth2ClientCertificate, existingCertificate, protector);
                metadata.OAuth2ClientCertificatePassword = ProtectOrReuse(model.OAuth2ClientCertificatePassword, existingCertificatePassword, protector);
                break;
            case ClientAuthenticationType.CustomHeaders:
                metadata.AdditionalHeaders = string.IsNullOrWhiteSpace(model.AdditionalHeaders) ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(model.AdditionalHeaders) ?? [];
                break;
        }

        connection.Put(metadata);
    }

    private static void ApplyStdIoTransport(McpConnectionViewModel model, McpConnection connection)
    {
        connection.Alter<StdioMcpConnectionMetadata>(metadata =>
        {
            metadata.Command = model.Command?.Trim();
            metadata.Arguments = string.IsNullOrWhiteSpace(model.Arguments) ? [] : JsonSerializer.Deserialize<string[]>(model.Arguments) ?? [];
            metadata.WorkingDirectory = model.WorkingDirectory?.Trim();
            metadata.EnvironmentVariables = string.IsNullOrWhiteSpace(model.EnvironmentVariables) ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(model.EnvironmentVariables) ?? [];
        });
    }

    private void ValidateOAuth2Common(McpConnectionViewModel model)
    {
        if (string.IsNullOrWhiteSpace(model.OAuth2TokenEndpoint))
        {
            ModelState.AddModelError(nameof(model.OAuth2TokenEndpoint), "Token endpoint is required.");
        }
        else if (!Uri.TryCreate(model.OAuth2TokenEndpoint, UriKind.Absolute, out _))
        {
            ModelState.AddModelError(nameof(model.OAuth2TokenEndpoint), "Token endpoint must be a valid absolute URL.");
        }

        if (string.IsNullOrWhiteSpace(model.OAuth2ClientId))
        {
            ModelState.AddModelError(nameof(model.OAuth2ClientId), "Client ID is required.");
        }
    }

    private void ValidateJsonArray(string value, string fieldName, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            _ = JsonSerializer.Deserialize<string[]>(value);
        }
        catch (JsonException)
        {
            ModelState.AddModelError(fieldName, message);
        }
    }

    private void ValidateJsonObject(string value, string fieldName, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            _ = JsonSerializer.Deserialize<Dictionary<string, string>>(value);
        }
        catch (JsonException)
        {
            ModelState.AddModelError(fieldName, message);
        }
    }

    private static void PopulateOAuthCommon(McpConnectionViewModel model, SseMcpConnectionMetadata metadata)
    {
        metadata.OAuth2TokenEndpoint = model.OAuth2TokenEndpoint?.Trim();
        metadata.OAuth2ClientId = model.OAuth2ClientId?.Trim();
        metadata.OAuth2Scopes = model.OAuth2Scopes?.Trim();
    }

    private static string ProtectOrReuse(string newValue, string existingValue, IDataProtector protector)
    {
        return string.IsNullOrWhiteSpace(newValue) ? existingValue : protector.Protect(newValue);
    }

    private static McpConnectionViewModel ToViewModel(McpConnection connection)
    {
        var model = new McpConnectionViewModel
        {
            ItemId = connection.ItemId,
            DisplayText = connection.DisplayText,
            Source = connection.Source,
        };
        if (connection.Source == McpConstants.TransportTypes.Sse)
        {
            if (connection.TryGet<SseMcpConnectionMetadata>(out var sseMetadata))
            {
                model.Endpoint = sseMetadata.Endpoint?.ToString();
                model.AuthenticationType = sseMetadata.AuthenticationType;
                model.ApiKeyHeaderName = sseMetadata.ApiKeyHeaderName;
                model.ApiKeyPrefix = sseMetadata.ApiKeyPrefix;
                model.HasApiKey = !string.IsNullOrEmpty(sseMetadata.ApiKey);
                model.BasicUsername = sseMetadata.BasicUsername;
                model.HasBasicPassword = !string.IsNullOrEmpty(sseMetadata.BasicPassword);
                model.OAuth2TokenEndpoint = sseMetadata.OAuth2TokenEndpoint;
                model.OAuth2ClientId = sseMetadata.OAuth2ClientId;
                model.OAuth2Scopes = sseMetadata.OAuth2Scopes;
                model.HasOAuth2ClientSecret = !string.IsNullOrEmpty(sseMetadata.OAuth2ClientSecret);
                model.OAuth2KeyId = sseMetadata.OAuth2KeyId;
                model.HasOAuth2PrivateKey = !string.IsNullOrEmpty(sseMetadata.OAuth2PrivateKey);
                model.HasOAuth2ClientCertificate = !string.IsNullOrEmpty(sseMetadata.OAuth2ClientCertificate);
                model.HasOAuth2ClientCertificatePassword = !string.IsNullOrEmpty(sseMetadata.OAuth2ClientCertificatePassword);
                model.AdditionalHeaders = sseMetadata.AdditionalHeaders is not null ? JsonSerializer.Serialize(sseMetadata.AdditionalHeaders, _indentedJsonOptions) : "{}";
            }
        }
        else
        {
            if (connection.TryGet<StdioMcpConnectionMetadata>(out var stdioMetadata))
            {
                model.Command = stdioMetadata.Command;
                model.Arguments = stdioMetadata.Arguments is { Length: > 0 } ? JsonSerializer.Serialize(stdioMetadata.Arguments, _indentedJsonOptions) : "[]";
                model.WorkingDirectory = stdioMetadata.WorkingDirectory;
                model.EnvironmentVariables = stdioMetadata.EnvironmentVariables is { Count: > 0 } ? JsonSerializer.Serialize(stdioMetadata.EnvironmentVariables, _indentedJsonOptions) : "{}";
            }
        }

        return model;
    }
}
