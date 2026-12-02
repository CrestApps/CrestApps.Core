using CrestApps.Core.Data.EntityCore;
using CrestApps.Core.Data.EntityCore.Services;
using CrestApps.Core.Data.YesSql;
using CrestApps.Core.Data.YesSql.Services;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Framework.Mvc;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Tests.Core.Security;

public sealed class KeyedHashKeyStoreTests
{
    [Fact]
    public async Task YesSqlStore_KeepsTheFirstKeySavedForLaterSessions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var database = await YesSqlAIStoreTestDatabase.CreateAsync([], cancellationToken);

        async Task<T> InSessionAsync<T>(Func<YesSqlKeyedHashKeyStore, Task<T>> action)
        {
            await using var session = database.Store.CreateSession();

            return await action(new YesSqlKeyedHashKeyStore(session, Options.Create(new YesSqlStoreOptions())));
        }

        Assert.Null(await InSessionAsync(keyStore => keyStore.GetProtectedKeyAsync(cancellationToken)));

        await InSessionAsync(async keyStore =>
        {
            await keyStore.SaveProtectedKeyAsync("first", cancellationToken);

            return true;
        });
        await InSessionAsync(async keyStore =>
        {
            await keyStore.SaveProtectedKeyAsync("second", cancellationToken);

            return true;
        });

        Assert.Equal("first", await InSessionAsync(keyStore => keyStore.GetProtectedKeyAsync(cancellationToken)));
    }

    [Fact]
    public async Task EntityCoreStore_KeepsTheFirstKeySavedForLaterUnitsOfWork()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var database = new TemporarySqliteDatabase();
        await using var services = await CreateEntityCoreServicesAsync(database, new EphemeralDataProtectionProvider());

        await using (var scope = services.CreateAsyncScope())
        {
            var keyStore = scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>();

            Assert.IsType<EntityCoreKeyedHashKeyStore>(keyStore);
            Assert.Null(await keyStore.GetProtectedKeyAsync(cancellationToken));

            await keyStore.SaveProtectedKeyAsync("first", cancellationToken);
        }

        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().SaveProtectedKeyAsync("second", cancellationToken);
        }

        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal("first", await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().GetProtectedKeyAsync(cancellationToken));
        }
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
