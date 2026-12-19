using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using McpServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Decides which prompts and resources the MCP server exposes, and to whom.
/// </summary>
public static class McpServerCapabilityAccess
{
    /// <summary>
    /// Creates the access subject of a prompt stored in the catalog.
    /// </summary>
    /// <param name="prompt">The prompt.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject CreateAccessSubject(this McpPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        var name = prompt.Prompt?.Name ?? prompt.Name ?? prompt.ItemId;
        var settings = prompt.TryGet<McpCapabilityAccessMetadata>(out var access) ? access : new McpCapabilityAccessMetadata();

        return AIToolAccessSubject.Create(
            AIToolAccessSubjectType.McpPrompt,
            name,
            prompt.ItemId,
            settings.ToAccessRule(new AIToolAccessResource(AIToolAccessResourceType.McpPrompt, prompt.ItemId, name)),
            AIToolKind.Read);
    }

    /// <summary>
    /// Creates the access subject of a resource stored in the catalog.
    /// </summary>
    /// <param name="resource">The resource.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject CreateAccessSubject(this McpResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var name = resource.Resource?.Name ?? resource.DisplayText ?? resource.ItemId;
        var settings = resource.TryGet<McpCapabilityAccessMetadata>(out var access) ? access : new McpCapabilityAccessMetadata();

        return AIToolAccessSubject.Create(
            AIToolAccessSubjectType.McpResource,
            name,
            resource.ItemId,
            settings.ToAccessRule(new AIToolAccessResource(AIToolAccessResourceType.McpResource, resource.ItemId, name)),
            AIToolKind.Read);
    }

    /// <summary>
    /// Determines whether the server's settings expose a prompt.
    /// </summary>
    /// <param name="options">The server's settings, or <see langword="null"/>, which exposes nothing.</param>
    /// <param name="promptName">The name of the prompt.</param>
    /// <returns><see langword="true"/> when the prompt is exposed.</returns>
    public static bool IsPromptExposed(McpServerOptions options, string promptName)
    {
        return options is not null &&
            !string.IsNullOrEmpty(promptName) &&
            (options.ExposeAllPrompts || Contains(options.Prompts, promptName));
    }

    /// <summary>
    /// Determines whether the server's settings expose a resource or resource template.
    /// </summary>
    /// <param name="options">The server's settings, or <see langword="null"/>, which exposes nothing.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="uri">The URI, or URI template, of the resource.</param>
    /// <param name="itemId">The catalog id of the resource, or <see langword="null"/> for one registered in code.</param>
    /// <returns><see langword="true"/> when the resource is exposed.</returns>
    public static bool IsResourceExposed(McpServerOptions options, string name, string uri, string itemId = null)
    {
        if (options is null)
        {
            return false;
        }

        if (options.ExposeAllResources)
        {
            return true;
        }

        return Contains(options.Resources, name) || Contains(options.Resources, uri) || Contains(options.Resources, itemId);
    }

    /// <summary>
    /// Determines whether the server's settings expose a resource.
    /// </summary>
    /// <param name="options">The server's settings.</param>
    /// <param name="resource">The protocol resource.</param>
    /// <param name="itemId">The catalog id of the resource, or <see langword="null"/> for one registered in code.</param>
    /// <returns><see langword="true"/> when the resource is exposed.</returns>
    public static bool IsResourceExposed(McpServerOptions options, Resource resource, string itemId = null)
    {
        return resource is not null && IsResourceExposed(options, resource.Name, resource.Uri, itemId);
    }

    /// <summary>
    /// Determines whether the server's settings expose a resource or resource template registered in code.
    /// </summary>
    /// <param name="options">The server's settings.</param>
    /// <param name="resource">The resource.</param>
    /// <returns><see langword="true"/> when the resource is exposed.</returns>
    public static bool IsResourceExposed(McpServerOptions options, McpServerResource resource)
    {
        if (resource is null)
        {
            return false;
        }

        if (resource.ProtocolResource is { } protocolResource)
        {
            return IsResourceExposed(options, protocolResource);
        }

        return resource.ProtocolResourceTemplate is { } template &&
            IsResourceExposed(options, template.Name, template.UriTemplate);
    }

    private static bool Contains(IEnumerable<string> names, string candidate)
    {
        if (names is null || string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        foreach (var name in names)
        {
            if (!string.IsNullOrWhiteSpace(name) && string.Equals(name.Trim(), candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
