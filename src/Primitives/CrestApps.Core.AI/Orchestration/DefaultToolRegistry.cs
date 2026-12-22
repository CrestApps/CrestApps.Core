using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// Provides dependency-aware tool registry lookups and relevance-based search using the shared
/// <see cref="ITextTokenizer"/>. Only the entries <see cref="IAIToolAccessGate"/> offers to the caller of the request
/// are returned: an entry without an <see cref="ToolRegistryEntry.AccessSubject"/> is dropped and logged.
/// </summary>
/// <remarks>
/// A remote tool (an MCP server's tool or an A2A agent's skill) never takes the name of a tool of the application (a tool
/// registered in code or one of its aliases, a tool instance or an agent), whether or not the caller is offered that
/// tool, and is offered only under a name every model provider accepts (see
/// <see cref="RemoteToolText.IsValidToolName"/>). A client tool never takes the name of a tool the caller may be offered,
/// in this request or another. A name of a tool the caller may not be offered counts as free, so a client cannot learn
/// from it that the tool exists: that tool never answers for the client's, since the gate keeps it from every request
/// and every call of this caller. Remote tools that share a name (ignoring case) are decided
/// among the remote tools the caller is offered, so a remote tool the caller may not use never knocks out one the caller
/// may: of an MCP tool and an A2A skill, the MCP tool is kept (MCP tools are pinned: one is offered only while it is
/// unchanged from the listing it was pinned from), and two MCP tools of different connections, or two A2A skills, are all
/// left out, since neither remote server is trusted over the other.
/// The outcome never depends on the order the tools are listed in. Remote tools are not renamed, so the selections and
/// pins that name them keep working.
/// </remarks>
internal sealed class DefaultToolRegistry : IToolRegistry
{
    private readonly IEnumerable<IToolRegistryProvider> _providers;
    private readonly AIToolDefinitionOptions _toolOptions;
    private readonly ITextTokenizer _tokenizer;
    private readonly IAIToolAccessGate _accessGate;
    private readonly IUserAccessor _userAccessor;
    private readonly IAIToolAuditSink _auditSink;
    private readonly INamedCatalog<AIToolInstance> _instanceCatalog;
    private readonly IAIProfileManager _profileManager;
    private readonly ILogger<DefaultToolRegistry> _logger;
    private readonly AIToolOfferNotes _offerNotes;
    private readonly IServiceProvider _services;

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
    /// <param name="instanceCatalog">The tool instances, whose names a client or remote tool may not take, or <see langword="null"/>.</param>
    /// <param name="profileManager">The profiles, whose agents' names a client or remote tool may not take, or <see langword="null"/>.</param>
    /// <param name="offerNotes">The reasons tools were not offered, for the audit record, or <see langword="null"/>.</param>
    /// <param name="services">The services of the request, used to read the rules of tool instances and agents, or <see langword="null"/>.</param>
    public DefaultToolRegistry(
        IEnumerable<IToolRegistryProvider> providers,
        IOptions<AIToolDefinitionOptions> toolOptions,
        ITextTokenizer tokenizer,
        IAIToolAccessGate accessGate,
        ILogger<DefaultToolRegistry> logger,
        IUserAccessor userAccessor = null,
        IAIToolAuditSink auditSink = null,
        INamedCatalog<AIToolInstance> instanceCatalog = null,
        IAIProfileManager profileManager = null,
        AIToolOfferNotes offerNotes = null,
        IServiceProvider services = null)
    {
        _services = services;
        _offerNotes = offerNotes;
        _instanceCatalog = instanceCatalog;
        _profileManager = profileManager;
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

        // The offer check runs first, so the remote tools that collide are counted among the ones this caller is
        // offered; the names they may not take are still read from every entry.
        var offeredEntries = await OfferedEntriesAsync(availableEntries, cancellationToken);

        var keptEntries = await DropShadowingToolsAsync(offeredEntries, availableEntries, cancellationToken);

        // Only a call to one of these waits for the client: its declarations alone could name a tool of the application.
        OfferedClientTools.Set(context, keptEntries);

        return keptEntries;
    }

