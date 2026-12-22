using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Offers the tools a client runs itself (such as the frontend tools of an AG-UI client) to the model, as
/// declarations: the function invocation does not run them, so a call ends the request and the client answers it.
/// </summary>
internal sealed class ClientToolRegistryProvider : IToolRegistryProvider
{
    /// <summary>
    /// Gets the client's tools when the completion has any.
    /// </summary>
    /// <param name="context">The completion context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tool entries, or none.</returns>
    public Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(AICompletionContext context, CancellationToken cancellationToken = default)
    {
        if (context is null ||
            context.DisableTools ||
            !context.AdditionalProperties.TryGetValue(AICompletionContextKeys.ClientTools, out var value) ||
            value is not IReadOnlyList<AITool> tools ||
            tools.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<ToolRegistryEntry>>([]);
        }

        // The client's declarations were held to the limits when the request was read; they are held again here for
        // a host that fills the list itself.
        IReadOnlyList<ToolRegistryEntry> entries = tools
            .Where(tool => AIClientToolLimits.IsValidFunctionName(tool?.Name) &&
                !(tool.Description?.Length > AIClientToolLimits.MaxDescriptionLength) &&
                !(tool is AIFunctionDeclaration declaration && declaration.JsonSchema.GetRawText().Length > AIClientToolLimits.MaxSchemaLength))
            .DistinctBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .Take(AIClientToolLimits.MaxTools)
            .Select(tool => new ToolRegistryEntry
            {
                Id = $"client:{tool.Name}",
                Name = tool.Name,
                Description = tool.Description,
                Source = ToolRegistryEntrySource.Local,
                SourceId = "client",
                AccessSubject = AIToolAccessSubject.ForClientTool(tool.Name, "client"),
                CreateAsync = _ => ValueTask.FromResult(tool),
            })
            .ToList();

        return Task.FromResult(entries);
    }
}
