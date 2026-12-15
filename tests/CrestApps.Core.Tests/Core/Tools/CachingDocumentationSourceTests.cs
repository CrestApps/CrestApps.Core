using CrestApps.Core.AI.Tooling.Instances.Documentation;

namespace CrestApps.Core.Tests.Core.Tools;

/// <summary>
/// Covers how long <see cref="CachingDocumentationSource"/> keeps the corpus it built.
/// </summary>
/// <remarks>
/// Sources turn a failed download into an empty corpus. Keeping that for the full cache duration answered every
/// search with "No documentation results were found" for up to an hour after a single 403, timeout or 5xx.
/// </remarks>
public sealed class CachingDocumentationSourceTests
{
    private static readonly DocumentationCorpus _populated = new([new("https://docs.test/a", "Content Types", "content types")]);

    private static readonly DocumentationCorpus _empty = new([]);

    /// <summary>
    /// Verifies that an empty corpus is built again once the retry interval passes, not after the full duration.
    /// </summary>
    [Fact]
    public async Task EmptyCorpus_IsRebuiltAfterTheRetryInterval()
    {
        var clock = new ManualTimeProvider();
        var source = new StubSource(TimeSpan.FromHours(1), clock, _empty, _populated);

        Assert.Empty(await SearchAsync(source));

        clock.Advance(CachingDocumentationSource.EmptyCorpusRetryInterval - TimeSpan.FromSeconds(1));
        Assert.Empty(await SearchAsync(source));
        Assert.Equal(1, source.Builds);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Single(await SearchAsync(source));
        Assert.Equal(2, source.Builds);
    }

    /// <summary>
    /// Verifies that a populated corpus is still kept for the full cache duration.
    /// </summary>
    [Fact]
    public async Task PopulatedCorpus_IsKeptForTheFullDuration()
    {
        var clock = new ManualTimeProvider();
        var source = new StubSource(TimeSpan.FromHours(1), clock, _populated, _populated);

        await SearchAsync(source);

        clock.Advance(TimeSpan.FromMinutes(59));
        await SearchAsync(source);
        Assert.Equal(1, source.Builds);

        clock.Advance(TimeSpan.FromMinutes(2));
        await SearchAsync(source);
        Assert.Equal(2, source.Builds);
    }

    /// <summary>
    /// Verifies that a cache duration shorter than the retry interval also applies to an empty corpus.
    /// </summary>
    [Fact]
    public async Task EmptyCorpus_WithAShorterCacheDuration_UsesTheCacheDuration()
    {
        var clock = new ManualTimeProvider();
        var source = new StubSource(TimeSpan.FromSeconds(10), clock, _empty, _populated);

        await SearchAsync(source);

        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Single(await SearchAsync(source));
        Assert.Equal(2, source.Builds);
    }

    private static Task<IReadOnlyList<DocumentationSearchResult>> SearchAsync(StubSource source)
        => source.SearchAsync(new DocumentationSearchRequest("content types") { MaxResults = 5 }, TestContext.Current.CancellationToken);

    private sealed class StubSource : CachingDocumentationSource
    {
        private readonly DocumentationCorpus[] _corpora;

        public StubSource(TimeSpan cacheDuration, TimeProvider timeProvider, params DocumentationCorpus[] corpora)
            : base("stub", cacheDuration, timeProvider)
        {
            _corpora = corpora;
        }

        public int Builds { get; private set; }

        protected override int MaxResults => 5;

        protected override Task<DocumentationCorpus> BuildCorpusAsync(CancellationToken cancellationToken)
        {
            var corpus = _corpora[Math.Min(Builds, _corpora.Length - 1)];
            Builds++;

            return Task.FromResult(corpus);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
