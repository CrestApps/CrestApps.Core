using System.Diagnostics;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Mcp.Services;

internal sealed class DefaultMcpCapabilityResolver : IMcpCapabilityResolver
{
    private readonly ISourceCatalog<McpConnection> _store;
    private readonly IMcpServerMetadataCacheProvider _metadataProvider;
    private readonly IMcpCapabilityEmbeddingCacheProvider _embeddingCache;
    private readonly IAIClientFactory _aiClientFactory;
    private readonly IAIDeploymentManager _deploymentManager;
    private readonly ITextTokenizer _tokenizer;
    private readonly McpCapabilityResolverOptions _resolverOptions;
    private readonly ILogger<DefaultMcpCapabilityResolver> _logger;
    private readonly IAIToolAccessGate _accessGate;
    private readonly IUserAccessor _userAccessor;
    private readonly IMcpToolPinService _pinService;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMcpCapabilityResolver"/> class.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="metadataProvider">The metadata provider.</param>
    /// <param name="embeddingCache">The embedding cache.</param>
    /// <param name="aiClientFactory">The ai client factory.</param>
    /// <param name="deploymentManager">The deployment manager.</param>
    /// <param name="tokenizer">The tokenizer.</param>
    /// <param name="resolverOptions">The resolver options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="accessGate">
    /// The access gate, which decides whether the caller may use a connection before its server is asked for its
    /// capabilities, or <see langword="null"/> when none is registered: then no connection is asked.
    /// </param>
    /// <param name="userAccessor">The accessor of the caller, or <see langword="null"/> when there is none: then the caller is a visitor.</param>
    /// <param name="pinService">
    /// The service of the tools an administrator accepted, which gives the only tools of a connection that are resolved, or
    /// <see langword="null"/> when none is registered: then no tool is resolved, only prompts and resources.
    /// </param>
    public DefaultMcpCapabilityResolver(
        ISourceCatalog<McpConnection> store,
        IMcpServerMetadataCacheProvider metadataProvider,
        IMcpCapabilityEmbeddingCacheProvider embeddingCache,
        IAIClientFactory aiClientFactory,
        IAIDeploymentManager deploymentManager,
        ITextTokenizer tokenizer,
        IOptions<McpCapabilityResolverOptions> resolverOptions,
        ILogger<DefaultMcpCapabilityResolver> logger,
        IAIToolAccessGate accessGate = null,
        IUserAccessor userAccessor = null,
        IMcpToolPinService pinService = null)
    {
        _store = store;
        _metadataProvider = metadataProvider;
        _embeddingCache = embeddingCache;
        _aiClientFactory = aiClientFactory;
        _deploymentManager = deploymentManager;
        _tokenizer = tokenizer;
        _resolverOptions = resolverOptions.Value;
        _logger = logger;
        _accessGate = accessGate;
        _userAccessor = userAccessor;
        _pinService = pinService;
    }

