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
    public async Task YesSqlStore_ReplacesOnlyTheKeyThatCanNotBeDecrypted()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        using var store = await StoreFactory.CreateAndInitializeAsync(new Configuration().UseSqLite(database.ConnectionString));
        var keyStore = new YesSqlKeyedHashKeyStore(store, Options.Create(new YesSqlStoreOptions()));

        Assert.Null(await keyStore.ReplaceProtectedKeyAsync("unreadable", "new", cancellationToken));

        await keyStore.AddProtectedKeyAsync("unreadable", cancellationToken);

        Assert.Equal("unreadable", await keyStore.ReplaceProtectedKeyAsync("another", "new", cancellationToken));
        Assert.Equal("new", await keyStore.ReplaceProtectedKeyAsync("unreadable", "new", cancellationToken));
        Assert.Equal("new", await keyStore.ReplaceProtectedKeyAsync("unreadable", "newer", cancellationToken));
        Assert.Equal("new", await keyStore.GetProtectedKeyAsync(cancellationToken));
        Assert.Equal(1, await CountYesSqlKeysAsync(store, cancellationToken));
    }

    [Fact]
    public async Task YesSqlStore_WhenTwoInstancesReplaceTheKeyAtOnce_KeepsOne()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        using var firstStore = await StoreFactory.CreateAndInitializeAsync(new Configuration().UseSqLite(database.ConnectionString));
        using var secondStore = await StoreFactory.CreateAndInitializeAsync(new Configuration().UseSqLite(database.ConnectionString));
        var firstKeyStore = new YesSqlKeyedHashKeyStore(firstStore, Options.Create(new YesSqlStoreOptions()));

        await firstKeyStore.AddProtectedKeyAsync("unreadable", cancellationToken);

        var keptKeys = await ReplaceAtOnceAsync(
            firstKeyStore,
            new YesSqlKeyedHashKeyStore(secondStore, Options.Create(new YesSqlStoreOptions())),
            cancellationToken);

        Assert.Single(keptKeys.Distinct());
        Assert.NotEqual("unreadable", keptKeys[0]);
        Assert.Equal(keptKeys[0], await firstKeyStore.GetProtectedKeyAsync(cancellationToken));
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
    public async Task EntityCoreStore_ReplacesOnlyTheKeyThatCanNotBeDecrypted()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        await using var services = await CreateEntityCoreServicesAsync(database, new EphemeralDataProtectionProvider());

        async Task<string> ReplaceAsync(string unreadableProtectedKey, string protectedKey)
        {
            await using var scope = services.CreateAsyncScope();

            return await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().ReplaceProtectedKeyAsync(unreadableProtectedKey, protectedKey, cancellationToken);
        }

        Assert.Null(await ReplaceAsync("unreadable", "new"));

        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().AddProtectedKeyAsync("unreadable", cancellationToken);
        }

        Assert.Equal("unreadable", await ReplaceAsync("another", "new"));
        Assert.Equal("new", await ReplaceAsync("unreadable", "new"));
        Assert.Equal("new", await ReplaceAsync("unreadable", "newer"));

        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal("new", await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().GetProtectedKeyAsync(cancellationToken));
        }
    }

    [Fact]
    public async Task EntityCoreStore_WhenTwoInstancesReplaceTheKeyAtOnce_KeepsOne()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        await using var firstInstance = await CreateEntityCoreServicesAsync(database, new EphemeralDataProtectionProvider());
        await using var secondInstance = await CreateEntityCoreServicesAsync(database, new EphemeralDataProtectionProvider());

        await using (var scope = firstInstance.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().AddProtectedKeyAsync("unreadable", cancellationToken);
        }

        await using var firstScope = firstInstance.CreateAsyncScope();
        await using var secondScope = secondInstance.CreateAsyncScope();

        var keptKeys = await ReplaceAtOnceAsync(
            firstScope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>(),
            secondScope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>(),
            cancellationToken);

        await using var readScope = firstInstance.CreateAsyncScope();

        Assert.Single(keptKeys.Distinct());
        Assert.NotEqual("unreadable", keptKeys[0]);
        Assert.Equal(keptKeys[0], await readScope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().GetProtectedKeyAsync(cancellationToken));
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
    public async Task KeyedHasher_AfterARestartThatLostTheDataProtectionKeys_ReplacesTheKeyInTheDatabase()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var newDataProtectionProvider = new EphemeralDataProtectionProvider();

        using var database = new TemporarySqliteDatabase();

        string hashBeforeRestart;
        string hashAfterRestart;

        await using (var services = await CreateEntityCoreServicesAsync(database, new EphemeralDataProtectionProvider()))
        {
            var hasher = services.GetRequiredService<IKeyedHasher>();

            await hasher.EnsureKeyAsync(cancellationToken);
            hashBeforeRestart = hasher.Hash("CrestApps.Tests.Purpose", "203.0.113.5");
        }

        await using (var services = await CreateEntityCoreServicesAsync(database, newDataProtectionProvider))
        {
            hashAfterRestart = services.GetRequiredService<IKeyedHasher>().Hash("CrestApps.Tests.Purpose", "203.0.113.5");
        }

        await using (var services = await CreateEntityCoreServicesAsync(database, newDataProtectionProvider))
        {
            Assert.Equal(hashAfterRestart, services.GetRequiredService<IKeyedHasher>().Hash("CrestApps.Tests.Purpose", "203.0.113.5"));
        }

        Assert.NotEqual(hashBeforeRestart, hashAfterRestart);
    }

    [Fact]
    public void DataStores_ReplaceTheInMemoryKeyStoreWhicheverIsRegisteredFirst()
    {
        AssertSingleKeyStore<YesSqlKeyedHashKeyStore>(new ServiceCollection().AddCoreKeyedHasher().AddCoreYesSqlDataStore(configuration => configuration));
        AssertSingleKeyStore<YesSqlKeyedHashKeyStore>(new ServiceCollection().AddCoreYesSqlDataStore(configuration => configuration).AddCoreKeyedHasher());
        AssertSingleKeyStore<EntityCoreKeyedHashKeyStore>(new ServiceCollection().AddCoreKeyedHasher().AddCoreEntityCoreDataStore(options => options.UseSqlite("Data Source=:memory:")));
        AssertSingleKeyStore<EntityCoreKeyedHashKeyStore>(new ServiceCollection().AddCoreEntityCoreDataStore(options => options.UseSqlite("Data Source=:memory:")).AddCoreKeyedHasher());
    }

    private static Task<string[]> AddAtOnceAsync(IKeyedHashKeyStore firstStore, IKeyedHashKeyStore secondStore, CancellationToken cancellationToken)
    {
        return SaveAtOnceAsync(firstStore, secondStore, (keyStore, protectedKey) => keyStore.AddProtectedKeyAsync(protectedKey, cancellationToken), cancellationToken);
    }

    private static Task<string[]> ReplaceAtOnceAsync(IKeyedHashKeyStore firstStore, IKeyedHashKeyStore secondStore, CancellationToken cancellationToken)
    {
        return SaveAtOnceAsync(firstStore, secondStore, (keyStore, protectedKey) => keyStore.ReplaceProtectedKeyAsync("unreadable", protectedKey, cancellationToken), cancellationToken);
    }

    // Each instance either gets the key the store kept, or is refused and reads it, as the keyed hasher does.
    private static async Task<string[]> SaveAtOnceAsync(
        IKeyedHashKeyStore firstStore,
        IKeyedHashKeyStore secondStore,
        Func<IKeyedHashKeyStore, string, Task<string>> saveAsync,
        CancellationToken cancellationToken)
    {
        using var start = new ManualResetEventSlim();

        async Task<string> SaveAsync(IKeyedHashKeyStore keyStore, string protectedKey)
        {
            start.Wait(cancellationToken);

            try
            {
                return await saveAsync(keyStore, protectedKey);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return await keyStore.GetProtectedKeyAsync(cancellationToken);
            }
        }

        var saves = new[]
        {
            Task.Run(() => SaveAsync(firstStore, "first"), cancellationToken),
            Task.Run(() => SaveAsync(secondStore, "second"), cancellationToken),
        };

        start.Set();

        return await Task.WhenAll(saves);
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
