using System.Collections.Concurrent;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Mcp.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Keeps the vector of each capability text of a connection, for each embedding model, so callers who are offered
/// different capabilities of one connection share the vectors of those they have in common. The entries of a caller are
/// built from the capabilities passed for that caller only: the cache holds vectors, never which capabilities exist, so a
/// tool that is not offered to the caller, or no longer offered to anyone, is never resolved from it.
/// </summary>
internal sealed class InMemoryMcpCapabilityEmbeddingCacheProvider : IMcpCapabilityEmbeddingCacheProvider
{
    /// <summary>
    /// The most vectors kept for one connection. A server that keeps changing its descriptions would otherwise fill the
    /// memory: past it, the connection's vectors are dropped, except those of the current request.
    /// </summary>
    internal const int MaxVectorsPerConnection = 2000;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<(string Model, string Text), float[]>> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<InMemoryMcpCapabilityEmbeddingCacheProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryMcpCapabilityEmbeddingCacheProvider"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public InMemoryMcpCapabilityEmbeddingCacheProvider(ILogger<InMemoryMcpCapabilityEmbeddingCacheProvider> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Gets or create embeddings.
    /// </summary>
    /// <param name="capabilities">The capabilities.</param>
    /// <param name="embeddingGenerator">The embedding generator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyList<McpCapabilityEmbeddingEntry>> GetOrCreateEmbeddingsAsync(
        IReadOnlyList<McpServerCapabilities> capabilities,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(embeddingGenerator);

        var allEntries = new List<McpCapabilityEmbeddingEntry>();
        var model = GetModelKey(embeddingGenerator);

        foreach (var server in capabilities)
        {
            if (string.IsNullOrEmpty(server.ConnectionId))
            {
                continue;
            }

            var offered = new List<(string Name, string Description, McpCapabilityType Type, string Text)>();

            AddCapabilities(server.Tools, McpCapabilityType.Tool, offered);
            AddCapabilities(server.Prompts, McpCapabilityType.Prompt, offered);
            AddCapabilities(server.Resources, McpCapabilityType.Resource, offered);
            AddCapabilities(server.ResourceTemplates, McpCapabilityType.ResourceTemplate, offered);

            if (offered.Count == 0)
            {
                continue;
            }

            try
            {
                var vectors = await GetVectorsAsync(
                    server.ConnectionId,
                    model,
                    [.. offered.Select(capability => capability.Text).Distinct(StringComparer.Ordinal)],
                    embeddingGenerator,
                    cancellationToken);

                if (vectors is null)
                {
                    continue;
                }

                foreach (var capability in offered)
                {
                    allEntries.Add(new McpCapabilityEmbeddingEntry
                    {
                        ConnectionId = server.ConnectionId,
                        ConnectionDisplayText = server.ConnectionDisplayText,
                        CapabilityName = capability.Name,
                        CapabilityDescription = capability.Description,
                        CapabilityType = capability.Type,
                        Embedding = vectors[capability.Text],
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to generate embeddings for MCP connection '{ConnectionId}'. Capabilities from this connection will be excluded from semantic matching.",
                    server.ConnectionId);
            }
        }

        return allEntries;
    }

    /// <summary>
    /// Invalidates the operation.
    /// </summary>
    /// <param name="connectionId">The connection id.</param>
    public void Invalidate(string connectionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        _cache.TryRemove(connectionId, out _);
    }

    /// <summary>
    /// Gets the vector of each text, generating only those the connection has none of yet.
    /// </summary>
    /// <param name="connectionId">The connection the texts come from.</param>
    /// <param name="model">The key of the embedding model.</param>
    /// <param name="texts">The distinct texts.</param>
    /// <param name="embeddingGenerator">The embedding generator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The vectors by text, or <see langword="null"/> when the generator did not return one for each text.</returns>
    private async Task<Dictionary<string, float[]>> GetVectorsAsync(
        string connectionId,
        string model,
        List<string> texts,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        CancellationToken cancellationToken)
    {
        var cached = _cache.GetOrAdd(connectionId, _ => new());
        var vectors = new Dictionary<string, float[]>(texts.Count, StringComparer.Ordinal);
        var missing = new List<string>();

        foreach (var text in texts)
        {
            if (cached.TryGetValue((model, text), out var vector))
            {
                vectors[text] = vector;
            }
            else
            {
                missing.Add(text);
            }
        }

        if (missing.Count == 0)
        {
            return vectors;
        }

        using var usageScope = AIUsageScope.Begin(purpose: AIUsagePurposes.Indexing);
        var embeddings = await embeddingGenerator.GenerateAsync(missing, cancellationToken: cancellationToken);

        if (embeddings is null || embeddings.Count != missing.Count)
        {
            _logger.LogWarning(
                "Embedding generation returned unexpected count for MCP connection '{ConnectionId}'. Expected {Expected}, got {Actual}.",
                connectionId,
                missing.Count,
                embeddings?.Count ?? 0);

            return null;
        }

        for (var i = 0; i < missing.Count; i++)
        {
            vectors[missing[i]] = DefaultMcpCapabilityResolver.NormalizeL2(embeddings[i].Vector.ToArray());
        }

        if (cached.Count + missing.Count > MaxVectorsPerConnection)
        {
            cached.Clear();
            missing = texts;
        }

        foreach (var text in missing)
        {
            cached[(model, text)] = vectors[text];
        }

        return vectors;
    }

    /// <summary>
    /// Gets a key of the model the generator uses, because the vectors of two models cannot be compared.
    /// </summary>
    private static string GetModelKey(IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator)
    {
        var metadata = embeddingGenerator.GetService<EmbeddingGeneratorMetadata>();

        return metadata is null
            ? string.Empty
            : string.Join('\n', metadata.ProviderName, metadata.ProviderUri, metadata.DefaultModelId, metadata.DefaultModelDimensions);
    }

    private static void AddCapabilities(
        IReadOnlyList<McpServerCapability> items,
        McpCapabilityType type,
        List<(string Name, string Description, McpCapabilityType Type, string Text)> capabilities)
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

            var text = string.IsNullOrWhiteSpace(item.Description)
                ? item.Name
                : $"{item.Name}: {item.Description}";

            capabilities.Add((item.Name, item.Description ?? string.Empty, type, text));
        }
    }
}
