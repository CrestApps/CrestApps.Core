using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Data.EntityCore.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Data.EntityCore.Services;

/// <summary>
/// Entity Framework Core-backed store for AI completion usage records.
/// </summary>
/// <remarks>
/// A usage record is written through a database context of its own, never through the caller's scoped context. The AI
/// client records usage after every call, often in the middle of long work: a record added to the caller's context would
/// wait for the caller's commit, the scoped context is not thread-safe while parallel AI calls that share a scope record
/// their usage at the same time, and a record written on its own is kept when the caller's work rolls back, as the AI
/// call was still made and billed.
/// </remarks>
public sealed class EntityCoreAICompletionUsageStore : IAICompletionUsageStore
{
    private static readonly TimeSpan _writeTimeout = TimeSpan.FromSeconds(30);

    private readonly CrestAppsEntityDbContext _dbContext;
    private readonly IServiceScopeFactory _scopeFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="EntityCoreAICompletionUsageStore"/> class.
    /// </summary>
    /// <param name="dbContext">The scoped Entity Framework Core database context, used to read usage records.</param>
    /// <param name="scopeFactory">The scope factory, used to write each usage record through a context of its own.</param>
    public EntityCoreAICompletionUsageStore(
        CrestAppsEntityDbContext dbContext,
        IServiceScopeFactory scopeFactory)
    {
        _dbContext = dbContext;
        _scopeFactory = scopeFactory;
    }

    /// <summary>
    /// Saves a usage record and commits it at once through a database context of its own, so the caller's context gets
    /// no pending work. Safe to call from several threads at once.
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

        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CrestAppsEntityDbContext>();

        dbContext.AICompletionUsageRecords.Add(new AICompletionUsageStoreRecord
        {
            Document = new DocumentRecord
            {
                Type = typeof(AICompletionUsageRecord).FullName!,
                Content = EntityCoreStoreSerializer.Serialize(record),
            },
            CreatedUtc = record.CreatedUtc,
            SessionId = record.SessionId,
            InteractionId = record.InteractionId,
        });

        // Bounded, so a database locked by the caller's own open transaction (a single-writer database such as SQLite)
        // fails the write instead of hanging the AI call.
        using var timeout = new CancellationTokenSource(_writeTimeout);

        await dbContext.SaveChangesAsync(timeout.Token);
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
        var query = _dbContext.AICompletionUsageRecords
            .AsNoTracking()
            .Include(x => x.Document)
            .AsQueryable();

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

        var records = await query
            .OrderByDescending(x => x.CreatedUtc)
            .ToListAsync(cancellationToken);

        return records
            .Select(record => EntityCoreStoreSerializer.Deserialize<AICompletionUsageRecord>(record.Document.Content))
            .ToList();
    }
}
