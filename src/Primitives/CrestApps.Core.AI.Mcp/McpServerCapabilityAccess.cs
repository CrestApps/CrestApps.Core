using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using McpServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Decides which prompts and resources the MCP server exposes, and to whom.
/// </summary>
public static class McpServerCapabilityAccess
{
    // A person or a service identity: any caller who is not a visitor.
    private static readonly AIToolAccessRule AuthenticatedCallers = AIToolAccessRule.ForPermission(new DenyAnonymousAuthorizationRequirement());

    /// <summary>
    /// Creates the access subject of a prompt or resource registered in code, by a provider or through the MCP C# SDK.
    /// Such a capability carries no rule of its own, so only an authenticated caller (a person or a service identity, such
    /// as an API-key client mapped to one) may use it: a visitor never sees it. The rule is the
    /// <see cref="DenyAnonymousAuthorizationRequirement"/>, not <see cref="AIToolAccessRule.SignedInUser"/>, which admits
    /// people only.
    /// </summary>
    /// <param name="type">The type of capability: <see cref="AIToolAccessSubjectType.McpPrompt"/> or <see cref="AIToolAccessSubjectType.McpResource"/>.</param>
    /// <param name="name">The name of the prompt, or the URI of the resource.</param>
    /// <returns>The subject.</returns>
    internal static AIToolAccessSubject CreateCodeAccessSubject(AIToolAccessSubjectType type, string name)
        => AIToolAccessSubject.Create(type, name, null, AuthenticatedCallers, AIToolKind.Read);

    /// <summary>
    /// Asks the access gate of a request whether its caller may see a prompt or resource (when listing) or use it (when
    /// getting or reading it, which is the call of the capability).
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="subject">The prompt or resource.</param>
    /// <param name="use">Whether the caller gets or reads it, rather than lists it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="denied">
    /// When listing, the capabilities left out, by name with their reason, recorded once for the listing by
    /// <see cref="RecordListingDenialsAsync"/>; without it, each one left out is recorded on its own.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the caller may. Without services or a gate, only a capability every caller may use is
    /// allowed.
    /// </returns>
    internal static async ValueTask<bool> IsAllowedAsync(IServiceProvider services, AIToolAccessSubject subject, bool use, CancellationToken cancellationToken, IDictionary<string, string> denied = null)
    {
        var gate = services?.GetService<IAIToolAccessGate>();

        if (gate is null)
        {
            return subject.Rule?.IsAnonymousSafe == true;
        }

        var caller = AIToolCaller.From(services.GetService<IUserAccessor>());
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(McpServerCapabilityAccess));

        // Listing and reading prompts and resources are requests of MCP clients, recorded on the MCP path.
        using var callPath = AIToolCallPath.Begin(AIToolCallPath.Mcp);

        if (!await gate.CanOfferAsync(subject, caller, cancellationToken))
        {
            // A listing leaves the capability out; a read of it is refused. Both are recorded.
            if (use)
            {
                await AIToolAuditor.RecordCallAsync(services, subject, caller, AIToolAuditOutcome.Denied, "not_offered", null, logger, cancellationToken);
            }
            else if (denied is not null)
            {
                denied[subject.Name] = services.GetService<AIToolOfferNotes>()?.GetReason(subject) ?? AIToolOfferNotes.NotAllowed;
            }
            else
            {
                await AIToolAuditor.RecordOfferDenialsAsync(
                    services,
                    caller,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [subject.Name] = services.GetService<AIToolOfferNotes>()?.GetReason(subject) ?? AIToolOfferNotes.NotAllowed },
                    logger,
                    cancellationToken);
            }