    /// <summary>
    /// Drops the remote tools whose names are those of tools the application provides, whether or not the caller is
    /// offered them, the client tools whose names are those of tools the caller may be offered, and the remote tools whose
    /// names a model provider would refuse: a client tool (an AG-UI frontend tool, a WebMCP page tool), an MCP server's
    /// tool or an A2A agent's skill must never stand in for a tool of the application, the model must never have two tools
    /// of one name, and one remote tool with a bad name must not break every request that offers it.
    /// </summary>
    /// <remarks>
    /// Remote tools that share a name are counted among the offered ones only, so a remote server cannot knock out a tool
    /// the caller is offered by publishing a tool of the same name that the caller is not offered. Of those, an MCP tool
    /// wins over an A2A skill: MCP tools are pinned (one is offered only while its name, description and input schema are
    /// unchanged from what an administrator accepted), while an agent's skills are not pinned and may change at any time.
    /// Two MCP tools, or two A2A skills, of one name are all dropped,
    /// and an A2A skill is dropped whenever an MCP tool of its name is offered, even when that tool is dropped too.
    /// <para>
    /// The client declares its tools and sees which of them the model calls, so it would learn the names of tools hidden
    /// from the caller if one of those names dropped its tool. Such a name is therefore treated as any other free name.
    /// </para>
    /// </remarks>
    /// <param name="offeredEntries">The entries the caller is offered.</param>
    /// <param name="allEntries">The entries of every provider, offered or not, whose names are read.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The offered entries without the tools that collide or have a bad name.</returns>
    private async Task<List<ToolRegistryEntry>> DropShadowingToolsAsync(
        List<ToolRegistryEntry> offeredEntries,
        List<ToolRegistryEntry> allEntries,
        CancellationToken cancellationToken)
    {
        if (!offeredEntries.Any(entry => IsOutsideTool(entry)))
        {
            return offeredEntries;
        }

        var applicationNames = offeredEntries.Any(IsRemoteTool)
            ? await GetApplicationToolNamesAsync(allEntries, cancellationToken)
            : [];
        var takenClientNames = await GetTakenClientToolNamesAsync(offeredEntries, cancellationToken);

        // The offered remote tools of each name, by source. A tool the caller is not offered never decides for one it is.
        var mcpNameCounts = CountOfferedRemoteNames(offeredEntries, AIToolAccessSubjectType.McpTool);
        var a2aNameCounts = CountOfferedRemoteNames(offeredEntries, AIToolAccessSubjectType.A2AAgent);
        var kept = new List<ToolRegistryEntry>(offeredEntries.Count);

        foreach (var entry in offeredEntries)
        {
            if (!IsOutsideTool(entry))
            {
                kept.Add(entry);

                continue;
            }

            var isRemote = IsRemoteTool(entry);

            if (isRemote && !RemoteToolText.IsValidToolName(entry.Name))
            {
                if (ShouldWarn("name", entry))
                {
                    _logger.LogWarning(
                        "The tool '{ToolName}' of {Source} connection '{ConnectionId}' is not offered because its name is not 1 to 64 ASCII letters, digits, underscores or hyphens.",
                        RemoteToolText.LimitName(entry.Name),
                        entry.AccessSubject.Type,
                        entry.AccessSubject.SourceId ?? entry.SourceId);
                }

                continue;
            }

            if (isRemote && CollidesWithAnotherRemoteTool(entry, mcpNameCounts, a2aNameCounts, out var lostToMcpTool))
            {
                // Each problem is logged once per tool, not on every request.
                if (!ShouldWarn("remote", entry))
                {
                    continue;
                }

                if (lostToMcpTool)
                {
                    _logger.LogWarning(
                        "The tool '{ToolName}' of {Source} connection '{ConnectionId}' is not offered because a pinned tool of an MCP connection has the same name.",
                        entry.Name,
                        entry.AccessSubject.Type,
                        entry.AccessSubject.SourceId ?? entry.SourceId);
                }
                else
                {
                    _logger.LogWarning(
                        "The tool '{ToolName}' of {Source} connection '{ConnectionId}' is not offered because a tool of another remote connection has the same name.",
                        entry.Name,
                        entry.AccessSubject.Type,
                        entry.AccessSubject.SourceId ?? entry.SourceId);
                }

                continue;
            }

            if (!string.IsNullOrEmpty(entry.Name) &&
                (isRemote
                    ? applicationNames.Contains(entry.Name) || _toolOptions.TryGetTool(entry.Name, out _)
                    : takenClientNames.Contains(entry.Name)))
            {
                if (!ShouldWarn("application", entry))
                {
                    continue;
                }

                if (isRemote)
                {
                    _logger.LogWarning(
                        "The tool '{ToolName}' of {Source} connection '{ConnectionId}' is not offered because the application has a tool of the same name.",
                        entry.Name,
                        entry.AccessSubject.Type,
                        entry.AccessSubject.SourceId ?? entry.SourceId);
                }
                else
                {
                    _logger.LogWarning("The client tool '{ToolName}' is not offered because the application has a tool of the same name.", entry.Name);
                }

                continue;
            }

            kept.Add(entry);
        }

        return kept;
    }

