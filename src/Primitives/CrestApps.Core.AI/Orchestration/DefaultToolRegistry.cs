using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// Provides dependency-aware tool registry lookups and relevance-based search using the shared
/// <see cref="ITextTokenizer"/>. Only the entries <see cref="IAIToolAccessGate"/> offers to the caller of the request
/// are returned: an entry without an <see cref="ToolRegistryEntry.AccessSubject"/> is dropped and logged.
/// </summary>
internal sealed class DefaultToolRegistry : IToolRegistry
{
    private readonly IEnumerable<IToolRegistryProvider> _providers;
    private readonly AIToolDefinitionOptions _toolOptions;
    private readonly ITextTokenizer _tokenizer;
    private readonly IAIToolAccessGate _accessGate;
    private readonly IUserAccessor _userAccessor;
    private readonly IAIToolAuditSink _auditSink;
    private readonly INamedCatalog<AIToolInstance> _instanceCatalog;
    private readonly ILogger<DefaultToolRegistry> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultToolRegistry"/> class.
    /// </summary>
    /// <param name="providers">The tool registry providers.</param>
    /// <param name="toolOptions">The tool definition options.</param>
    /// <param name="tokenizer">The tokenizer.</param>
    /// <param name="accessGate">The access gate, which decides which entries are offered to the caller.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="userAccessor">The accessor of the caller, or <see langword="null"/> when there is none: then the caller is a visitor.</param>
    /// <param name="auditSink">The audit sink, which records the tools a request does not offer, or <see langword="null"/>.</param>
    /// <param name="instanceCatalog">The tool instances, whose names a client tool may not take, or <see langword="null"/>.</param>
    public DefaultToolRegistry(
        IEnumerable<IToolRegistryProvider> providers,
        IOptions<AIToolDefinitionOptions> toolOptions,
        ITextTokenizer tokenizer,
        IAIToolAccessGate accessGate,
        ILogger<DefaultToolRegistry> logger,
        IUserAccessor userAccessor = null,
        IAIToolAuditSink auditSink = null,
        INamedCatalog<AIToolInstance> instanceCatalog = null)
    {
        _instanceCatalog = instanceCatalog;
        _auditSink = auditSink;
        _providers = providers;
        _toolOptions = toolOptions.Value;
        _tokenizer = tokenizer;
        _accessGate = accessGate;
        _userAccessor = userAccessor;
        _logger = logger;
    }

    /// <summary>
    /// Gets the entries of every provider that the caller of the request may be offered, with the dependencies of
    /// each.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The offered entries.</returns>
    public async Task<IReadOnlyList<ToolRegistryEntry>> GetAllAsync(
        AICompletionContext context,
        CancellationToken cancellationToken = default)
    {
        var availableEntries = await GetAvailableEntriesAsync(context, cancellationToken);

        if (availableEntries.Count == 0)
        {
            if (context is not null)
            {
                context.AdditionalProperties.Remove(AICompletionContextKeys.DependencyToolNames);
            }

            return availableEntries;
        }

        var entriesByName = new Dictionary<string, List<ToolRegistryEntry>>(
            availableEntries.Count,
            StringComparer.OrdinalIgnoreCase);

        foreach (var entry in availableEntries)
        {
            if (!entriesByName.TryGetValue(entry.Name, out var entries))
            {
                entries = [];
                entriesByName.Add(entry.Name, entries);
            }

            entries.Add(entry);
        }

        var resolvedEntries = new List<ToolRegistryEntry>(availableEntries.Count);
        var resolvedEntryIds = new HashSet<string>(
            availableEntries.Count,
            StringComparer.OrdinalIgnoreCase);
        var dependencyToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in availableEntries)
        {
            AddEntryWithDependencies(entry, entriesByName, resolvedEntryIds, resolvedEntries, dependencyToolNames);
        }

        if (context is not null)
        {
            if (dependencyToolNames.Count > 0)
            {
                context.AdditionalProperties[AICompletionContextKeys.DependencyToolNames] = dependencyToolNames.ToArray();
            }
            else
            {
                context.AdditionalProperties.Remove(AICompletionContextKeys.DependencyToolNames);
            }
        }

