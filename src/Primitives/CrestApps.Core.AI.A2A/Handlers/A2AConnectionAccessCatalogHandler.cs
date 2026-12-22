using System.ComponentModel.DataAnnotations;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Handlers;
using CrestApps.Core.Models;
using Microsoft.Extensions.Localization;

namespace CrestApps.Core.AI.A2A.Handlers;

/// <summary>
/// Checks the access rule of an A2A connection on every save, and forgets the agent card cached for it when it is saved
/// or deleted, so its skills are read again from the host it reaches now.
/// </summary>
internal sealed class A2AConnectionAccessCatalogHandler : CatalogEntryHandlerBase<A2AConnection>
{
    private readonly IA2AAgentCardCacheService _agentCardCache;

    internal readonly IStringLocalizer S;

    public A2AConnectionAccessCatalogHandler(
        IStringLocalizer<A2AConnectionAccessCatalogHandler> stringLocalizer,
        IA2AAgentCardCacheService agentCardCache = null)
    {
        S = stringLocalizer;
        _agentCardCache = agentCardCache;
    }

    public override Task UpdatedAsync(UpdatedContext<A2AConnection> context, CancellationToken cancellationToken = default)
    {
        Forget(context.Model);

        return Task.CompletedTask;
    }

    public override Task DeletedAsync(DeletedContext<A2AConnection> context, CancellationToken cancellationToken = default)
    {
        Forget(context.Model);

        return Task.CompletedTask;
    }

    private void Forget(A2AConnection connection)
    {
        if (!string.IsNullOrEmpty(connection?.ItemId))
        {
            _agentCardCache?.Invalidate(connection.ItemId);
        }
    }

    public override Task ValidatingAsync(ValidatingContext<A2AConnection> context, CancellationToken cancellationToken = default)
    {
        if (context.Model.TryGet<A2AConnectionAccessMetadata>(out var access))
        {
            foreach (var (member, message) in AIToolAccessValidation.Validate(access))
            {
                context.Result.Fail(new ValidationResult(S[message], [$"{nameof(A2AConnectionAccessMetadata)}.{member}"]));
            }
        }

        return Task.CompletedTask;
    }
}
