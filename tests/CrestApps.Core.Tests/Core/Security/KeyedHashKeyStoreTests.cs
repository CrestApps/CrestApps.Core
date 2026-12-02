using CrestApps.Core.Data.EntityCore;
using CrestApps.Core.Data.EntityCore.Services;
using CrestApps.Core.Data.YesSql;
using CrestApps.Core.Data.YesSql.Services;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using YesSql;
using YesSql.Provider.Sqlite;

namespace CrestApps.Core.Tests.Core.Security;

public sealed class KeyedHashKeyStoreTests
{
    [Fact]
    public async Task YesSqlStore_KeepsTheFirstKeyAdded()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        using var store = await StoreFactory.CreateAndInitializeAsync(new Configuration().UseSqLite(database.ConnectionString));
        var keyStore = new YesSqlKeyedHashKeyStore(store, Options.Create(new YesSqlStoreOptions()));

        Assert.Null(await keyStore.GetProtectedKeyAsync(cancellationToken));
        Assert.Equal("first", await keyStore.AddProtectedKeyAsync("first", cancellationToken));
        Assert.Equal("first", await keyStore.AddProtectedKeyAsync("second", cancellationToken));
        Assert.Equal("first", await keyStore.GetProtectedKeyAsync(cancellationToken));
        Assert.Equal(1, await CountYesSqlKeysAsync(store, cancellationToken));
    }

    [Fact]
    public async Task YesSqlStore_WhenTwoInstancesAddAKeyAtOnce_KeepsOne()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        using var firstStore = await StoreFactory.CreateAndInitializeAsync(new Configuration().UseSqLite(database.ConnectionString));
        using var secondStore = await StoreFactory.CreateAndInitializeAsync(new Configuration().UseSqLite(database.ConnectionString));

        var keptKeys = await AddAtOnceAsync(
            new YesSqlKeyedHashKeyStore(firstStore, Options.Create(new YesSqlStoreOptions())),
            new YesSqlKeyedHashKeyStore(secondStore, Options.Create(new YesSqlStoreOptions())),
            cancellationToken);

        Assert.Single(keptKeys.Distinct());
        Assert.Equal(1, await CountYesSqlKeysAsync(firstStore, cancellationToken));
    }

    [Fact]
    public async Task EntityCoreStore_KeepsTheFirstKeyAddedForLaterUnitsOfWork()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        await using var services = await CreateEntityCoreServicesAsync(database, new EphemeralDataProtectionProvider());

        await using (var scope = services.CreateAsyncScope())
        {
            var keyStore = scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>();

            Assert.IsType<EntityCoreKeyedHashKeyStore>(keyStore);
            Assert.Null(await keyStore.GetProtectedKeyAsync(cancellationToken));
            Assert.Equal("first", await keyStore.AddProtectedKeyAsync("first", cancellationToken));
        }

        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal("first", await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().AddProtectedKeyAsync("second", cancellationToken));
        }

        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal("first", await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().GetProtectedKeyAsync(cancellationToken));
        }
    }

    [Fact]
    public async Task EntityCoreStore_WhenTwoInstancesAddAKeyAtOnce_KeepsOne()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        await using var firstInstance = await CreateEntityCoreServicesAsync(database, new EphemeralDataProtectionProvider());
        await using var secondInstance = await CreateEntityCoreServicesAsync(database, new EphemeralDataProtectionProvider());
        await using var firstScope = firstInstance.CreateAsyncScope();
        await using var secondScope = secondInstance.CreateAsyncScope();

        var keptKeys = await AddAtOnceAsync(
            firstScope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>(),
            secondScope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>(),
            cancellationToken);

        await using var countScope = firstInstance.CreateAsyncScope();

        Assert.Single(keptKeys.Distinct());
        Assert.Equal(1, await countScope.ServiceProvider.GetRequiredService<CrestAppsEntityDbContext>().CatalogRecords.CountAsync(record => record.EntityType == typeof(KeyedHashKeyDocument).FullName, cancellationToken));
    }

    [Fact]
    public async Task KeyedHasher_AfterARestart_FindsTheKeyItMadeInTheDatabase()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dataProtectionProvider = new EphemeralDataProtectionProvider();

        using var database = new TemporarySqliteDatabase();

        string hashBeforeRestart;

        await using (var services = await CreateEntityCoreServicesAsync(database, dataProtectionProvider))
        {
            var hasher = services.GetRequiredService<IKeyedHasher>();

            await hasher.EnsureKeyAsync(cancellationToken);
            hashBeforeRestart = hasher.Hash("CrestApps.Tests.Purpose", "203.0.113.5");
        }

        await using (var services = await CreateEntityCoreServicesAsync(database, dataProtectionProvider))
        {
            Assert.Equal(hashBeforeRestart, services.GetRequiredService<IKeyedHasher>().Hash("CrestApps.Tests.Purpose", "203.0.113.5"));
        }
    }

    [Fact]
    public void DataStores_ReplaceTheInMemoryKeyStoreWhicheverIsRegisteredFirst()
    {
        AssertSingleKeyStore<YesSqlKeyedHashKeyStore>(new ServiceCollection().AddCoreKeyedHasher().AddCoreYesSqlDataStore(configuration => configuration));
        AssertSingleKeyStore<YesSqlKeyedHashKeyStore>(new ServiceCollection().AddCoreYesSqlDataStore(configuration => configuration).AddCoreKeyedHasher());
        AssertSingleKeyStore<EntityCoreKeyedHashKeyStore>(new ServiceCollection().AddCoreKeyedHasher().AddCoreEntityCoreDataStore(options => options.UseSqlite("Data Source=:memory:")));
        AssertSingleKeyStore<EntityCoreKeyedHashKeyStore>(new ServiceCollection().AddCoreEntityCoreDataStore(options => options.UseSqlite("Data Source=:memory:")).AddCoreKeyedHasher());
    }

    // Each instance either gets the key the store kept, or is refused and reads it, as the keyed hasher does.
    private static async Task<string[]> AddAtOnceAsync(IKeyedHashKeyStore firstStore, IKeyedHashKeyStore secondStore, CancellationToken cancellationToken)
    {
        using var start = new ManualResetEventSlim();

        async Task<string> AddAsync(IKeyedHashKeyStore keyStore, string protectedKey)
        {
            start.Wait(cancellationToken);

            try
            {
                return await keyStore.AddProtectedKeyAsync(protectedKey, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return await keyStore.GetProtectedKeyAsync(cancellationToken);
            }
        }

        var adds = new[]
        {
            Task.Run(() => AddAsync(firstStore, "first"), cancellationToken),
            Task.Run(() => AddAsync(secondStore, "second"), cancellationToken),
        };

        start.Set();

        return await Task.WhenAll(adds);
    }

    private static async Task<int> CountYesSqlKeysAsync(IStore store, CancellationToken cancellationToken)
    {
        await using var session = store.CreateSession();

        return await session.Query<KeyedHashKeyDocument>().CountAsync(cancellationToken);
    }

    private static void AssertSingleKeyStore<TKeyStore>(IServiceCollection services)
    {
        var descriptor = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IKeyedHashKeyStore));

        Assert.Equal(typeof(TKeyStore), descriptor.ImplementationType);
    }

    private static async Task<ServiceProvider> CreateEntityCoreServicesAsync(TemporarySqliteDatabase database, IDataProtectionProvider dataProtectionProvider)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(dataProtectionProvider)
            .AddCoreKeyedHasher()
            .AddCoreEntityCoreDataStore(options => options.UseSqlite(database.ConnectionString), store => store.TablePrefix = "CA_")
            .BuildServiceProvider();

        await services.InitializeEntityCoreSchemaAsync();

        return services;
    }
}
