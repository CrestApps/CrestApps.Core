using System.ComponentModel.DataAnnotations;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Handlers;
using CrestApps.Core.Models;
using Microsoft.Extensions.Localization;

namespace CrestApps.Core.AI.A2A.Handlers;

/// <summary>
/// Checks the access rule of an A2A connection on every save.
/// </summary>
internal sealed class A2AConnectionAccessCatalogHandler : CatalogEntryHandlerBase<A2AConnection>
{
    internal readonly IStringLocalizer S;

    public A2AConnectionAccessCatalogHandler(IStringLocalizer<A2AConnectionAccessCatalogHandler> stringLocalizer)
    {
        S = stringLocalizer;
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
