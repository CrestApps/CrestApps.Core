using System.ComponentModel.DataAnnotations;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Handlers;
using CrestApps.Core.Models;
using Microsoft.Extensions.Localization;

namespace CrestApps.Core.AI.Handlers;

/// <summary>
/// Checks the access rule of an agent profile on every save.
/// </summary>
internal sealed class AIAgentAccessCatalogHandler : CatalogEntryHandlerBase<AIProfile>
{
    internal readonly IStringLocalizer S;

    public AIAgentAccessCatalogHandler(IStringLocalizer<AIAgentAccessCatalogHandler> stringLocalizer)
    {
        S = stringLocalizer;
    }

    public override Task ValidatingAsync(ValidatingContext<AIProfile> context, CancellationToken cancellationToken = default)
    {
        if (context.Model.TryGet<AIAgentAccessMetadata>(out var access))
        {
            // An agent runs its own tools, which can reach anything, so it is checked as an external tool.
            foreach (var (member, message) in AIToolAccessValidation.Validate(access, AIToolKind.External))
            {
                context.Result.Fail(new ValidationResult(S[message], [$"{nameof(AIAgentAccessMetadata)}.{member}"]));
            }
        }

        return Task.CompletedTask;
    }
}
