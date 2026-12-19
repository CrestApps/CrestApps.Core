using System.Text.Json;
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
/// Represents the default MCP Server Prompt Service. It lists and gets only the prompts the server's settings expose
/// (<see cref="McpServerOptions.ExposeAllPrompts"/> or <see cref="McpServerOptions.Prompts"/>), and a prompt stored in
/// the catalog only for a client its access rule lets in. Any other prompt is not found.
/// </summary>
public sealed class DefaultMcpServerPromptService : IMcpServerPromptService
{
    private readonly INamedCatalog<McpPrompt> _catalog;
    private readonly IEnumerable<IMcpPromptProvider> _promptProviders;
    private readonly IEnumerable<McpServerPrompt> _sdkPrompts;
    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMcpServerPromptService"/> class.
    /// </summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="promptProviders">The prompt providers.</param>
    /// <param name="sdkPrompts">The sdk prompts.</param>
    /// <param name="services">The services of the request, which hold the server's settings and the access gate. Without them nothing is exposed.</param>
    public DefaultMcpServerPromptService(
        INamedCatalog<McpPrompt> catalog,
        IEnumerable<IMcpPromptProvider> promptProviders = null,
        IEnumerable<McpServerPrompt> sdkPrompts = null,
        IServiceProvider services = null)
    {
        _services = services;
        _catalog = catalog;
        _promptProviders = promptProviders ?? [];
        _sdkPrompts = sdkPrompts ?? [];
    }

    /// <summary>
    /// Lists the operation.
    /// </summary>
    public async Task<IList<Prompt>> ListAsync()
    {
        var catalogEntries = await _catalog.GetAllAsync();
        var prompts = new List<Prompt>(catalogEntries.Count);
        var promptNames = new HashSet<string>(StringComparer.Ordinal);

        var options = GetServerOptions(_services);

        foreach (var entry in catalogEntries)
        {
            if (entry.Prompt is null)
            {
                continue;
            }

            // A name is taken by the catalog entry whether or not this client may see it, so a provider prompt of the
            // same name never stands in for it.
            if (promptNames.Add(entry.Prompt.Name) && await IsCatalogPromptAvailableAsync(_services, options, entry, CancellationToken.None))
            {
                prompts.Add(entry.Prompt);
            }
        }

        // Include prompts from registered providers (e.g., agent skill files).
        foreach (var provider in _promptProviders)
        {
            foreach (var skillPrompt in await provider.GetPromptsAsync())
            {
                if (promptNames.Add(skillPrompt.ProtocolPrompt.Name) && McpServerCapabilityAccess.IsPromptExposed(options, skillPrompt.ProtocolPrompt.Name))
                {
                    prompts.Add(skillPrompt.ProtocolPrompt);
                }
            }
        }

        // Include prompts registered via the MCP C# SDK.
        foreach (var sdkPrompt in _sdkPrompts)
        {
            if (promptNames.Add(sdkPrompt.ProtocolPrompt.Name) && McpServerCapabilityAccess.IsPromptExposed(options, sdkPrompt.ProtocolPrompt.Name))
            {
                prompts.Add(sdkPrompt.ProtocolPrompt);
            }
        }

        return prompts;
    }

    /// <summary>
    /// Gets the operation.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<GetPromptResult> GetAsync(RequestContext<GetPromptRequestParams> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var services = request.Services ?? _services;
        var options = GetServerOptions(services);

        if (!McpServerCapabilityAccess.IsPromptExposed(options, request.Params.Name))
        {
            throw new McpException($"Prompt '{request.Params.Name}' not found.");
        }

        var entry = (await _catalog.GetAllAsync(cancellationToken)).FirstOrDefault(entry => entry.Prompt?.Name == request.Params.Name);

        if (entry?.Prompt is not null)
        {
            // A catalog prompt the client may not use is not found, and no other prompt stands in for it.
            if (!await IsCatalogPromptAvailableAsync(services, options, entry, cancellationToken))
            {
                throw new McpException($"Prompt '{request.Params.Name}' not found.");
            }

            return new GetPromptResult
            {
                Description = entry.Prompt.Description,
                Messages = BuildMessages(entry, request.Params.Arguments),
            };
        }

        // Try prompts from registered providers.
        foreach (var provider in _promptProviders)
        {
            var skillPrompt = (await provider.GetPromptsAsync())
                .FirstOrDefault(p => p.ProtocolPrompt.Name == request.Params.Name);

            if (skillPrompt is not null)
            {
                return await skillPrompt.GetAsync(request, cancellationToken);
            }
        }

        // Try prompts registered via the MCP C# SDK.
        var sdkPrompt = _sdkPrompts.FirstOrDefault(prompt => prompt.ProtocolPrompt.Name == request.Params.Name);

        if (sdkPrompt is not null)
        {
            return await sdkPrompt.GetAsync(request, cancellationToken);
        }

        throw new McpException($"Prompt '{request.Params.Name}' not found.");
    }

    private static McpServerOptions GetServerOptions(IServiceProvider services)
    {
        return services?.GetService<IOptionsMonitor<McpServerOptions>>()?.CurrentValue;
    }

    private static async ValueTask<bool> IsCatalogPromptAvailableAsync(IServiceProvider services, McpServerOptions options, McpPrompt entry, CancellationToken cancellationToken)
    {
        return McpServerCapabilityAccess.IsPromptExposed(options, entry.Prompt.Name) &&
            await services.IsAIToolOfferedAsync(entry.CreateAccessSubject(), cancellationToken);
    }

    private static List<PromptMessage> BuildMessages(McpPrompt entry, IDictionary<string, JsonElement> arguments)
    {
        if (entry.Messages is not { Count: > 0 })
        {
            // Preserve backward compatibility for prompts authored before message bodies were supported.
            return [];
        }

        var messages = new List<PromptMessage>(entry.Messages.Count);

        foreach (var message in entry.Messages)
        {
            messages.Add(new PromptMessage
            {
                Role = ParseRole(message.Role),
                Content = new TextContentBlock
                {
                    Text = Substitute(message.Content, arguments),
                },
            });
        }

        return messages;
    }

    private static Role ParseRole(string role)
    {
        // MCP prompt messages only support the user and assistant roles; default to user for anything else.
        return string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase)
            ? Role.Assistant
            : Role.User;
    }

    private static string Substitute(string text, IDictionary<string, JsonElement> arguments)
    {
        if (string.IsNullOrEmpty(text) || arguments is not { Count: > 0 })
        {
            return text ?? string.Empty;
        }

        // Simple {{argName}} placeholder substitution. Placeholders without a matching
        // argument are left untouched.
        foreach (var argument in arguments)
        {
            text = text.Replace("{{" + argument.Key + "}}", ArgumentToString(argument.Value), StringComparison.Ordinal);
        }

        return text;
    }

    private static string ArgumentToString(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : value.ToString();
    }
}