    /// <summary>
    /// Resolves the operation.
    /// </summary>
    /// <param name="prompt">The prompt.</param>
    /// <param name="clientName">The client name.</param>
    /// <param name="mcpConnectionIds">The mcp connection ids.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<McpCapabilityResolutionResult> ResolveAsync(
        string prompt,
        string clientName,
        string[] mcpConnectionIds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prompt) || mcpConnectionIds is null || mcpConnectionIds.Length == 0)
        {
            return McpCapabilityResolutionResult.Empty;
        }

        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = CrestAppsTelemetry.OutcomeOk;

        try
        {
            var connections = await _store.GetAsync(mcpConnectionIds, cancellationToken);

            if (connections.Count == 0)
            {
                return McpCapabilityResolutionResult.Empty;
            }

            var capabilitiesList = new List<McpServerCapabilities>(connections.Count);
            var caller = AIToolCaller.From(_userAccessor);

            foreach (var connection in connections)
            {
                // A caller who may use none of a connection's tools must not make the application call its server with
                // the connection's stored credentials, the same rule the tool registry applies before listing tools.
                if (!await McpConnectionAccess.CanUseAsync(_accessGate, connection, caller, cancellationToken))
                {
                    continue;
                }

                try
                {
                    var capabilities = await _metadataProvider.GetCapabilitiesAsync(connection);

                    if (capabilities is not null)
                    {
                        capabilitiesList.Add(await WithAcceptedToolsAsync(connection, capabilities, caller, cancellationToken));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to get capabilities from MCP connection '{ConnectionId}' during pre-intent resolution.",
                        connection.ItemId);
                }
            }

            if (capabilitiesList.Count == 0)
            {
                return McpCapabilityResolutionResult.Empty;
            }

            var entries = BuildCapabilityEntries(capabilitiesList);

            if (entries.Count == 0)
            {
                return McpCapabilityResolutionResult.Empty;
            }

            if (entries.Count <= _resolverOptions.IncludeAllThreshold)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Capability count ({Count}) is within include-all threshold ({Threshold}). Returning all capabilities.",
                        entries.Count,
                        _resolverOptions.IncludeAllThreshold);
                }

                return BuildResult(entries, 1.0f);
            }

            var embeddingCandidates = await TryEmbeddingMatchAsync(
                prompt,
                clientName,
                capabilitiesList,
                entries,
                cancellationToken);

            var keywordCandidates = KeywordMatch(prompt, entries);

            // The embeddings are cached per connection, not per caller, so they may hold capabilities this caller is not
            // offered: one is resolved only when it is one of this caller's entries. They are left out before the merge,
            // where one could take the place of an offered capability with its name or a better match's place in the top.
            // Candidates are merged ignoring case, so they are matched to the entries the same way.
            var offered = entries
                .Select(entry => $"{entry.Type}\n{entry.ConnectionId}\n{entry.Name}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            embeddingCandidates?.RemoveAll(candidate => !offered.Contains($"{candidate.CapabilityType}\n{candidate.ConnectionId}\n{candidate.CapabilityName}"));

            var mergedCandidates = MergeCandidates(embeddingCandidates, keywordCandidates);

            if (mergedCandidates.Count > 0)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Hybrid resolution found {Count} candidate(s) (embedding: {EmbeddingCount}, keyword: {KeywordCount}).",
                        mergedCandidates.Count,
                        embeddingCandidates?.Count ?? 0,
                        keywordCandidates?.Count ?? 0);
                }

                return new McpCapabilityResolutionResult(mergedCandidates);
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("No capabilities matched user prompt via embedding or keyword strategies.");
            }

            return McpCapabilityResolutionResult.Empty;
        }
        catch (OperationCanceledException)
        {
            outcome = CrestAppsTelemetry.OutcomeCancelled;

            throw;
        }
        catch (Exception ex)
        {
            outcome = CrestAppsTelemetry.OutcomeError;

            _logger.LogWarning(ex, "MCP capability resolution failed. Continuing without pre-resolved capabilities.");

            return McpCapabilityResolutionResult.Empty;
        }
        finally
        {
            AITelemetry.McpToolResolutionDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                new KeyValuePair<string, object>(CrestAppsTelemetry.OperationTag, "capabilities"),
                new KeyValuePair<string, object>(CrestAppsTelemetry.OutcomeTag, outcome));
        }
    }

    private async Task<List<McpCapabilityCandidate>> TryEmbeddingMatchAsync(
        string prompt,
        string clientName,
        List<McpServerCapabilities> capabilitiesList,
        List<CapabilityEntry> entries,
        CancellationToken cancellationToken)
    {
        var embeddingGenerator = await CreateEmbeddingGeneratorAsync(clientName);

        if (embeddingGenerator is null)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("No embedding generator available. Falling back to keyword matching.");
            }

            return null;
        }

        var capabilityEmbeddings = await _embeddingCache.GetOrCreateEmbeddingsAsync(
            capabilitiesList,
            embeddingGenerator,
            cancellationToken);

        if (capabilityEmbeddings.Count == 0)
        {
            return null;
        }

        using var usageScope = AIUsageScope.Begin(purpose: AIUsagePurposes.Retrieval);
        var promptEmbeddings = await embeddingGenerator.GenerateAsync([prompt], cancellationToken: cancellationToken);

        if (promptEmbeddings is null || promptEmbeddings.Count == 0 || promptEmbeddings[0].Vector.Length == 0)
        {
            _logger.LogWarning("Failed to generate embedding for user prompt during capability resolution.");

            return null;
        }

        var promptVector = NormalizeL2(promptEmbeddings[0].Vector.ToArray());

        var candidates = new List<McpCapabilityCandidate>(
            Math.Clamp(_resolverOptions.TopK, 0, capabilityEmbeddings.Count));

        foreach (var embedding in capabilityEmbeddings)
        {
            var similarity = DotProduct(promptVector, embedding.Embedding);

            if (similarity >= _resolverOptions.SimilarityThreshold)
            {
                candidates.Add(new McpCapabilityCandidate
                {
                    ConnectionId = embedding.ConnectionId,
                    ConnectionDisplayText = embedding.ConnectionDisplayText,
                    CapabilityName = embedding.CapabilityName,
                    CapabilityDescription = embedding.CapabilityDescription,
                    CapabilityType = embedding.CapabilityType,
                    SimilarityScore = similarity,
                });
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Embedding-based matching found {Count} candidate(s) above threshold {Threshold}.",
                candidates.Count,
                _resolverOptions.SimilarityThreshold);
        }

        return candidates;
    }

    private List<McpCapabilityCandidate> KeywordMatch(string prompt, List<CapabilityEntry> entries)
    {
        var promptTokens = _tokenizer.Tokenize(prompt);

        if (promptTokens.Count == 0)
        {
            return null;
        }

        var candidates = new List<McpCapabilityCandidate>(
            Math.Clamp(_resolverOptions.TopK, 0, entries.Count));
        var tokensByText = new Dictionary<string, HashSet<string>>(
            entries.Count,
            StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (!tokensByText.TryGetValue(entry.Text, out var capabilityTokens))
            {
                capabilityTokens = _tokenizer.Tokenize(entry.Text);
                tokensByText.Add(entry.Text, capabilityTokens);
            }

            if (capabilityTokens.Count == 0)
            {
                continue;
            }

            var matchCount = 0;

            foreach (var token in promptTokens)
            {
                if (capabilityTokens.Contains(token))
                {
                    matchCount++;
                }
            }

            if (matchCount == 0)
            {
                continue;
            }

            var forwardScore = (float)matchCount / promptTokens.Count;
            var reverseScore = (float)matchCount / capabilityTokens.Count;
            var score = Math.Max(forwardScore, reverseScore);

            if (score >= _resolverOptions.KeywordMatchThreshold)
            {
                candidates.Add(new McpCapabilityCandidate
                {
                    ConnectionId = entry.ConnectionId,
                    ConnectionDisplayText = entry.ConnectionDisplayText,
                    CapabilityName = entry.Name,
                    CapabilityDescription = entry.Description,
                    CapabilityType = entry.Type,
                    SimilarityScore = score,
                });
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Keyword-based matching found {Count} candidate(s) above threshold {Threshold}.",
                candidates.Count,
                _resolverOptions.KeywordMatchThreshold);
        }

        return candidates;
    }

    private List<McpCapabilityCandidate> MergeCandidates(
        List<McpCapabilityCandidate> embeddingCandidates,
        List<McpCapabilityCandidate> keywordCandidates)
    {
        var capacity = (embeddingCandidates?.Count ?? 0) + (keywordCandidates?.Count ?? 0);
        var map = new Dictionary<string, McpCapabilityCandidate>(
            capacity,
            StringComparer.OrdinalIgnoreCase);

        AddToMap(map, embeddingCandidates);
        AddToMap(map, keywordCandidates);

        if (map.Count == 0)
        {
            return [];
        }

        var result = map.Values.ToList();
        result.Sort((a, b) => b.SimilarityScore.CompareTo(a.SimilarityScore));

        if (result.Count > _resolverOptions.TopK)
        {
            result.RemoveRange(_resolverOptions.TopK, result.Count - _resolverOptions.TopK);
        }

        return result;

        static void AddToMap(Dictionary<string, McpCapabilityCandidate> map, List<McpCapabilityCandidate> candidates)
        {
            if (candidates is null)
            {
                return;
            }

            foreach (var candidate in candidates)
            {
                var key = $"{candidate.ConnectionId}\0{candidate.CapabilityName}";

                if (!map.TryGetValue(key, out var existing) || candidate.SimilarityScore > existing.SimilarityScore)
                {
                    map[key] = candidate;
                }
            }
        }
    }

    private async Task<IEmbeddingGenerator<string, Embedding<float>>> CreateEmbeddingGeneratorAsync(string clientName)
    {
        if (string.IsNullOrEmpty(clientName))
        {
            return null;
        }

        var deployment = await _deploymentManager.ResolveSlotAsync(
            AIDeploymentSlotNames.Embedding,
            clientName: clientName);

        if (deployment is null)
        {
            return null;
        }

        return await _aiClientFactory.CreateEmbeddingGeneratorAsync(deployment);
    }

    /// <summary>
    /// Gets a copy of a server's capabilities with only the tools an administrator accepted, as the tool registry offers
    /// them: a tool nobody accepted, or one that changed since it was accepted, is neither resolved nor embedded.
    /// </summary>
    private async Task<McpServerCapabilities> WithAcceptedToolsAsync(McpConnection connection, McpServerCapabilities capabilities, AIToolCaller caller, CancellationToken cancellationToken)
    {
        IReadOnlyList<McpServerCapability> tools = [];

        if (_pinService is not null && capabilities.Tools is { Count: > 0 })
        {
            var accepted = await _pinService.GetAcceptedToolsAsync(connection, capabilities, cancellationToken);
            var offered = new List<McpServerCapability>(accepted.Count);

            // A tool is resolved for a caller only when the caller is offered it, by its own rule or the connection's:
            // a connection may be usable for one tool and not for the others.
            foreach (var tool in accepted)
            {
                // A tool without a name is never resolved, and has no rule to check.
                if (string.IsNullOrWhiteSpace(tool.Name))
                {
                    continue;
                }

                var subject = connection.CreateToolAccessSubject(tool.Name);

                if (_accessGate is null
                    ? subject.Rule?.IsAnonymousSafe == true
                    : await _accessGate.CanOfferAsync(subject, caller, cancellationToken))
                {
                    offered.Add(tool);
                }
            }

            tools = offered;
        }

        // The connection's own rule decides who may use its prompts and resources: a caller who may use the connection
        // only for one of its tools does not learn about them.
        var connectionSubject = connection.CreateConnectionAccessSubject();
        var canReadContent = _accessGate is null
            ? connectionSubject.Rule?.IsAnonymousSafe == true
            : await _accessGate.CanOfferAsync(connectionSubject, caller, cancellationToken);

        return new McpServerCapabilities
        {
            ConnectionId = capabilities.ConnectionId,
            ConnectionDisplayText = capabilities.ConnectionDisplayText,
            Tools = tools,
            Prompts = canReadContent ? capabilities.Prompts : [],
            Resources = canReadContent ? capabilities.Resources : [],
            ResourceTemplates = canReadContent ? capabilities.ResourceTemplates : [],
            FetchedUtc = capabilities.FetchedUtc,
            IsHealthy = capabilities.IsHealthy,
        };
    }

    private static List<CapabilityEntry> BuildCapabilityEntries(List<McpServerCapabilities> capabilitiesList)
    {
        var entries = new List<CapabilityEntry>();

        foreach (var server in capabilitiesList)
        {
            entries.EnsureCapacity(
                entries.Count +
                (server.Tools?.Count ?? 0) +
                (server.Prompts?.Count ?? 0) +
                (server.Resources?.Count ?? 0) +
                (server.ResourceTemplates?.Count ?? 0));

            AddEntries(entries, server, server.Tools, McpCapabilityType.Tool);
            AddEntries(entries, server, server.Prompts, McpCapabilityType.Prompt);
            AddEntries(entries, server, server.Resources, McpCapabilityType.Resource);
            AddEntries(entries, server, server.ResourceTemplates, McpCapabilityType.ResourceTemplate);
        }

        return entries;

        static void AddEntries(
            List<CapabilityEntry> entries,
            McpServerCapabilities server,
            IReadOnlyList<McpServerCapability> items,
            McpCapabilityType type)
        {
            if (items is null)
            {
                return;
            }

            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Name))
                {
                    continue;
                }

                var uriText = item.UriTemplate ?? item.Uri;

                entries.Add(new CapabilityEntry
                {
                    ConnectionId = server.ConnectionId,
                    ConnectionDisplayText = server.ConnectionDisplayText,
                    Name = item.Name,
                    Description = item.Description ?? string.Empty,
                    Type = type,
                    Text = BuildCapabilityText(item.Name, uriText, item.Description),
                });
            }
        }
    }

    /// <summary>
    /// Builds the exact text representation used for keyword tokenization.
    /// </summary>
    /// <param name="name">The capability name.</param>
    /// <param name="uriText">The optional resource URI or URI template.</param>
    /// <param name="description">The optional capability description.</param>
    /// <returns>The capability text.</returns>
    private static string BuildCapabilityText(
        string name,
        string uriText,
        string description)
    {
        if (!string.IsNullOrWhiteSpace(uriText))
        {
            if (!string.IsNullOrWhiteSpace(description))
            {
                return $"{name}: {uriText}: {description}";
            }

            return string.Concat(name, ": ", uriText);
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            return string.Concat(name, ": ", description);
        }

        return name;
    }

    private static McpCapabilityResolutionResult BuildResult(List<CapabilityEntry> entries, float score)
    {
        var candidates = new List<McpCapabilityCandidate>(entries.Count);

        foreach (var entry in entries)
        {
            candidates.Add(new McpCapabilityCandidate
            {
                ConnectionId = entry.ConnectionId,
                ConnectionDisplayText = entry.ConnectionDisplayText,
                CapabilityName = entry.Name,
                CapabilityDescription = entry.Description,
                CapabilityType = entry.Type,
                SimilarityScore = score,
            });
        }

        return new McpCapabilityResolutionResult(candidates);
    }

    internal static float[] NormalizeL2(float[] vector)
    {
        var sumOfSquares = 0f;

        for (var i = 0; i < vector.Length; i++)
        {
            sumOfSquares += vector[i] * vector[i];
        }

        var magnitude = MathF.Sqrt(sumOfSquares);

        if (magnitude == 0f)
        {
            return vector;
        }

        var normalized = new float[vector.Length];

        for (var i = 0; i < vector.Length; i++)
        {
            normalized[i] = vector[i] / magnitude;
        }

        return normalized;
    }

    internal static float DotProduct(float[] vectorA, float[] vectorB)
    {
        if (vectorA.Length != vectorB.Length || vectorA.Length == 0)
        {
            return 0f;
        }

        var result = 0f;

        for (var i = 0; i < vectorA.Length; i++)
        {
            result += vectorA[i] * vectorB[i];
        }

        return result;
    }

    private struct CapabilityEntry
    {
        public string ConnectionId;
        public string ConnectionDisplayText;
        public string Name;
        public string Description;
        public McpCapabilityType Type;
        public string Text;
    }
}
