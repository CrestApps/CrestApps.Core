using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.Parameters;
using CrestApps.Core.Handlers;
using CrestApps.Core.Models;
using CrestApps.Core.Services;
using CrestApps.Core.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Handlers;

/// <summary>
/// The authoritative catalog handler for <see cref="AIToolInstance"/> entries. It maps incoming JSON onto
/// the model, applies create-time defaults, and validates the shared model concerns (unique name, tool
/// source, and the description used to disambiguate instances). Source-specific settings validation is
/// intentionally left to the presentation layer.
/// </summary>
internal sealed class AIToolInstanceCatalogHandler : CatalogEntryHandlerBase<AIToolInstance>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly AIOptions _aiOptions;
    private readonly IServiceProvider _serviceProvider;

    internal readonly IStringLocalizer S;

    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolInstanceCatalogHandler"/> class.
    /// </summary>
    /// <param name="httpContextAccessor">The HTTP context accessor used to stamp owner details.</param>
    /// <param name="timeProvider">The time provider used for create/modify timestamps.</param>
    /// <param name="aiOptions">The AI options used to validate the selected tool source.</param>
    /// <param name="serviceProvider">The service provider used to resolve the instance catalog for duplicate-name checks.</param>
    /// <param name="stringLocalizer">The string localizer used for validation messages.</param>
    public AIToolInstanceCatalogHandler(
        IHttpContextAccessor httpContextAccessor,
        TimeProvider timeProvider,
        IOptions<AIOptions> aiOptions,
        IServiceProvider serviceProvider,
        IStringLocalizer<AIToolInstanceCatalogHandler> stringLocalizer)
    {
        _httpContextAccessor = httpContextAccessor;
        _timeProvider = timeProvider;
        _aiOptions = aiOptions.Value;
        _serviceProvider = serviceProvider;
        S = stringLocalizer;
    }

    /// <summary>
    /// Populates a new instance from the supplied JSON data.
    /// </summary>
    /// <param name="context">The initializing context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override Task InitializingAsync(InitializingContext<AIToolInstance> context, CancellationToken cancellationToken = default)
        => PopulateAsync(context.Model, context.Data, true);

    /// <summary>
    /// Populates an existing instance from the supplied JSON data and updates the modified timestamp.
    /// </summary>
    /// <param name="context">The updating context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override async Task UpdatingAsync(UpdatingContext<AIToolInstance> context, CancellationToken cancellationToken = default)
    {
        await PopulateAsync(context.Model, context.Data, false);

        context.Model.ModifiedUtc = _timeProvider.GetUtcNow().UtcDateTime;
    }

    /// <summary>
    /// Applies create-time defaults after initialization.
    /// </summary>
    /// <param name="context">The initialized context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override Task InitializedAsync(InitializedContext<AIToolInstance> context, CancellationToken cancellationToken = default)
    {
        EnsureCreatedDefaults(context.Model);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Applies create-time defaults before the instance is persisted.
    /// </summary>
    /// <param name="context">The creating context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override Task CreatingAsync(CreatingContext<AIToolInstance> context, CancellationToken cancellationToken = default)
    {
        EnsureCreatedDefaults(context.Model);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Validates the shared model concerns for the instance.
    /// </summary>
    /// <param name="context">The validating context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public override async Task ValidatingAsync(ValidatingContext<AIToolInstance> context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Model.Name))
        {
            context.Result.Fail(new ValidationResult(
                S["A unique name is required."], [nameof(AIToolInstance.Name)]));
        }

        if (string.IsNullOrWhiteSpace(context.Model.Description))
        {
            context.Result.Fail(new ValidationResult(
                S["A description is required so the AI model can tell instances apart."], [nameof(AIToolInstance.Description)]));
        }

        if (string.IsNullOrWhiteSpace(context.Model.Source))
        {
            context.Result.Fail(new ValidationResult(
                S["A tool source is required."], [nameof(AIToolInstance.Source)]));
        }
        else if (!_aiOptions.ToolInstanceSources.ContainsKey(context.Model.Source))
        {
            context.Result.Fail(new ValidationResult(
                S["The selected tool source is not registered."], [nameof(AIToolInstance.Source)]));
        }

        await ValidateUniqueNameAsync(context, cancellationToken);

        ValidateParameters(context);

        ValidateAccess(context);
    }

    private void ValidateAccess(ValidatingContext<AIToolInstance> context)
    {
        // Every save path (editors, recipes, deployments, AI tools, APIs) goes through here, so the rules a source
        // requires cannot be bypassed by any of them.
        if (!context.Model.TryGet<AIToolInstanceAccessMetadata>(out var access))
        {
            return;
        }

        var memberPrefix = nameof(AIToolInstanceAccessMetadata);

        if (!Enum.IsDefined(access.Callers))
        {
            context.Result.Fail(new ValidationResult(
                S["Choose who may call the tool."], [$"{memberPrefix}.{nameof(AIToolInstanceAccessMetadata.Callers)}"]));

            return;
        }

        if (!Enum.IsDefined(access.Kind))
        {
            context.Result.Fail(new ValidationResult(
                S["Choose what the tool does."], [$"{memberPrefix}.{nameof(AIToolInstanceAccessMetadata.Kind)}"]));

            return;
        }

        if (access.Callers == AIToolCallers.Permissions && access.GetPermissionNames().Count == 0)
        {
            context.Result.Fail(new ValidationResult(
                S["Choose at least one permission that lets a caller call the tool."], [$"{memberPrefix}.{nameof(AIToolInstanceAccessMetadata.Permissions)}"]));
        }

        if (access.Callers != AIToolCallers.Anyone)
        {
            return;
        }

        var sourceAccess = _aiOptions.GetToolInstanceSourceAccess(context.Model.Source);
        var kind = sourceAccess.GetMinimumKind(context.Model).Max(access.Kind);

        if (!sourceAccess.IsAnyoneAllowed(kind))
        {
            context.Result.Fail(new ValidationResult(
                kind is AIToolKind.Destructive or AIToolKind.Security
                    ? S["A tool that destroys data or changes security settings cannot be open to anyone. Choose signed-in users or a permission."]
                    : S["This tool's source does not let anyone call its tools. Choose signed-in users or a permission."],
                [$"{memberPrefix}.{nameof(AIToolInstanceAccessMetadata.Callers)}"]));
        }
    }

    private void ValidateParameters(ValidatingContext<AIToolInstance> context)
    {
        var parameters = AIToolParameterBinder.GetParameters(context.Model);

        if (parameters.Count == 0)
        {
            return;
        }

        // Parameter support is opt-in per source, because only the source can place a resolved value.
        // Saving parameters against a source that declares no placements would produce a tool whose
        // parameters the model fills and the source then ignores, so it is rejected here instead.
        AIToolInstanceParameterCapabilities capabilities = null;

        if (!string.IsNullOrEmpty(context.Model.Source) &&
            _aiOptions.ToolInstanceSources.TryGetValue(context.Model.Source, out var entry))
        {
            capabilities = entry.Parameters;
        }

        foreach (var (index, error) in AIToolParameterValidator.Validate(parameters, capabilities))
        {
            var member = index >= 0
                ? $"{nameof(AIToolInstanceParametersMetadata.Parameters)}[{index}]"
                : nameof(AIToolInstanceParametersMetadata.Parameters);

            context.Result.Fail(new ValidationResult(S[error], [member]));
        }
    }

    private async Task ValidateUniqueNameAsync(ValidatingContext<AIToolInstance> context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.Model.Name))
        {
            return;
        }

        var catalog = _serviceProvider.GetService<ISourceCatalog<AIToolInstance>>();

        if (catalog is null)
        {
            return;
        }

        var existing = await catalog.GetAllAsync(cancellationToken);

        var duplicate = existing.Any(entry =>
            !string.Equals(entry.ItemId, context.Model.ItemId, StringComparison.Ordinal) &&
            string.Equals(entry.Name, context.Model.Name, StringComparison.OrdinalIgnoreCase));

        if (duplicate)
        {
            context.Result.Fail(new ValidationResult(
                S["A tool instance with this name already exists. The name must be unique."], [nameof(AIToolInstance.Name)]));
        }
    }

    private void EnsureCreatedDefaults(AIToolInstance instance)
    {
        if (instance.CreatedUtc == default)
        {
            instance.CreatedUtc = _timeProvider.GetUtcNow().UtcDateTime;
        }

        var user = _httpContextAccessor.HttpContext?.User;

        if (user == null)
        {
            return;
        }

        instance.OwnerId ??= user.FindFirstValue(ClaimTypes.NameIdentifier);
        instance.Author ??= user.Identity?.Name;
    }

    private static Task PopulateAsync(AIToolInstance instance, JsonNode data, bool isNew)
    {
        if (data is not JsonObject json)
        {
            return Task.CompletedTask;
        }

        if (isNew)
        {
            json.TryUpdateTrimmedStringValue(nameof(AIToolInstance.Source), value => instance.Source = value);
            json.TryUpdateTrimmedStringValue(nameof(AIToolInstance.Name), value => instance.Name = value);
        }

        json.TryUpdateTrimmedStringValue(nameof(AIToolInstance.Description), value => instance.Description = value);
        json.TryUpdateTrimmedStringValue(nameof(AIToolInstance.OwnerId), value => instance.OwnerId = value);
        json.TryUpdateTrimmedStringValue(nameof(AIToolInstance.Author), value => instance.Author = value);

        if (json.TryGetDateTimeValue(nameof(AIToolInstance.CreatedUtc), out var createdUtc))
        {
            instance.CreatedUtc = createdUtc;
        }

        MergeProperties(instance, json);

        return Task.CompletedTask;
    }

    private static void MergeProperties(AIToolInstance instance, JsonObject json)
    {
        if (!json.TryGetObjectValue(nameof(AIToolInstance.Properties), out var properties) || properties == null)
        {
            return;
        }

        var currentJson = JsonExtensions.FromObject(instance.Properties ?? new Dictionary<string, object>(), ExtensibleEntityExtensions.JsonSerializerOptions);
        var existingPropertiesSnapshot = currentJson.Clone();

        AIPropertiesMergeHelper.Merge(currentJson, properties);
        AIPropertiesMergeHelper.MergeNamedEntries(currentJson, existingPropertiesSnapshot);

        instance.Properties = JsonSerializer.Deserialize<Dictionary<string, object>>(currentJson, ExtensibleEntityExtensions.JsonSerializerOptions) ?? [];
    }
}
