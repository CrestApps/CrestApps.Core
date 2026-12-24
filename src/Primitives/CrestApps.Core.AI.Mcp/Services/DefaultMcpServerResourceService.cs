using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using McpServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Represents the default MCP Server Resource Service.
/// </summary>
public sealed class DefaultMcpServerResourceService : IMcpServerResourceService
{
    private readonly ISourceCatalog<McpResource> _catalog;
    private readonly IEnumerable<IMcpResourceProvider> _resourceProviders;
    private readonly IEnumerable<McpServerResource> _sdkResources;
    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMcpServerResourceService"/> class.
    /// </summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="resourceProviders">The resource providers.</param>
    /// <param name="sdkResources">The sdk resources.</param>
    /// <param name="services">The services of the request, which hold the server's settings and the access gate. Without them nothing is exposed.</param>
    public DefaultMcpServerResourceService(
        ISourceCatalog<McpResource> catalog,
        IEnumerable<IMcpResourceProvider> resourceProviders,
        IEnumerable<McpServerResource> sdkResources,
        IServiceProvider services = null)
    {
        _services = services;
        _catalog = catalog;
        _resourceProviders = resourceProviders;
        _sdkResources = sdkResources;
    }

    /// <summary>
    /// Lists the operation.
    /// </summary>
    public async Task<IList<Resource>> ListAsync()
    {
        return (await GetAllResourcesAsync()).Where(resource => resource.Uri is null || !McpResourceUri.IsTemplate(resource.Uri)).ToList();
    }

    /// <summary>
    /// Lists templates.
    /// </summary>
    public async Task<IList<ResourceTemplate>> ListTemplatesAsync()
    {
        var templates = new List<ResourceTemplate>();
        foreach (var resource in await GetAllResourcesAsync())
        {
            if (resource.Uri is not null && McpResourceUri.IsTemplate(resource.Uri))
            {
                templates.Add(new ResourceTemplate { Name = resource.Name, UriTemplate = resource.Uri, Description = resource.Description, MimeType = resource.MimeType, });
            }
        }

        return templates;
    }

    /// <summary>
    /// Reads the operation.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<ReadResourceResult> ReadAsync(RequestContext<ReadResourceRequestParams> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var services = request.Services ?? _services;
        var options = GetServerOptions(services);
        var uri = request.Params.Uri;

        // The catalog is asked first, as the list asks it first: a URI the list gives to a catalog resource is read from
        // that resource, under its rule, and never from a provider or SDK resource with the same URI, and the reverse.
        var entries = await _catalog.GetAllAsync(cancellationToken);
        var catalogIds = GetIds(entries);
        var catalogEntry = FindCatalogEntry(entries, uri);

        if (catalogEntry.Entry is not null && catalogEntry.Owns)
        {
            return await ReadCatalogResourceAsync(services, options, catalogEntry.Entry, catalogIds, uri, cancellationToken);
        }

        // Then resources from registered providers. One the settings do not expose is not found.
        foreach (var provider in _resourceProviders)
        {
            var skillResource = (await provider.GetResourcesAsync())
                .FirstOrDefault(r => r.IsMatch(request.Params.Uri));

            if (skillResource is not null)
            {
                return McpServerCapabilityAccess.IsResourceExposed(options, skillResource, catalogIds) &&
                    await IsCodeResourceAvailableAsync(services, skillResource.ProtocolResource?.Uri ?? request.Params.Uri, use: true, cancellationToken)
                    ? await skillResource.ReadAsync(request, cancellationToken)
                    : throw new McpException($"Resource '{request.Params.Uri}' not found.");
            }
        }

        // Try SDK-registered resources.
        var sdkResource = _sdkResources.FirstOrDefault(resource => resource.IsMatch(request.Params.Uri));
        if (sdkResource is not null)
        {
            return McpServerCapabilityAccess.IsResourceExposed(options, sdkResource, catalogIds) &&
                await IsCodeResourceAvailableAsync(services, sdkResource.ProtocolResource?.Uri ?? request.Params.Uri, use: true, cancellationToken)
                ? await sdkResource.ReadAsync(request, cancellationToken)
                : throw new McpException($"Resource '{request.Params.Uri}' not found.");
        }

        // Last, a catalog resource whose item id the URI names, though its URI is not the one asked for.
        if (catalogEntry.InvalidFormat)
        {
            throw new McpException($"Invalid resource URI format: '{uri}'. Expected format: scheme://itemId/path");
        }

