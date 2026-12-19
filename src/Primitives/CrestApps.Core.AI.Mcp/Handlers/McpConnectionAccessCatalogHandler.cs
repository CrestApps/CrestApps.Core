using System.ComponentModel.DataAnnotations;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Handlers;
using CrestApps.Core.Models;
using Microsoft.Extensions.Localization;

namespace CrestApps.Core.AI.Mcp.Handlers;

/// <summary>
/// Checks the access rules of an MCP connection on every save, marks a connection created from now on as one whose tools
/// an administrator accepts before they are offered, and forgets the first listing kept in memory for a connection once
/// its accepted tools are stored or it is deleted.
/// </summary>
internal sealed class McpConnectionAccessCatalogHandler : CatalogEntryHandlerBase<McpConnection>
{
    private readonly McpUnsavedToolPins _unsavedPins;

    internal readonly IStringLocalizer S;

    public McpConnectionAccessCatalogHandler(
        IStringLocalizer<McpConnectionAccessCatalogHandler> stringLocalizer,
        McpUnsavedToolPins unsavedPins = null)
    {
        S = stringLocalizer;
        _unsavedPins = unsavedPins;
    }

    public override Task CreatingAsync(CreatingContext<McpConnection> context, CancellationToken cancellationToken = default)
    {
        // A connection created now starts with an empty set of accepted tools, so none is offered until an
        // administrator accepts what they saw. Only a connection stored before tools were pinned has no set at all,
        // and only that one pins its tools on its first listing.
        if (!context.Model.TryGet<McpConnectionToolPins>(out _))
        {
            context.Model.Put(new McpConnectionToolPins());
        }

        return Task.CompletedTask;
    }

    public override Task UpdatedAsync(UpdatedContext<McpConnection> context, CancellationToken cancellationToken = default)
    {
        // Accepted tools stored on the connection decide from now on. A save without them (an editor that does not show
        // the tools) keeps the first listing kept in memory.
        if (context.Model.TryGet<McpConnectionToolPins>(out var pins) && pins.Tools is not null)
        {
            _unsavedPins?.Remove(context.Model.ItemId);
        }

        return Task.CompletedTask;
    }

    public override Task DeletedAsync(DeletedContext<McpConnection> context, CancellationToken cancellationToken = default)
    {
        _unsavedPins?.Remove(context.Model.ItemId);

        return Task.CompletedTask;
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

        foreach (var (toolName, tool) in access.Tools ?? [])
        {
            foreach (var (member, message) in AIToolAccessValidation.Validate(tool))
            {
                context.Result.Fail(new ValidationResult(S[message], [$"{nameof(McpConnectionAccessMetadata)}.{nameof(McpConnectionAccessMetadata.Tools)}[{toolName}].{member}"]));
            }
        }

        return Task.CompletedTask;
    }
}
