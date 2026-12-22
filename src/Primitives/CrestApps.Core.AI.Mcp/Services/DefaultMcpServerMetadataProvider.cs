using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrestApps.Core.AI.Mcp.Models;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Mcp.Services;

internal sealed class DefaultMcpServerMetadataProvider : IMcpServerMetadataCacheProvider
{
    private static readonly JsonSerializerOptions _serializerOptions = new(JsonSerializerDefaults.Web);
    private const string CacheKeyPrefix = "McpServerCapabilities_";

    /// <summary>
    /// The longest a listing whose server did not answer is cached, so the server is asked again soon instead of its tools
    /// staying unknown for the whole cache duration.
    /// </summary>
    internal static readonly TimeSpan UnhealthyCacheDuration = TimeSpan.FromMinutes(1);

    private readonly McpService _mcpService;
    private readonly IDistributedCache _cache;
    private readonly IMcpCapabilityEmbeddingCacheProvider _embeddingCache;
    private readonly TimeProvider _timeProvider;
    private readonly McpMetadataCacheOptions _cacheOptions;
    private readonly ILogger<DefaultMcpServerMetadataProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMcpServerMetadataProvider"/> class.
    /// </summary>
    /// <param name="mcpService">The mcp service.</param>
    /// <param name="cache">The cache.</param>
    /// <param name="embeddingCache">The embedding cache.</param>
    /// <param name="cacheOptions">The cache options.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    public DefaultMcpServerMetadataProvider(
        McpService mcpService,
        IDistributedCache cache,
        IMcpCapabilityEmbeddingCacheProvider embeddingCache,
        IOptions<McpMetadataCacheOptions> cacheOptions,
        TimeProvider timeProvider,
        ILogger<DefaultMcpServerMetadataProvider> logger)
    {
        _mcpService = mcpService;
        _cache = cache;
        _embeddingCache = embeddingCache;
        _timeProvider = timeProvider;
        _cacheOptions = cacheOptions.Value;
        _logger = logger;
    }

    /// <summary>
    /// Gets capabilities.
    /// </summary>
    /// <param name="connection">The connection.</param>
    public async Task<McpServerCapabilities> GetCapabilitiesAsync(McpConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var cacheKey = CacheKeyPrefix + connection.ItemId;
        var fingerprint = GetFingerprint(connection);
        var cached = await TryGetCachedCapabilitiesAsync(cacheKey);

        // A listing cached for the connection before it was pointed at another server is not used.
        if (cached is not null && string.Equals(cached.ConnectionFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return cached;
        }

        if (cached is not null)
        {
            _embeddingCache.Invalidate(connection.ItemId);
        }

        var capabilities = await FetchCapabilitiesAsync(connection);

        if (capabilities is not null)
        {
            capabilities.ConnectionFingerprint = fingerprint;
            await CacheCapabilitiesAsync(cacheKey, capabilities);
        }

        return capabilities;
    }

    /// <summary>
    /// Invalidates the operation.
    /// </summary>
    /// <param name="connectionId">The connection id.</param>
    public async Task InvalidateAsync(string connectionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);

        await _cache.RemoveAsync(CacheKeyPrefix + connectionId);
        _embeddingCache.Invalidate(connectionId);
    }

    private async Task<McpServerCapabilities> TryGetCachedCapabilitiesAsync(string cacheKey)
    {
        try
        {
            var cachedBytes = await _cache.GetAsync(cacheKey);

            if (cachedBytes is null || cachedBytes.Length == 0)
            {
                return null;
            }

            return JsonSerializer.Deserialize<McpServerCapabilities>(cachedBytes, _serializerOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read MCP server metadata cache entry '{CacheKey}'.", cacheKey);

            return null;
        }
    }

    private async Task CacheCapabilitiesAsync(string cacheKey, McpServerCapabilities capabilities)
    {
        try
        {
            var cacheEntryOptions = new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = GetCacheDuration(capabilities, _cacheOptions),
            };

            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(capabilities, _serializerOptions);
            await _cache.SetAsync(cacheKey, jsonBytes, cacheEntryOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cache MCP server metadata for '{CacheKey}'.", cacheKey);
        }
    }

    /// <summary>
    /// Gets the fingerprint of the server a connection reaches: its transport, its endpoint, or its command, arguments
    /// and folder. Credentials are not part of it.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The fingerprint.</returns>
    internal static string GetFingerprint(McpConnection connection)
    {
        var text = new StringBuilder(connection.Source ?? string.Empty);

        if (connection.TryGet<SseMcpConnectionMetadata>(out var sse))
        {
            text.Append('\n').Append(sse.Endpoint?.AbsoluteUri);
        }

        if (connection.TryGet<StdioMcpConnectionMetadata>(out var stdio))
        {
            text.Append('\n').Append(stdio.Command)
                .Append('\n').Append(string.Join('\u001F', stdio.Arguments ?? []))
                .Append('\n').Append(stdio.WorkingDirectory);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 16);
    }

    /// <summary>
    /// Gets how long a listing is cached: the configured duration when the server answered, and at most
    /// <see cref="UnhealthyCacheDuration"/> when it did not.
    /// </summary>
    /// <param name="capabilities">The listing.</param>
    /// <param name="options">The cache options.</param>
    /// <returns>The duration.</returns>
    internal static TimeSpan GetCacheDuration(McpServerCapabilities capabilities, McpMetadataCacheOptions options)
    {
        var duration = options.GetCacheDuration();

        return capabilities.IsHealthy || duration <= UnhealthyCacheDuration
            ? duration
            : UnhealthyCacheDuration;
    }

    private async Task<McpServerCapabilities> FetchCapabilitiesAsync(McpConnection connection)
    {
        var capabilities = new McpServerCapabilities
        {
            ConnectionId = connection.ItemId,
            ConnectionDisplayText = connection.DisplayText,
            FetchedUtc = _timeProvider.GetUtcNow().UtcDateTime,
        };

        try
        {
            var client = await _mcpService.GetOrCreateClientAsync(connection);

            if (client is null)
            {
                capabilities.IsHealthy = false;

                return capabilities;
            }

            await using var lease = new McpClientLease(client, connection.ItemId, _logger);

            var tools = new List<McpServerCapability>();
            var prompts = new List<McpServerCapability>();
            var resources = new List<McpServerCapability>();
            var resourceTemplates = new List<McpServerCapability>();
            var toolsAnswered = true;

            try
            {
                foreach (var tool in await client.ListToolsAsync())
                {
                    tools.Add(new McpServerCapability
                    {
                        Name = tool.Name,
                        Description = tool.Description,
                        InputSchema = tool.JsonSchema is JsonElement schema ? schema : null,
                    });
                }
            }
            catch (Exception ex)
            {
                // A server that declares tools but cannot list them did not answer about them; one that declares none has none.
                toolsAnswered = client.ServerCapabilities?.Tools is null;

                _logger.LogWarning(ex, "Failed to list tools for MCP connection '{ConnectionId}'.", connection.ItemId);
            }

            try
            {
                foreach (var prompt in await client.ListPromptsAsync())
                {
                    prompts.Add(new McpServerCapability
                    {
                        Name = prompt.Name,
                        Description = prompt.Description,
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to list prompts for MCP connection '{ConnectionId}'.", connection.ItemId);
            }

            try
            {
                foreach (var resource in await client.ListResourcesAsync())
                {
                    resources.Add(new McpServerCapability
                    {
                        Name = resource.Name,
                        Description = resource.Description,
                        MimeType = resource.MimeType,
                        Uri = resource.Uri,
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to list resources for MCP connection '{ConnectionId}'.", connection.ItemId);
            }

            try
            {
                foreach (var template in await client.ListResourceTemplatesAsync())
                {
                    resourceTemplates.Add(new McpServerCapability
                    {
                        Name = template.Name,
                        Description = template.Description,
                        MimeType = template.MimeType,
                        UriTemplate = template.UriTemplate,
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to list resource templates for MCP connection '{ConnectionId}'.", connection.ItemId);
            }

            capabilities.Tools = tools;
            capabilities.Prompts = prompts;
            capabilities.Resources = resources;
            capabilities.ResourceTemplates = resourceTemplates;

            // An empty listing of a server that could not list its tools would read as every accepted tool removed.
            capabilities.IsHealthy = toolsAnswered;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to fetch capabilities for MCP connection '{ConnectionId}' ('{ConnectionName}').",
                connection.ItemId,
                connection.DisplayText);

            capabilities.IsHealthy = false;
        }

        return capabilities;
    }
}
