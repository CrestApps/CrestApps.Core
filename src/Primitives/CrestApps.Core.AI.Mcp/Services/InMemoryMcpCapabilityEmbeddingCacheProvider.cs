using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Mcp.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Keeps the embeddings of each connection's capabilities with a fingerprint of the capabilities they were made from.
/// Capabilities that changed since (a tool accepted, revoked or changed on the server) are embedded again, so a tool that
/// is no longer offered is never resolved from a stale embedding, whether or not the cache was invalidated.
/// </summary>
internal sealed class InMemoryMcpCapabilityEmbeddingCacheProvider : IMcpCapabilityEmbeddingCacheProvider
{
    private readonly ConcurrentDictionary<string, (string Fingerprint, McpCapabilityEmbeddingEntry[] Entries)> _cache = new(StringComparer.OrdinalIgnoreCase);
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

        foreach (var server in capabilities)
        {
            if (string.IsNullOrEmpty(server.ConnectionId))
            {
                continue;
            }

            var pendingTexts = new List<string>();
            var pendingMeta = new List<(string Name, string Description, McpCapabilityType Type)>();

            AddCapabilities(server.Tools, McpCapabilityType.Tool, pendingTexts, pendingMeta);
            AddCapabilities(server.Prompts, McpCapabilityType.Prompt, pendingTexts, pendingMeta);
            AddCapabilities(server.Resources, McpCapabilityType.Resource, pendingTexts, pendingMeta);
            AddCapabilities(server.ResourceTemplates, McpCapabilityType.ResourceTemplate, pendingTexts, pendingMeta);

            var fingerprint = ComputeFingerprint(pendingTexts, pendingMeta);

            if (_cache.TryGetValue(server.ConnectionId, out var cached) &&
                string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                allEntries.AddRange(cached.Entries);
                continue;
            }

            if (pendingTexts.Count == 0)
            {
                _cache[server.ConnectionId] = (fingerprint, []);
                continue;
            }

            try
            {
                using var usageScope = AIUsageScope.Begin(purpose: AIUsagePurposes.Indexing);
                var embeddings = await embeddingGenerator.GenerateAsync(pendingTexts, cancellationToken: cancellationToken);

                if (embeddings is null || embeddings.Count != pendingTexts.Count)
                {
                    _logger.LogWarning(
                        "Embedding generation returned unexpected count for MCP connection '{ConnectionId}'. Expected {Expected}, got {Actual}.",
                        server.ConnectionId,
                        pendingTexts.Count,
                        embeddings?.Count ?? 0);
                    continue;
                }

                var entries = new McpCapabilityEmbeddingEntry[pendingTexts.Count];

                for (var i = 0; i < pendingTexts.Count; i++)
                {
                    entries[i] = new McpCapabilityEmbeddingEntry
                    {
                        ConnectionId = server.ConnectionId,
                        ConnectionDisplayText = server.ConnectionDisplayText,
                        CapabilityName = pendingMeta[i].Name,
                        CapabilityDescription = pendingMeta[i].Description,
                        CapabilityType = pendingMeta[i].Type,
                        Embedding = DefaultMcpCapabilityResolver.NormalizeL2(embeddings[i].Vector.ToArray()),
                    };
                }

                _cache[server.ConnectionId] = (fingerprint, entries);
                allEntries.AddRange(entries);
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

    private static string ComputeFingerprint(List<string> texts, List<(string Name, string Description, McpCapabilityType Type)> meta)
    {
        var builder = new StringBuilder();

        for (var i = 0; i < texts.Count; i++)
        {
            builder.Append((int)meta[i].Type).Append('\u001f').Append(meta[i].Name).Append('\u001f').Append(texts[i]).Append('\u001e');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void AddCapabilities(
        IReadOnlyList<McpServerCapability> items,
        McpCapabilityType type,
        List<string> texts,
        List<(string Name, string Description, McpCapabilityType Type)> meta)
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

            texts.Add(string.IsNullOrWhiteSpace(item.Description) ? item.Name : $"{item.Name}: {item.Description}");
            meta.Add((item.Name, item.Description ?? string.Empty, type));
        }
    }
}