            return false;
        }

        if (!use)
        {
            return true;
        }

        // Using it is offered first: a call check alone never stands in for the rule that decides who sees it.
        var decision = await gate.CanCallAsync(subject, caller, new AIFunctionArguments { Services = services }, cancellationToken);

        if (decision?.IsAllowed == true)
        {
            return true;
        }

        await AIToolAuditor.RecordCallAsync(
            services,
            subject,
            caller,
            AIToolAuditOutcome.Denied,
            decision?.Reason is null ? "call_access" : $"call_access: {decision.Reason}",
            null,
            logger,
            cancellationToken);

        return false;
    }

    /// <summary>
    /// Records, in one entry, the prompts or resources one listing left out, as the tool registry records the tools a
    /// request left out: a client that lists often does not write an entry per capability hidden from it.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="denied">The capabilities left out, by name with their reason.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal static async ValueTask RecordListingDenialsAsync(IServiceProvider services, IReadOnlyDictionary<string, string> denied, CancellationToken cancellationToken)
    {
        if (services is null || denied is null || denied.Count == 0)
        {
            return;
        }

        var caller = AIToolCaller.From(services.GetService<IUserAccessor>());
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(McpServerCapabilityAccess));

        using var callPath = AIToolCallPath.Begin(AIToolCallPath.Mcp);

        await AIToolAuditor.RecordOfferDenialsAsync(services, caller, denied, logger, cancellationToken);
    }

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
    /// Determines whether the server's settings expose a resource or resource template. Without the ids of the catalog, a
    /// name or URI that is the id of another resource counts as named; a server that has them passes them.
    /// </summary>
    /// <param name="options">The server's settings, or <see langword="null"/>, which exposes nothing.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="uri">The URI, or URI template, of the resource.</param>
    /// <param name="itemId">The catalog id of the resource, or <see langword="null"/> for one registered in code.</param>
    /// <returns><see langword="true"/> when the resource is exposed.</returns>
    public static bool IsResourceExposed(McpServerOptions options, string name, string uri, string itemId = null)
        => IsResourceExposed(options, name, uri, itemId, catalogIds: null);

    /// <summary>
    /// Determines whether the server's settings expose a resource or resource template. An entry of the settings that is
    /// the id of a catalog resource names that resource only, so whoever may edit resources can't expose another one by
    /// giving it that id as its name or URI.
    /// </summary>
    /// <param name="options">The server's settings, or <see langword="null"/>, which exposes nothing.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="uri">The URI, or URI template, of the resource.</param>
    /// <param name="itemId">The catalog id of the resource, or <see langword="null"/> for one registered in code.</param>
    /// <param name="catalogIds">The ids of every catalog resource, compared without case, or <see langword="null"/> when they are not known.</param>
    /// <returns><see langword="true"/> when the resource is exposed.</returns>
    internal static bool IsResourceExposed(McpServerOptions options, string name, string uri, string itemId, IReadOnlySet<string> catalogIds)
    {
        if (options is null)
        {
            return false;
        }

        if (options.ExposeAllResources)
        {
            return true;
        }

        return Contains(options.Resources, itemId) || IsNamed(name) || IsNamed(uri);

        bool IsNamed(string candidate)
            => Contains(options.Resources, candidate) && catalogIds?.Contains(candidate) != true;
    }

    /// <summary>
    /// Determines whether the server's settings expose a resource.
    /// </summary>
    /// <param name="options">The server's settings.</param>
    /// <param name="resource">The protocol resource.</param>
    /// <param name="itemId">The catalog id of the resource, or <see langword="null"/> for one registered in code.</param>
    /// <returns><see langword="true"/> when the resource is exposed.</returns>
    public static bool IsResourceExposed(McpServerOptions options, Resource resource, string itemId = null)
        => IsResourceExposed(options, resource, itemId, catalogIds: null);

    internal static bool IsResourceExposed(McpServerOptions options, Resource resource, string itemId, IReadOnlySet<string> catalogIds)
        => resource is not null && IsResourceExposed(options, resource.Name, resource.Uri, itemId, catalogIds);

    /// <summary>
    /// Determines whether the server's settings expose a resource or resource template registered in code.
    /// </summary>
    /// <param name="options">The server's settings.</param>
    /// <param name="resource">The resource.</param>
    /// <returns><see langword="true"/> when the resource is exposed.</returns>
    public static bool IsResourceExposed(McpServerOptions options, McpServerResource resource)
        => IsResourceExposed(options, resource, catalogIds: null);

    internal static bool IsResourceExposed(McpServerOptions options, McpServerResource resource, IReadOnlySet<string> catalogIds)
    {
        if (resource is null)
        {
            return false;
        }

        if (resource.ProtocolResource is { } protocolResource)
        {
            return IsResourceExposed(options, protocolResource, itemId: null, catalogIds);
        }

        return resource.ProtocolResourceTemplate is { } template &&
            IsResourceExposed(options, template.Name, template.UriTemplate, itemId: null, catalogIds);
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
