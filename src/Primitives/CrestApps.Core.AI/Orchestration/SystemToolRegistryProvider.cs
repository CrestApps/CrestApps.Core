using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// Provides system tools to the tool registry. System tools are automatically
/// included by the orchestrator based on context availability and are not user-selectable.
/// </summary>
/// <remarks>
/// Tools tagged with <see cref="AIToolPurposes.DataSourceSearch"/> are only included
/// when <see cref="AICompletionContext.DataSourceId"/> is set (a data source is attached).
/// Tools tagged with <see cref="AIToolPurposes.DocumentProcessing"/> are only included
/// when the context signals that documents are available via the
/// <see cref="AICompletionContextKeys.HasDocuments"/> additional property.
/// Tools tagged with <see cref="AIToolPurposes.McpInvoke"/> are only included when
/// <see cref="AICompletionContext.McpConnectionIds"/> holds at least one connection. Tools tagged with
/// <see cref="AIToolPurposes.AgentDiscovery"/> are only included when <see cref="AICompletionContext.A2AConnectionIds"/>
/// or <see cref="AICompletionContext.AgentNames"/> holds at least one entry. Both kinds are bound to the context they
/// are offered for, which they check each call against (see <see cref="AIToolOfferedContextExtensions"/>).
/// </remarks>
internal sealed class SystemToolRegistryProvider : IToolRegistryProvider
{
    private readonly AIToolDefinitionOptions _toolOptions;

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemToolRegistryProvider"/> class.
    /// </summary>
    /// <param name="toolOptions">The tool options.</param>
    public SystemToolRegistryProvider(IOptions<AIToolDefinitionOptions> toolOptions)
    {
        _toolOptions = toolOptions.Value;
    }

    /// <summary>
    /// Gets tools.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(
        AICompletionContext context,
        CancellationToken cancellationToken = default)
    {
        var hasDataSource = !string.IsNullOrEmpty(context?.DataSourceId);
        var hasDocuments = context?.AdditionalProperties is not null
            && context.AdditionalProperties.TryGetValue(AICompletionContextKeys.HasDocuments, out var val)
                && val is true;
        var hasMemory = context?.AdditionalProperties is not null
            && context.AdditionalProperties.TryGetValue(AICompletionContextKeys.HasMemory, out var hasMemoryValue)
                && hasMemoryValue is true;
        var hasConversationMemory = context?.AdditionalProperties is not null
            && context.AdditionalProperties.TryGetValue(AICompletionContextKeys.HasConversationMemory, out var hasConversationMemoryValue)
                && hasConversationMemoryValue is true;
        var hasPastConversations = context?.AdditionalProperties is not null
            && context.AdditionalProperties.TryGetValue(AICompletionContextKeys.HasPastConversations, out var hasPastConversationsValue)
                && hasPastConversationsValue is true;
        var hasMcpConnections = context?.McpConnectionIds is { Length: > 0 };
        var hasAgents = context?.A2AConnectionIds is { Length: > 0 } || context?.AgentNames is { Length: > 0 };
        var entries = new List<ToolRegistryEntry>();

        foreach (var (name, entry) in _toolOptions.Tools)
        {
            if (!entry.IsSystemTool)
            {
                continue;
            }

            if (!IsAvailableInContext(entry, hasDataSource, hasDocuments, hasMemory) ||
                (entry.HasPurpose(AIToolPurposes.ConversationMemory) && !hasConversationMemory) ||
                (entry.HasPurpose(AIToolPurposes.PastConversations) && !hasPastConversations) ||
                (entry.HasPurpose(AIToolPurposes.McpInvoke) && !hasMcpConnections) ||
                (entry.HasPurpose(AIToolPurposes.AgentDiscovery) && !hasAgents))
            {
                continue;
            }

            entries.Add(CreateEntry(name, entry, context));
        }

        return Task.FromResult<IReadOnlyList<ToolRegistryEntry>>(entries);
    }

    private static bool IsAvailableInContext(
        AIToolDefinitionEntry entry,
        bool hasDataSource,
        bool hasDocuments,
        bool hasMemory)
    {
        if (entry.HasPurpose(AIToolPurposes.DataSourceSearch) && !hasDataSource)
        {
            return false;
        }

        if (entry.HasPurpose(AIToolPurposes.DocumentProcessing) && !hasDocuments)
        {
            return false;
        }

        if (entry.HasPurpose(AIToolPurposes.Memory) && !hasMemory)
        {
            return false;
        }

        return true;
    }

    private static ToolRegistryEntry CreateEntry(string toolName, AIToolDefinitionEntry definition, AICompletionContext context)
    {
        // A tool that reaches what the request selected checks each call against the selection of the context it is
        // offered for: the one that decided to offer it.
        var bindsContext = definition.HasPurpose(AIToolPurposes.McpInvoke) || definition.HasPurpose(AIToolPurposes.AgentDiscovery);

        return new ToolRegistryEntry
        {
            Id = toolName,
            Name = toolName,
            Description = definition.Description ?? definition.Title ?? toolName,
            Source = definition.IsSystemTool
                ? ToolRegistryEntrySource.System
                : ToolRegistryEntrySource.Local,
            RequiresApproval = definition.RequiresApproval,

            // An explicit .RequireApproval() is the tool author's floor: no approval policy lowers it.
            ApprovalFloor = definition.RequiresApprovalExplicit == true ? ToolApprovalMode.EveryCall : null,
            Kind = definition.Kind,
            AccessSubject = AIToolAccessSubject.ForDefinition(definition),
            CreateAsync = (sp) =>
            {
                var tool = sp.GetKeyedService<AITool>(toolName);

                return ValueTask.FromResult(bindsContext && tool is AIFunction function
                    ? new OfferedContextAIFunction(function, context)
                    : tool);
            },
        };
    }
}
