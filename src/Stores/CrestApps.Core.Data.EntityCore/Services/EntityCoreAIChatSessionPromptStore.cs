using CrestApps.Core.AI;
using CrestApps.Core.AI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Data.EntityCore.Services;

public sealed class EntityCoreAIChatSessionPromptStore : DocumentCatalog<AIChatSessionPrompt>, IAIChatSessionPromptStore
{
    /// <summary>
    /// Initializes a new instance of the <see cref="EntityCoreAIChatSessionPromptStore"/> class.
    /// </summary>
    /// <param name="dbContext">The db context.</param>
    /// <param name="logger">The logger.</param>
    public EntityCoreAIChatSessionPromptStore(
        CrestAppsEntityDbContext dbContext,
        ILogger<DocumentCatalog<AIChatSessionPrompt>> logger = null)
        : base(dbContext, logger)
    {
    }

    /// <summary>
    /// Gets prompts.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    public async Task<IReadOnlyList<AIChatSessionPrompt>> GetPromptsAsync(string sessionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);

        var records = await GetReadQuery()
            .Where(x => x.SessionId == sessionId)
            .OrderBy(x => x.CreatedUtc)
            .ThenBy(x => x.Id)
            .ToListAsync();

        return records
                    .Select(CatalogRecordFactory.Materialize<AIChatSessionPrompt>)
                    .ToArray();
    }

    /// <summary>
    /// Gets the newest prompts of a session, or the ones right before another, reading only those from the database.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="beforePromptId">The id of the prompt to stop before, or <see langword="null"/> for the newest prompts.</param>
    /// <param name="count">The most prompts to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The prompts, oldest first.</returns>
    public async Task<IReadOnlyList<AIChatSessionPrompt>> GetPromptsBeforeAsync(string sessionId, string beforePromptId, int count, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var query = GetReadQuery().Where(x => x.SessionId == sessionId);

        if (!string.IsNullOrEmpty(beforePromptId))
        {
            var before = await query
                .Where(x => x.ItemId == beforePromptId)
                .Select(x => new { x.Id, x.CreatedUtc })
                .FirstOrDefaultAsync(cancellationToken);

            if (before is null)
            {
                return [];
            }

            query = query.Where(x => x.CreatedUtc < before.CreatedUtc || (x.CreatedUtc == before.CreatedUtc && x.Id < before.Id));
        }

        var records = await query
            .OrderByDescending(x => x.CreatedUtc)
            .ThenByDescending(x => x.Id)
            .Take(count)
            .ToListAsync(cancellationToken);

        records.Reverse();

        return records
            .Select(CatalogRecordFactory.Materialize<AIChatSessionPrompt>)
            .ToArray();
    }

    /// <summary>
    /// Deletes all prompts.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    public async Task<int> DeleteAllPromptsAsync(string sessionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);

        var records = await GetTrackedQuery()
            .Where(x => x.SessionId == sessionId)
            .ToListAsync();

        if (records.Count == 0)
        {
            return 0;
        }

        DbContext.CatalogRecords.RemoveRange(records);

        return records.Count;
    }

    /// <summary>
    /// Counts the operation.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    public Task<int> CountAsync(string sessionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);

        return GetReadQuery()
                    .Where(x => x.SessionId == sessionId)
                    .CountAsync();
    }
}