        return resolvedEntries;
    }

    /// <summary>
    /// Searchs the operation.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="topK">The top k.</param>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyList<ToolRegistryEntry>> SearchAsync(
        string query,
        int topK,
        AICompletionContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var allEntries = await GetAllAsync(context, cancellationToken);

        if (allEntries.Count == 0)
        {
            return [];
        }

        var queryTokens = _tokenizer.Tokenize(query);

        if (queryTokens.Count == 0)
        {
            return allEntries.Take(topK).ToList();
        }

        var scored = new List<(ToolRegistryEntry Entry, double Score)>();

        foreach (var entry in allEntries)
        {
            var score = ComputeRelevanceScore(queryTokens, entry);

            scored.Add((entry, score));
        }

        return scored
            .OrderByDescending(s => s.Score)
            .Take(topK)
            .Select(s => s.Entry)
            .ToList();
    }

    private double ComputeRelevanceScore(HashSet<string> queryTokens, ToolRegistryEntry entry)
    {
        return ToolRelevanceScoper.Score(queryTokens, _tokenizer.Tokenize(entry.Name + " " + (entry.Description ?? string.Empty)));
    }

    private async Task<List<ToolRegistryEntry>> GetAvailableEntriesAsync(
        AICompletionContext context,
        CancellationToken cancellationToken)
    {
        var availableEntries = new List<ToolRegistryEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in _providers)
        {
            try
            {
                var entries = await provider.GetToolsAsync(context, cancellationToken);

                if (entries is null || entries.Count == 0)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    var deduplicationKey = entry.Id ?? entry.Name;

                    if (string.IsNullOrWhiteSpace(deduplicationKey) || seen.Add(deduplicationKey))
                    {
                        availableEntries.Add(entry);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Tool registry provider {ProviderType} failed. Skipping.", provider.GetType().Name);
            }
        }

        return await OfferedEntriesAsync(await DropShadowingClientToolsAsync(availableEntries, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Drops the tools a client declares (AG-UI client tools, WebMCP page tools) whose names are those of tools the
    /// application provides, whether or not the caller is offered them: a client must never stand in for a tool of the
    /// application, and the model must never have two tools of one name.
    /// </summary>
    /// <param name="entries">The entries of every provider.</param>
    /// <returns>The entries without the client tools that collide.</returns>
    private async Task<List<ToolRegistryEntry>> DropShadowingClientToolsAsync(List<ToolRegistryEntry> entries, CancellationToken cancellationToken)
    {
        if (!entries.Any(entry => entry.AccessSubject?.Type == AIToolAccessSubjectType.ClientTool))
        {
            return entries;
        }

        // A client tool may not take the name of any tool the application has, offered to this request or not: the
        // entries of this request, every registered tool and alias, and every tool instance.
        var serverNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (entry.AccessSubject?.Type != AIToolAccessSubjectType.ClientTool && !string.IsNullOrEmpty(entry.Name))
            {
                serverNames.Add(entry.Name);
            }
        }

        if (_instanceCatalog is not null)
        {
            foreach (var instance in await _instanceCatalog.GetAllAsync(cancellationToken))
            {
                serverNames.Add(instance.GetFunctionName());
            }
        }

        var kept = new List<ToolRegistryEntry>(entries.Count);

        foreach (var entry in entries)
        {
            if (entry.AccessSubject?.Type == AIToolAccessSubjectType.ClientTool &&
                (serverNames.Contains(entry.Name) || _toolOptions.TryGetTool(entry.Name, out _)))
            {
                _logger.LogWarning("The client tool '{ToolName}' is not offered because the application has a tool of the same name.", entry.Name);

                continue;
            }

            kept.Add(entry);
        }

        return kept;
    }

    private async Task<List<ToolRegistryEntry>> OfferedEntriesAsync(List<ToolRegistryEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return entries;
        }

        // The caller is whoever owns the request now: a person, a visitor (a null principal is one), or the service
        // identity background work runs as. A tool the caller may not use leaves no trace: not in the tool list, not in
        // the plan, not in the system prompt, not in a search.
        var caller = AIToolCaller.From(_userAccessor);
        var offered = new List<ToolRegistryEntry>(entries.Count);
        List<string> denied = null;

        foreach (var entry in entries)
        {
            if (entry.AccessSubject is null)
            {
                _logger.LogWarning(
                    "Tool '{ToolName}' from {Source} ({Id}) is not offered because its registry entry does not say who may call it. Set ToolRegistryEntry.AccessSubject in the provider that adds it.",
                    entry.Name, entry.Source, entry.Id);

                (denied ??= []).Add(entry.Name);

                continue;
            }

            if (await _accessGate.CanOfferAsync(entry.AccessSubject, caller, cancellationToken))
            {
                offered.Add(entry);
            }
            else
            {
                (denied ??= []).Add(entry.Name);
            }
        }

        // The tools the caller may not use are audited in one entry for the request, not one per tool.
        await AIToolAuditor.RecordOfferDenialsAsync(_auditSink, caller, denied, _logger, cancellationToken);

        return offered;
    }

    private void AddEntryWithDependencies(
        ToolRegistryEntry entry,
        IReadOnlyDictionary<string, List<ToolRegistryEntry>> entriesByName,
        ISet<string> resolvedEntryIds,
        ICollection<ToolRegistryEntry> resolvedEntries,
        ISet<string> dependencyToolNames)
    {
        var entryId = entry.Id ?? entry.Name;

        if (string.IsNullOrWhiteSpace(entryId) || !resolvedEntryIds.Add(entryId))
        {
            return;
        }

        resolvedEntries.Add(entry);

        if (!_toolOptions.TryGetTool(entry.Name, out var definition))
        {
            return;
        }

        foreach (var declaredDependencyName in definition.Dependencies)
        {
            // A dependency may still be declared under the earlier name of a tool that was renamed.
            var dependencyName = _toolOptions.ResolveToolName(declaredDependencyName);

            if (string.IsNullOrWhiteSpace(dependencyName) ||
                !entriesByName.TryGetValue(dependencyName, out var dependencyEntries))
            {
                continue;
            }

            dependencyToolNames.Add(dependencyName);

            foreach (var dependencyEntry in dependencyEntries)
            {
                AddEntryWithDependencies(
                    dependencyEntry,
                    entriesByName,
                    resolvedEntryIds,
                    resolvedEntries,
                    dependencyToolNames);
            }
        }
    }
}