        return await ReadCatalogResourceAsync(services, options, catalogEntry.Entry, catalogIds, uri, cancellationToken);
    }

    /// <summary>
    /// Finds the catalog resource that owns a URI: the one whose URI is exactly the URI asked for, else the one whose
    /// template matches it, whatever the URI's host. Only when none owns it, the catalog resource the URI names by its item
    /// id (<c>scheme://itemId/path</c>) is returned, as not owning it.
    /// </summary>
    private static (McpResource Entry, bool Owns, bool InvalidFormat) FindCatalogEntry(IReadOnlyCollection<McpResource> entries, string uri)
    {
        if (!string.IsNullOrEmpty(uri))
        {
            var owner = entries.FirstOrDefault(resource => resource.Resource?.Uri is { } own &&
                    !McpResourceUri.IsTemplate(own) &&
                    string.Equals(own, uri, StringComparison.Ordinal))
                ?? entries.FirstOrDefault(resource => resource.Resource?.Uri is { } own &&
                    McpResourceUri.IsTemplate(own) &&
                    McpResourceUri.TryMatch(own, uri, out _));

            if (owner is not null)
            {
                return (owner, true, false);
            }
        }

        var schemeEnd = uri?.IndexOf("://", StringComparison.Ordinal) ?? -1;

        if (schemeEnd < 0)
        {
            return (null, false, true);
        }

        var afterScheme = uri[(schemeEnd + 3)..];
        var slashIndex = afterScheme.IndexOf('/');
        var itemId = slashIndex >= 0 ? afterScheme[..slashIndex] : afterScheme;
        var entry = entries.FirstOrDefault(resource => string.Equals(resource.ItemId, itemId, StringComparison.OrdinalIgnoreCase));

        if (entry?.Resource?.Uri is null)
        {
            return (null, false, false);
        }

        var owns = McpResourceUri.IsTemplate(entry.Resource.Uri)
            ? McpResourceUri.TryMatch(entry.Resource.Uri, uri, out _)
            : string.Equals(entry.Resource.Uri, uri, StringComparison.Ordinal);

        return (entry, owns, false);
    }

    private static async Task<ReadResourceResult> ReadCatalogResourceAsync(IServiceProvider services, McpServerOptions options, McpResource entry, HashSet<string> catalogIds, string uri, CancellationToken cancellationToken)
    {
        // A resource the settings do not expose, or that the client may not read, is not found.
        if (entry?.Resource?.Uri is null || !await IsCatalogResourceAvailableAsync(services, options, entry, catalogIds, use: true, cancellationToken))
        {
            throw new McpException($"Resource '{uri}' not found.");
        }

        var handler = services?.GetKeyedService<IMcpResourceTypeHandler>(entry.Source);
        if (handler is null)
        {
            throw new McpException($"No handler found for resource type '{entry.Source}'.");
        }

        if (!McpResourceUri.IsTemplate(entry.Resource.Uri))
        {
            return await handler.ReadAsync(entry, new Dictionary<string, string>(), cancellationToken);
        }

        if (McpResourceUri.TryMatch(entry.Resource.Uri, uri, out var variables))
        {
            return await handler.ReadAsync(entry, variables, cancellationToken);
        }

        throw new McpException($"Resource URI '{uri}' does not match the expected pattern '{entry.Resource.Uri}'.");
    }

    private async Task<IList<Resource>> GetAllResourcesAsync()
    {
        var catalogEntries = await _catalog.GetAllAsync();
        var resources = new List<Resource>(catalogEntries.Count);
        var resourceUris = new HashSet<string>(StringComparer.Ordinal);
        var denied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var options = GetServerOptions(_services);
        var catalogIds = GetIds(catalogEntries);

        foreach (var entry in catalogEntries)
        {
            if (entry.Resource is null)
            {
                continue;
            }

            if (resourceUris.Add(entry.Resource.Uri) && await IsCatalogResourceAvailableAsync(_services, options, entry, catalogIds, use: false, CancellationToken.None, denied))
            {
                resources.Add(entry.Resource);
            }
        }

        // Include resources from registered providers (e.g., agent skill files).
        foreach (var provider in _resourceProviders)
        {
            foreach (var skillResource in await provider.GetResourcesAsync())
            {
                if (skillResource.ProtocolResource is not null &&
                    resourceUris.Add(skillResource.ProtocolResource.Uri) &&
                    McpServerCapabilityAccess.IsResourceExposed(options, skillResource.ProtocolResource, itemId: null, catalogIds) &&
                    await IsCodeResourceAvailableAsync(_services, skillResource.ProtocolResource.Uri, use: false, CancellationToken.None, denied))
                {
                    resources.Add(skillResource.ProtocolResource);
                }
            }
        }

        // Include resources registered via the MCP C# SDK.
        foreach (var sdkResource in _sdkResources)
        {
            if (sdkResource.ProtocolResource is not null &&
                resourceUris.Add(sdkResource.ProtocolResource.Uri) &&
                McpServerCapabilityAccess.IsResourceExposed(options, sdkResource.ProtocolResource, itemId: null, catalogIds) &&
                await IsCodeResourceAvailableAsync(_services, sdkResource.ProtocolResource.Uri, use: false, CancellationToken.None, denied))
            {
                resources.Add(sdkResource.ProtocolResource);
            }
        }

        await McpServerCapabilityAccess.RecordListingDenialsAsync(_services, denied, CancellationToken.None);

        return resources;
    }

    private static McpServerOptions GetServerOptions(IServiceProvider services)
    {
        return services?.GetService<IOptionsMonitor<McpServerOptions>>()?.CurrentValue;
    }

    // An id in the settings names the catalog resource that has it, whatever another resource is called.
    private static HashSet<string> GetIds(IEnumerable<McpResource> entries)
    {
        return entries
            .Select(entry => entry.ItemId)
            .Where(itemId => !string.IsNullOrEmpty(itemId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static async ValueTask<bool> IsCatalogResourceAvailableAsync(IServiceProvider services, McpServerOptions options, McpResource entry, HashSet<string> catalogIds, bool use, CancellationToken cancellationToken, IDictionary<string, string> denied = null)
    {
        return McpServerCapabilityAccess.IsResourceExposed(options, entry.Resource, entry.ItemId, catalogIds) &&
            await McpServerCapabilityAccess.IsAllowedAsync(services, entry.CreateAccessSubject(), use, cancellationToken, denied);
    }

    // A resource registered in code carries no rule of its own: only a signed-in client may list or read it.
    private static ValueTask<bool> IsCodeResourceAvailableAsync(IServiceProvider services, string uri, bool use, CancellationToken cancellationToken, IDictionary<string, string> denied = null)
        => McpServerCapabilityAccess.IsAllowedAsync(services, McpServerCapabilityAccess.CreateCodeAccessSubject(AIToolAccessSubjectType.McpResource, uri), use, cancellationToken, denied);
}
