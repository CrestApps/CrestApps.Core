using System.ComponentModel.DataAnnotations;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Handlers;
using CrestApps.Core.Models;
using Microsoft.Extensions.Localization;

namespace CrestApps.Core.AI.Mcp.Handlers;

/// <summary>
/// Checks the access rules of an MCP connection on every save.
/// </summary>
internal sealed class McpConnectionAccessCatalogHandler : CatalogEntryHandlerBase<McpConnection>
{
    internal readonly IStringLocalizer S;

    public McpConnectionAccessCatalogHandler(IStringLocalizer<McpConnectionAccessCatalogHandler> stringLocalizer)
    {
        S = stringLocalizer;
    }

    public override Task ValidatingAsync(ValidatingContext<McpConnection> context, CancellationToken cancellationToken = default)
    {
        if (!context.Model.TryGet<McpConnectionAccessMetadata>(out var access))
        {
            return Task.CompletedTask;
        }

        foreach (var (member, message) in AIToolAccessValidation.Validate(access))
        {
            context.Result.Fail(new ValidationResult(S[message], [$"{nameof(McpConnectionAccessMetadata)}.{member}"]));
        }

        // Two rows for one tool, differing only by case, cannot both be its rule: the save is refused.
        foreach (var toolName in access.GetNamesDifferingOnlyByCase())
        {
            context.Result.Fail(new ValidationResult(
                S["The rules of the tool '{0}' are saved more than once under names that differ only by case. Keep one of them.", toolName],
                [$"{nameof(McpConnectionAccessMetadata)}.{nameof(McpConnectionAccessMetadata.Tools)}[{toolName}]"]));
        }

        foreach (var (toolName, tool) in access.Tools ?? [])
        {
            // A tool that names no kind of its own has the connection's, as the editor and the gate read it.
            foreach (var (member, message) in AIToolAccessValidation.ValidateTool(tool, access))
            {
                context.Result.Fail(new ValidationResult(S[message], [$"{nameof(McpConnectionAccessMetadata)}.{nameof(McpConnectionAccessMetadata.Tools)}[{toolName}].{member}"]));
            }
        }

        return Task.CompletedTask;
    }
}