    /// <summary>
    /// Counts the offered remote tools of one source under each valid name, ignoring case.
    /// </summary>
    private static Dictionary<string, int> CountOfferedRemoteNames(List<ToolRegistryEntry> offeredEntries, AIToolAccessSubjectType type)
    {
        return offeredEntries
            .Where(entry => entry.AccessSubject?.Type == type && RemoteToolText.IsValidToolName(entry.Name))
            .GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether an offered remote tool shares its name with another offered remote tool and is dropped: an MCP tool when
    /// another MCP tool has its name; an A2A skill when any MCP tool, or another A2A skill, has its name.
    /// </summary>
    /// <param name="entry">The remote tool.</param>
    /// <param name="mcpNameCounts">The offered MCP tools of each name.</param>
    /// <param name="a2aNameCounts">The offered A2A skills of each name.</param>
    /// <param name="lostToMcpTool">Set when the tool is an A2A skill dropped because an MCP tool has its name.</param>
    /// <returns><see langword="true"/> when the tool is dropped.</returns>
    private static bool CollidesWithAnotherRemoteTool(
        ToolRegistryEntry entry,
        Dictionary<string, int> mcpNameCounts,
        Dictionary<string, int> a2aNameCounts,
        out bool lostToMcpTool)
    {
        lostToMcpTool = false;

        mcpNameCounts.TryGetValue(entry.Name, out var mcpCount);

        if (entry.AccessSubject.Type == AIToolAccessSubjectType.McpTool)
        {
            return mcpCount > 1;
        }

        if (mcpCount > 0)
        {
            lostToMcpTool = true;

            return true;
        }

        return a2aNameCounts.TryGetValue(entry.Name, out var a2aCount) && a2aCount > 1;
    }

    /// <summary>
    /// Gets the names of the tools of the application, offered to this request or not, compared ignoring case the way
    /// tool names are matched: the entries of this request that come from the application, every tool instance and
    /// every agent. The tools registered in code, and their aliases, are looked up with
    /// <see cref="AIToolDefinitionOptions.TryGetTool"/>.
    /// </summary>
    private async Task<HashSet<string>> GetApplicationToolNamesAsync(List<ToolRegistryEntry> entries, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (!IsOutsideTool(entry) && !string.IsNullOrEmpty(entry.Name))
            {
                names.Add(entry.Name);
            }
        }

        if (_instanceCatalog is not null)
        {
            foreach (var instance in await _instanceCatalog.GetAllAsync(cancellationToken))
            {
                names.Add(instance.GetFunctionName());
            }
        }

        if (_profileManager is not null)
        {
            foreach (var agent in await _profileManager.GetAsync(AIProfileType.Agent, cancellationToken) ?? [])
            {
                if (!string.IsNullOrEmpty(agent?.Name))
                {
                    names.Add(agent.Name);
                }
            }
        }

        return names;
    }

    /// <summary>
    /// Gets the names of the request's client tools that a tool the caller may be offered has, compared ignoring case: a
    /// tool of this request, remote ones included, or a tool registered in code, a tool instance or an agent this request
    /// does not have but another, such as an agent's, may.
    /// </summary>
    /// <param name="offeredEntries">The entries the caller is offered.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The names no client tool may take.</returns>
    private async Task<HashSet<string>> GetTakenClientToolNamesAsync(List<ToolRegistryEntry> offeredEntries, CancellationToken cancellationToken)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var free = new HashSet<string>(
            offeredEntries.Where(entry => IsClientTool(entry) && !string.IsNullOrEmpty(entry.Name)).Select(entry => entry.Name),
            StringComparer.OrdinalIgnoreCase);

        if (free.Count == 0)
        {
            return taken;
        }

        void Take(string name)
        {
            if (free.Remove(name))
            {
                taken.Add(name);
            }
        }

        foreach (var entry in offeredEntries)
        {
            if (!IsClientTool(entry) && !string.IsNullOrEmpty(entry.Name))
            {
                Take(entry.Name);
            }
        }

        var caller = AIToolCaller.From(_userAccessor);

        foreach (var name in free.ToArray())
        {
            if (_toolOptions.TryGetTool(name, out var definition) &&
                await _accessGate.CanOfferAsync(AIToolAccessSubject.ForDefinition(definition), caller, cancellationToken))
            {
                Take(name);
            }
        }

