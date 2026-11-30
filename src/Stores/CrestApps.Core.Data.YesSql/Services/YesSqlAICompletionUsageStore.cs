using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Data.YesSql.Indexes.AIChat;
using Microsoft.Extensions.Options;
using YesSql;

using ISession = YesSql.ISession;

namespace CrestApps.Core.Data.YesSql.Services;

/// <summary>
/// YesSql-backed store for AI completion usage records.
/// </summary>
/// <remarks>
/// A usage record is written in a short session of its own, never in the caller's scoped session. The AI client records
/// usage after every call, often in the middle of long work: a write staged in the caller's session would be flushed by
/// the caller's next query, which opens a transaction that the caller then holds, with its connection, until its final
/// commit. The caller's session is also not thread-safe, and parallel AI calls that share a scope record their usage at
/// the same time. A record written on its own is also kept when the caller's work rolls back, as the AI call was still
/// made and billed.
/// </remarks>
public sealed class YesSqlAICompletionUsageStore : IAICompletionUsageStore
{
    private static readonly TimeSpan _writeTimeout = TimeSpan.FromSeconds(30);

    private readonly ISession _session;
    private readonly IStore _store;
    private readonly string _collectionName;

    /// <summary>
    /// Initializes a new instance of the <see cref="YesSqlAICompletionUsageStore"/> class.
    /// </summary>
    /// <param name="session">The scoped YesSql session, used to read usage records.</param>
    /// <param name="store">The YesSql store, used to write each usage record in a session of its own.</param>
    /// <param name="options">The YesSql store options.</param>
    public YesSqlAICompletionUsageStore(
        ISession session,
        IStore store,
        IOptions<YesSqlStoreOptions> options)
    {
        _session = session;
        _store = store;
        _collectionName = options.Value.AICollectionName;
    }

    /// <summary>
    /// Saves a usage record and commits it at once in a session of its own, so the caller's session gets no pending
    /// work. Safe to call from several threads at once.
    /// </summary>
    /// <param name="record">The usage record.</param>
    /// <param name="cancellationToken">
    /// The cancellation token. It is not used for the write: the AI call has been made, so its record is kept even when
    /// the caller stops waiting.
    /// </param>
    public async Task SaveAsync(
        AICompletionUsageRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        // The write ignores the caller's token but is bounded, so a database that is locked by the caller's own open
        // transaction (a single-writer database such as SQLite) fails the write instead of hanging the AI call.
        using var timeout = new CancellationTokenSource(_writeTimeout);

        await using var session = _store.CreateSession();

        await session.SaveAsync(record, false, _collectionName, timeout.Token);
        await session.SaveChangesAsync(timeout.Token);
    }

    /// <summary>
    /// Retrieves usage records captured within the optional UTC date range.
    /// </summary>
    /// <param name="startDateUtc">The inclusive UTC start date filter.</param>
    /// <param name="endDateUtc">The inclusive UTC end date filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyList<AICompletionUsageRecord>> GetAsync(
        DateTime? startDateUtc,
        DateTime? endDateUtc,
        CancellationToken cancellationToken = default)
    {
        var query = _session.Query<AICompletionUsageRecord, AICompletionUsageIndex>(collection: _collectionName);

        if (startDateUtc.HasValue)
        {
            var start = startDateUtc.Value.Date;
            query = query.Where(x => x.CreatedUtc >= start);
        }

        if (endDateUtc.HasValue)
        {
            var endExclusive = endDateUtc.Value.Date.AddDays(1);
            query = query.Where(x => x.CreatedUtc < endExclusive);
        }

        var records = await query.ListAsync(cancellationToken);

        return records.OrderByDescending(x => x.CreatedUtc).ToList();
    }
}
