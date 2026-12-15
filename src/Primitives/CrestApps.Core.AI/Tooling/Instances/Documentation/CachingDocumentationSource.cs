namespace CrestApps.Core.AI.Tooling.Instances.Documentation;

/// <summary>
/// A base class for documentation sources that materialize a full <see cref="DocumentationCorpus"/>
/// and answer queries from it. The corpus is built lazily on first use and cached in memory until it
/// expires, so derived sources only implement how the corpus is produced.
/// </summary>
/// <remarks>
/// An empty corpus is kept for at most <see cref="EmptyCorpusRetryInterval"/>. Derived sources turn a
/// failed download (a 403 from a WAF, a timeout, a 5xx) into an empty corpus, and caching that for the
/// full duration would answer every search with "no results" for as long as an hour after the site
/// recovered.
/// </remarks>
public abstract class CachingDocumentationSource : IDocumentationSource
{
    /// <summary>
    /// The longest an empty corpus is cached before the source tries to build it again.
    /// </summary>
    internal static readonly TimeSpan EmptyCorpusRetryInterval = TimeSpan.FromMinutes(1);

    private readonly TimeSpan _cacheDuration;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private DocumentationCorpus _corpus;
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;
    private TimeSpan _corpusLifetime;

    /// <summary>
    /// Initializes a new instance of the <see cref="CachingDocumentationSource"/> class.
    /// </summary>
    /// <param name="name">The unique logical name of the source.</param>
    /// <param name="cacheDuration">How long the built corpus is cached before it is refreshed.</param>
    /// <param name="timeProvider">The time provider.</param>
    protected CachingDocumentationSource(string name, TimeSpan cacheDuration, TimeProvider timeProvider)
    {
        Name = name;
        _cacheDuration = cacheDuration;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>
    /// Gets the maximum number of results this source contributes to a search.
    /// </summary>
    protected abstract int MaxResults { get; }

    /// <summary>
    /// Builds the documentation corpus that backs this source.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The materialized corpus.</returns>
    protected abstract Task<DocumentationCorpus> BuildCorpusAsync(CancellationToken cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DocumentationSearchResult>> SearchAsync(DocumentationSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return [];
        }

        var corpus = await GetCorpusAsync(cancellationToken);

        return corpus.Search(request.Query, Name, Math.Min(request.MaxResults, MaxResults));
    }

    private async Task<DocumentationCorpus> GetCorpusAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();

        if (_corpus is not null && now - _loadedAt < _corpusLifetime)
        {
            return _corpus;
        }

        await _loadLock.WaitAsync(cancellationToken);

        try
        {
            now = _timeProvider.GetUtcNow();

            if (_corpus is not null && now - _loadedAt < _corpusLifetime)
            {
                return _corpus;
            }

            _corpus = await BuildCorpusAsync(cancellationToken);
            _loadedAt = _timeProvider.GetUtcNow();
            _corpusLifetime = _corpus.Count == 0 && _cacheDuration > EmptyCorpusRetryInterval
                ? EmptyCorpusRetryInterval
                : _cacheDuration;

            return _corpus;
        }
        finally
        {
            _loadLock.Release();
        }
    }
}