        if (_instanceCatalog is not null)
        {
            var aiOptions = _services?.GetService<IOptions<AIOptions>>()?.Value;

            foreach (var instance in await _instanceCatalog.GetAllAsync(cancellationToken))
            {
                var name = instance.GetFunctionName();

                if (free.Contains(name) &&
                    await _accessGate.CanOfferAsync(aiOptions.CreateToolInstanceSubject(instance, name), caller, cancellationToken))
                {
                    Take(name);
                }
            }
        }

        if (_profileManager is not null)
        {
            foreach (var agent in await _profileManager.GetAsync(AIProfileType.Agent, cancellationToken) ?? [])
            {
                // An agent none of whose tools the caller may use is hidden from the caller too.
                if (!string.IsNullOrEmpty(agent?.Name) &&
                    free.Contains(agent.Name) &&
                    await _accessGate.CanOfferAsync(AIToolAccessSubject.ForAgentProfile(agent), caller, cancellationToken) &&
                    await AgentToolRegistryProvider.HasSomethingForTheCallerAsync(_services, agent, cancellationToken))
                {
                    Take(agent.Name);
                }
            }
        }

        return taken;
    }

    // The tools whose name problem was logged: each is logged once, not on every request. Bounded, so a server that
    // renames its tools on every listing cannot grow it without end.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _warnedTools = new(StringComparer.Ordinal);

    private const int MaxWarnedTools = 4096;

    internal static bool ShouldWarn(string reason, ToolRegistryEntry entry)
    {
        if (_warnedTools.Count >= MaxWarnedTools)
        {
            _warnedTools.Clear();
        }

        return _warnedTools.TryAdd($"{reason}|{entry.AccessSubject?.Type}|{entry.AccessSubject?.SourceId ?? entry.SourceId}|{entry.Name}", 0);
    }

    /// <summary>
    /// Whether an entry is a tool from outside the application: a client tool or a remote tool.
    /// </summary>
    private static bool IsOutsideTool(ToolRegistryEntry entry)
    {
        return IsClientTool(entry) || IsRemoteTool(entry);
    }

    /// <summary>
    /// Whether an entry is a tool the client runs: an AG-UI frontend tool or a WebMCP page tool, by its access subject.
    /// </summary>
    private static bool IsClientTool(ToolRegistryEntry entry)
    {
        return entry.AccessSubject?.Type == AIToolAccessSubjectType.ClientTool;
    }

    /// <summary>
    /// Whether an entry is a remote tool: an MCP server's tool or an A2A agent's skill, by its access subject.
    /// </summary>
    private static bool IsRemoteTool(ToolRegistryEntry entry)
    {
        return entry.AccessSubject?.Type is AIToolAccessSubjectType.McpTool or AIToolAccessSubjectType.A2AAgent;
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
        Dictionary<string, string> denied = null;

        foreach (var entry in entries)
        {
            if (entry.AccessSubject is null)
            {
                _logger.LogWarning(
                    "Tool '{ToolName}' from {Source} ({Id}) is not offered because its registry entry does not say who may call it. Set ToolRegistryEntry.AccessSubject in the provider that adds it.",
                    entry.Name, entry.Source, entry.Id);

                (denied ??= new(StringComparer.OrdinalIgnoreCase))[entry.Name] = AIToolOfferNotes.NoRule;

                continue;
            }

            if (await _accessGate.CanOfferAsync(entry.AccessSubject, caller, cancellationToken))
            {
                offered.Add(entry);
            }
            else
            {
                (denied ??= new(StringComparer.OrdinalIgnoreCase))[entry.Name] = entry.AccessSubject.Rule is null
                    ? AIToolOfferNotes.NoRule
                    : _offerNotes?.GetReason(entry.AccessSubject) ?? AIToolOfferNotes.NotAllowed;
            }
        }

        // Connections the providers left out whole, before their tools were listed, are recorded with the tools.
        if (_offerNotes?.TakeRefused() is { } refusedConnections)
        {
            denied ??= new(StringComparer.OrdinalIgnoreCase);

            foreach (var (name, reason) in refusedConnections)
            {
                denied.TryAdd(name, reason);
            }
        }

        // The tools the caller may not use are audited in one entry for the request, not one per tool.
        await AIToolAuditor.RecordOfferDenialsAsync(_auditSink, caller, (IReadOnlyDictionary<string, string>)denied, _logger, cancellationToken);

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

        // A client tool may have the name of a registered tool the caller may not use: that tool's dependencies are not its
        // own.
        if (IsClientTool(entry) || !_toolOptions.TryGetTool(entry.Name, out var definition))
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
