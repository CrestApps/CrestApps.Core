using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// Callers who are offered different capabilities of one MCP connection share the embeddings of those they have in
/// common, and never see a capability only another caller is offered.
/// </summary>
public sealed class McpCapabilityEmbeddingSharingTests
{
    private readonly InMemoryMcpCapabilityEmbeddingCacheProvider _cache = new(NullLogger<InMemoryMcpCapabilityEmbeddingCacheProvider>.Instance);

    /// <summary>
    /// Verifies that two callers who take turns embed each capability once, not on every turn.
    /// </summary>
    [Fact]
    public async Task CallersOfferedDifferentTools_EmbedEachToolOnce()
    {
        var generator = new RecordingGenerator("model-a");

        await GetNamesAsync(generator, "search", "delete");
        await GetNamesAsync(generator, "search", "report");
        await GetNamesAsync(generator, "search", "delete");
        await GetNamesAsync(generator, "search", "report");

        Assert.Equal("search,delete | report", string.Join(" | ", generator.Requests));
    }

    /// <summary>
    /// Verifies that each caller gets the entries of the capabilities they are offered only, each with its own vector.
    /// </summary>
    [Fact]
    public async Task ACaller_GetsOnlyTheCapabilitiesTheyAreOffered()
    {
        var generator = new RecordingGenerator("model-a");

        Assert.Equal("search,delete", await GetNamesAsync(generator, "search", "delete"));

        var entry = Assert.Single(await GetEntriesAsync(generator, "delete"));

        Assert.Equal("delete", entry.CapabilityName);
        Assert.Equal(RecordingGenerator.VectorOf("delete"), entry.Embedding);
        Assert.Empty(await GetEntriesAsync(generator));
    }

    /// <summary>
    /// Verifies that the vectors of one embedding model are not used for another, which would make every match wrong.
    /// </summary>
    [Fact]
    public async Task AnotherEmbeddingModel_EmbedsAgain()
    {
        var first = new RecordingGenerator("model-a");
        var second = new RecordingGenerator("model-b");

        await GetNamesAsync(first, "search");
        await GetNamesAsync(second, "search");

        Assert.Single(first.Requests);
        Assert.Single(second.Requests);
    }

    /// <summary>
    /// Verifies that an invalidated connection embeds all of its capabilities again.
    /// </summary>
    [Fact]
    public async Task Invalidate_ForgetsTheVectorsOfEveryCaller()
    {
        var generator = new RecordingGenerator("model-a");
        await GetNamesAsync(generator, "search", "delete");
        await GetNamesAsync(generator, "search", "report");

        _cache.Invalidate("conn-1");
        await GetNamesAsync(generator, "search", "delete");
        await GetNamesAsync(generator, "search", "report");

        Assert.Equal("search,delete | report | search,delete | report", string.Join(" | ", generator.Requests));
    }

    /// <summary>
    /// Verifies that a server that keeps changing its capabilities does not fill the memory: the old vectors are dropped
    /// once there are too many, and those of the current request stay.
    /// </summary>
    [Fact]
    public async Task TooManyVectors_DropsTheOldOnes_AndKeepsTheCurrentOnes()
    {
        var generator = new RecordingGenerator("model-a");
        var many = Enumerable.Range(0, InMemoryMcpCapabilityEmbeddingCacheProvider.MaxVectorsPerConnection).Select(index => $"tool-{index}").ToArray();

        await GetNamesAsync(generator, many);
        Assert.Equal($"{many[0]},search", await GetNamesAsync(generator, many[0], "search"));
        await GetNamesAsync(generator, many[0], "search");
        await GetNamesAsync(generator, many[1]);

        Assert.Equal(3, generator.Requests.Count);
        Assert.Equal("search", generator.Requests[1]);
        Assert.Equal(many[1], generator.Requests[2]);
    }

    private async Task<string> GetNamesAsync(RecordingGenerator generator, params string[] tools)
    {
        return string.Join(',', (await GetEntriesAsync(generator, tools)).Select(entry => entry.CapabilityName));
    }

    private Task<IReadOnlyList<McpCapabilityEmbeddingEntry>> GetEntriesAsync(RecordingGenerator generator, params string[] tools)
    {
        return _cache.GetOrCreateEmbeddingsAsync(
            [
                new McpServerCapabilities
                {
                    ConnectionId = "conn-1",
                    ConnectionDisplayText = "Server",
                    IsHealthy = true,
                    Tools = [.. tools.Select(tool => new McpServerCapability { Name = tool })],
                },
            ],
            generator,
            TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Records the texts it is asked to embed, separated by commas, and gives texts of even and odd length another vector.
    /// </summary>
    private sealed class RecordingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly EmbeddingGeneratorMetadata _metadata;

        public RecordingGenerator(string model)
        {
            _metadata = new EmbeddingGeneratorMetadata("test", defaultModelId: model);
        }

        public List<string> Requests { get; } = [];

        public static float[] VectorOf(string text)
        {
            return text.Length % 2 == 0 ? [1f, 0f] : [0f, 1f];
        }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions options = null,
            CancellationToken cancellationToken = default)
        {
            var texts = values.ToList();
            Requests.Add(string.Join(',', texts));

            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(texts.Select(text => new Embedding<float>(VectorOf(text)))));
        }

        public object GetService(Type serviceType, object serviceKey = null)
        {
            return serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata : null;
        }

        public void Dispose()
        {
        }
    }
}
