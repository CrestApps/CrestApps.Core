using CrestApps.Core.AI.Models;
using CrestApps.Core.Data.YesSql;
using CrestApps.Core.Data.YesSql.Indexes.AIChat;
using CrestApps.Core.Data.YesSql.Services;
using Microsoft.Extensions.Options;
using YesSql;
using ISession = YesSql.ISession;

namespace CrestApps.Core.Tests.Framework.Mvc;

public sealed class YesSqlAICompletionUsageStoreTests
{
    private const string CollectionName = "TenantOneAI";

    /// <summary>
    /// The caller's session gets no pending work from a usage record: its next query opens no transaction, so a caller
    /// that records usage in the middle of long work does not hold a connection and a write transaction until it commits.
    /// </summary>
    [Fact]
    public async Task SaveAsync_LeavesNoPendingWorkInTheCallersSession()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync([CollectionName], cancellationToken);
        await using var callerSession = database.Store.CreateSession();
        var store = CreateStore(database, callerSession);

        await store.SaveAsync(CreateRecord("record-1", new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc)), cancellationToken);

        var records = await callerSession
            .Query<AICompletionUsageRecord, AICompletionUsageIndex>(collection: CollectionName)
            .ListAsync(cancellationToken);

        Assert.Equal("record-1", Assert.Single(records).ResponseId);
        Assert.Null(callerSession.CurrentTransaction);
    }

    /// <summary>
    /// Parallel AI calls that share a scope record their usage at the same time through one store instance.
    /// </summary>
    [Fact]
    public async Task SaveAsync_FromSeveralThreadsAtOnce_PersistsEveryRecord()
    {
        const int recordCount = 24;
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync([CollectionName], cancellationToken);
        await using var callerSession = database.Store.CreateSession();
        var store = CreateStore(database, callerSession);
        var createdUtc = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

        await Task.WhenAll(Enumerable.Range(0, recordCount).Select(index =>
            Task.Run(() => store.SaveAsync(CreateRecord($"record-{index}", createdUtc), cancellationToken), cancellationToken)));

        await using var readSession = database.Store.CreateSession();
        var records = await CreateStore(database, readSession).GetAsync(null, null, cancellationToken);

        Assert.Equal(
            Enumerable.Range(0, recordCount).Select(index => $"record-{index}").Order(),
            records.Select(record => record.ResponseId).Order());
    }

    /// <summary>
    /// The AI call was made and billed, so its usage record is kept when the caller's work is not committed.
    /// </summary>
    [Fact]
    public async Task SaveAsync_WhenTheCallersSessionIsDisposedWithoutACommit_KeepsTheRecord()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync([CollectionName], cancellationToken);
        var createdUtc = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var callerSession = database.Store.CreateSession())
        {
            // The caller's own work, which is never committed.
            await callerSession.SaveAsync(CreateRecord("caller-work", createdUtc), false, CollectionName, cancellationToken);

            await CreateStore(database, callerSession).SaveAsync(CreateRecord("usage", createdUtc), cancellationToken);
        }

        await using var readSession = database.Store.CreateSession();
        var records = await CreateStore(database, readSession).GetAsync(null, null, cancellationToken);

        Assert.Equal("usage", Assert.Single(records).ResponseId);
    }

    /// <summary>
    /// The caller stopping its wait does not drop the record of an AI call that was made.
    /// </summary>
    [Fact]
    public async Task SaveAsync_WhenTheCallersTokenIsCanceled_StillPersistsTheRecord()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync([CollectionName], cancellationToken);
        await using var callerSession = database.Store.CreateSession();
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        await CreateStore(database, callerSession).SaveAsync(
            CreateRecord("usage", new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc)),
            cancellationSource.Token);

        var records = await CreateStore(database, callerSession).GetAsync(null, null, cancellationToken);

        Assert.Equal("usage", Assert.Single(records).ResponseId);
    }

    /// <summary>
    /// Verifies descending stable ordering and inclusive date filtering, including equal timestamps.
    /// </summary>
    [Fact]
    public async Task GetAsync_ReturnsNewestFirstStableTiesAndAppliesDateFilters()
    {
        const string collectionName = "TenantOneAI";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync(
            [collectionName],
            cancellationToken);
        var tie = new DateTime(2026, 5, 2, 12, 0, 0, DateTimeKind.Utc);

        await database.SaveAsync(
            collectionName,
            [
                CreateRecord("before", new DateTime(2026, 5, 1, 23, 59, 0, DateTimeKind.Utc)),
                CreateRecord("start", new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Utc)),
                CreateRecord("tie-first", tie),
                CreateRecord("tie-second", tie),
                CreateRecord("end", new DateTime(2026, 5, 3, 23, 59, 0, DateTimeKind.Utc)),
                CreateRecord("after", new DateTime(2026, 5, 4, 0, 0, 0, DateTimeKind.Utc)),
            ],
            cancellationToken);

        await using var session = database.Store.CreateSession();
        var store = new YesSqlAICompletionUsageStore(
            session,
            database.Store,
            Options.Create(new YesSqlStoreOptions
            {
                AICollectionName = collectionName,
            }));

        var records = await store.GetAsync(
            new DateTime(2026, 5, 2, 18, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 5, 3, 6, 0, 0, DateTimeKind.Utc),
            cancellationToken);

        Assert.Equal(
            ["end", "tie-first", "tie-second", "start"],
            records.Select(record => record.ResponseId));
    }

    /// <summary>
    /// Verifies a date range without matching records returns an empty collection.
    /// </summary>
    [Fact]
    public async Task GetAsync_WhenNoRecordsMatch_ReturnsEmpty()
    {
        const string collectionName = "TenantOneAI";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync(
            [collectionName],
            cancellationToken);
        await database.SaveAsync(
            collectionName,
            [CreateRecord("record-1", new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc))],
            cancellationToken);
        await using var session = database.Store.CreateSession();
        var store = new YesSqlAICompletionUsageStore(
            session,
            database.Store,
            Options.Create(new YesSqlStoreOptions
            {
                AICollectionName = collectionName,
            }));

        var records = await store.GetAsync(
            new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Utc),
            null,
            cancellationToken);

        Assert.Empty(records);
    }

    /// <summary>
    /// Verifies caller cancellation propagates through the YesSql query.
    /// </summary>
    [Fact]
    public async Task GetAsync_WhenCanceled_PropagatesCancellation()
    {
        const string collectionName = "TenantOneAI";
        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync(
            [collectionName],
            TestContext.Current.CancellationToken);
        await using var session = database.Store.CreateSession();
        var store = new YesSqlAICompletionUsageStore(
            session,
            database.Store,
            Options.Create(new YesSqlStoreOptions
            {
                AICollectionName = collectionName,
            }));
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.GetAsync(null, null, cancellationSource.Token));
    }

    /// <summary>
    /// Verifies configured tenant collections remain isolated.
    /// </summary>
    [Fact]
    public async Task GetAsync_UsesConfiguredTenantCollection()
    {
        const string firstCollection = "TenantOneAI";
        const string secondCollection = "TenantTwoAI";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync(
            [firstCollection, secondCollection],
            cancellationToken);
        var createdUtc = new DateTime(2026, 5, 2, 12, 0, 0, DateTimeKind.Utc);

        await database.SaveAsync(
            firstCollection,
            [CreateRecord("tenant-one", createdUtc)],
            cancellationToken);
        await database.SaveAsync(
            secondCollection,
            [CreateRecord("tenant-two", createdUtc)],
            cancellationToken);

        await using var firstSession = database.Store.CreateSession();
        await using var secondSession = database.Store.CreateSession();
        var firstStore = new YesSqlAICompletionUsageStore(
            firstSession,
            database.Store,
            Options.Create(new YesSqlStoreOptions
            {
                AICollectionName = firstCollection,
            }));
        var secondStore = new YesSqlAICompletionUsageStore(
            secondSession,
            database.Store,
            Options.Create(new YesSqlStoreOptions
            {
                AICollectionName = secondCollection,
            }));

        var firstRecords = await firstStore.GetAsync(null, null, cancellationToken);
        var secondRecords = await secondStore.GetAsync(null, null, cancellationToken);

        Assert.Equal("tenant-one", Assert.Single(firstRecords).ResponseId);
        Assert.Equal("tenant-two", Assert.Single(secondRecords).ResponseId);
    }

    private static YesSqlAICompletionUsageStore CreateStore(YesSqlAIStoreTestDatabase database, ISession session)
    {
        return new YesSqlAICompletionUsageStore(
            session,
            database.Store,
            Options.Create(new YesSqlStoreOptions
            {
                AICollectionName = CollectionName,
            }));
    }

    /// <summary>
    /// Creates a persisted completion-usage record.
    /// </summary>
    /// <param name="responseId">The response identifier.</param>
    /// <param name="createdUtc">The creation timestamp.</param>
    /// <returns>The completion-usage record.</returns>
    private static AICompletionUsageRecord CreateRecord(
        string responseId,
        DateTime createdUtc)
    {
        return new AICompletionUsageRecord
        {
            ResponseId = responseId,
            CreatedUtc = createdUtc,
        };
    }
}
