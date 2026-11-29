using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Data.EntityCore;
using CrestApps.Core.Data.YesSql;
using CrestApps.Core.Data.YesSql.Indexes.AI;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using YesSql;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class AIServiceCollectionExtensionsTests
{
    [Fact]
    public void AddCoreAIServices_DoesNotRegisterGenericConnectionOrDeploymentCatalogs()
    {
        var services = CreateBaseServices();
        services.AddCoreAIServices();

        using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var scopedServices = scope.ServiceProvider;

        Assert.IsType<DefaultAIProviderConnectionStore>(scopedServices.GetRequiredService<IAIProviderConnectionStore>());
        Assert.IsType<DefaultAIDeploymentStore>(scopedServices.GetRequiredService<IAIDeploymentStore>());
        Assert.Null(scopedServices.GetService<INamedSourceCatalog<AIProviderConnection>>());
        Assert.Null(scopedServices.GetService<INamedCatalog<AIProviderConnection>>());
        Assert.Null(scopedServices.GetService<ISourceCatalog<AIProviderConnection>>());
        Assert.Null(scopedServices.GetService<ICatalog<AIProviderConnection>>());
        Assert.Null(scopedServices.GetService<INamedCatalogManager<AIProfileTemplate>>());
        Assert.Null(scopedServices.GetService<INamedSourceCatalog<AIDeployment>>());
        Assert.Null(scopedServices.GetService<INamedCatalog<AIDeployment>>());
        Assert.Null(scopedServices.GetService<ISourceCatalog<AIDeployment>>());
        Assert.Null(scopedServices.GetService<ICatalog<AIDeployment>>());
        Assert.Null(scopedServices.GetService<INamedCatalogManager<AIDeployment>>());
    }

    [Fact]
    public void AddCoreAIServices_RegistersFrameworkAIProfileManager_WhenProfileCatalogIsAvailable()
    {
        var services = CreateBaseServices();
        services.AddScoped(_ => Mock.Of<IAIProfileStore>());
        services.AddCoreAIServices();

        using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var scopedServices = scope.ServiceProvider;

        Assert.IsType<DefaultAIProfileManager>(scopedServices.GetRequiredService<IAIProfileManager>());
        Assert.IsType<DefaultAIProfileManager>(scopedServices.GetRequiredService<INamedCatalogManager<AIProfile>>());
        Assert.Null(scopedServices.GetService<ICatalogManager<AIProfile>>());
    }

    [Fact]
    public void AddCoreAIServicesStoresEntityCore_RegistersDatabaseCatalogInterfaces()
    {
        var services = CreateBaseServices();
        services.AddCoreAIServices();
        services.AddCoreEntityCoreSqliteDataStore("Data Source=:memory:");
        services.AddCoreAIServicesStoresEntityCore();

        using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var scopedServices = scope.ServiceProvider;

        Assert.IsType<DefaultAIProviderConnectionStore>(scopedServices.GetRequiredService<IAIProviderConnectionStore>());
        Assert.IsType<DefaultAIDeploymentStore>(scopedServices.GetRequiredService<IAIDeploymentStore>());
        Assert.IsType<DefaultAIProfileManager>(scopedServices.GetRequiredService<IAIProfileManager>());
        Assert.IsType<Data.EntityCore.Services.EntityCoreAIProfileStore>(scopedServices.GetRequiredService<IAIProfileStore>());
        Assert.IsType<Data.EntityCore.Services.EntityCoreAIProfileStore>(scopedServices.GetRequiredService<INamedSourceCatalog<AIProfile>>());
        Assert.IsType<Data.EntityCore.Services.EntityCoreAIProfileStore>(scopedServices.GetRequiredService<INamedCatalog<AIProfile>>());
        Assert.IsType<Data.EntityCore.Services.EntityCoreAIProfileStore>(scopedServices.GetRequiredService<ISourceCatalog<AIProfile>>());
        Assert.IsType<Data.EntityCore.Services.EntityCoreAIProfileStore>(scopedServices.GetRequiredService<ICatalog<AIProfile>>());
        Assert.IsType<Data.EntityCore.Services.NamedSourceDocumentCatalog<AIProviderConnection>>(scopedServices.GetRequiredService<INamedSourceCatalog<AIProviderConnection>>());
        Assert.IsType<Data.EntityCore.Services.NamedSourceDocumentCatalog<AIProviderConnection>>(scopedServices.GetRequiredService<INamedCatalog<AIProviderConnection>>());
        Assert.IsType<Data.EntityCore.Services.NamedSourceDocumentCatalog<AIProviderConnection>>(scopedServices.GetRequiredService<ISourceCatalog<AIProviderConnection>>());
        Assert.IsType<Data.EntityCore.Services.NamedSourceDocumentCatalog<AIProviderConnection>>(scopedServices.GetRequiredService<ICatalog<AIProviderConnection>>());
        Assert.IsType<Data.EntityCore.Services.NamedSourceDocumentCatalog<AIDeployment>>(scopedServices.GetRequiredService<INamedSourceCatalog<AIDeployment>>());
        Assert.IsType<Data.EntityCore.Services.NamedSourceDocumentCatalog<AIDeployment>>(scopedServices.GetRequiredService<INamedCatalog<AIDeployment>>());
        Assert.IsType<Data.EntityCore.Services.NamedSourceDocumentCatalog<AIDeployment>>(scopedServices.GetRequiredService<ISourceCatalog<AIDeployment>>());
        Assert.IsType<Data.EntityCore.Services.NamedSourceDocumentCatalog<AIDeployment>>(scopedServices.GetRequiredService<ICatalog<AIDeployment>>());
    }

    [Fact]
    public void AddCoreAIServicesStoresYesSql_RegistersDatabaseCatalogInterfaces()
    {
        var services = CreateBaseServices();
        services.AddScoped(_ => Mock.Of<ISession>());
        services.AddOptions<YesSqlStoreOptions>();
        services.AddCoreAIServices();
        services.AddCoreAIServicesStoresYesSql();

        using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var scopedServices = scope.ServiceProvider;

        Assert.IsType<DefaultAIProviderConnectionStore>(scopedServices.GetRequiredService<IAIProviderConnectionStore>());
        Assert.IsType<DefaultAIDeploymentStore>(scopedServices.GetRequiredService<IAIDeploymentStore>());
        Assert.IsType<DefaultAIProfileManager>(scopedServices.GetRequiredService<IAIProfileManager>());
        Assert.IsType<Data.YesSql.Services.YesSqlAIProfileStore>(scopedServices.GetRequiredService<IAIProfileStore>());
        Assert.IsType<Data.YesSql.Services.YesSqlAIProfileStore>(scopedServices.GetRequiredService<INamedSourceCatalog<AIProfile>>());
        Assert.IsType<Data.YesSql.Services.YesSqlAIProfileStore>(scopedServices.GetRequiredService<INamedCatalog<AIProfile>>());
        Assert.IsType<Data.YesSql.Services.YesSqlAIProfileStore>(scopedServices.GetRequiredService<ISourceCatalog<AIProfile>>());
        Assert.IsType<Data.YesSql.Services.YesSqlAIProfileStore>(scopedServices.GetRequiredService<ICatalog<AIProfile>>());
        Assert.IsType<Data.YesSql.Services.NamedSourceDocumentCatalog<AIProviderConnection, AIProviderConnectionIndex>>(scopedServices.GetRequiredService<INamedSourceCatalog<AIProviderConnection>>());
        Assert.IsType<Data.YesSql.Services.NamedSourceDocumentCatalog<AIProviderConnection, AIProviderConnectionIndex>>(scopedServices.GetRequiredService<INamedCatalog<AIProviderConnection>>());
        Assert.IsType<Data.YesSql.Services.NamedSourceDocumentCatalog<AIProviderConnection, AIProviderConnectionIndex>>(scopedServices.GetRequiredService<ISourceCatalog<AIProviderConnection>>());
        Assert.IsType<Data.YesSql.Services.NamedSourceDocumentCatalog<AIProviderConnection, AIProviderConnectionIndex>>(scopedServices.GetRequiredService<ICatalog<AIProviderConnection>>());
        Assert.IsType<Data.YesSql.Services.NamedSourceDocumentCatalog<AIDeployment, AIDeploymentIndex>>(scopedServices.GetRequiredService<INamedSourceCatalog<AIDeployment>>());
        Assert.IsType<Data.YesSql.Services.NamedSourceDocumentCatalog<AIDeployment, AIDeploymentIndex>>(scopedServices.GetRequiredService<INamedCatalog<AIDeployment>>());
        Assert.IsType<Data.YesSql.Services.NamedSourceDocumentCatalog<AIDeployment, AIDeploymentIndex>>(scopedServices.GetRequiredService<ISourceCatalog<AIDeployment>>());
        Assert.IsType<Data.YesSql.Services.NamedSourceDocumentCatalog<AIDeployment, AIDeploymentIndex>>(scopedServices.GetRequiredService<ICatalog<AIDeployment>>());
    }

    [Fact]
    public void AddCoreAIServices_RegistersOAuth2TokenServiceWhoseTokenClientDoesNotFollowRedirects()
    {
        var services = CreateBaseServices();
        services.AddCoreAIServices();

        using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();

        Assert.IsType<DefaultOAuth2TokenService>(scope.ServiceProvider.GetRequiredService<IOAuth2TokenService>());
        Assert.IsType<DefaultOAuth2MtlsHandlerFactory>(scope.ServiceProvider.GetRequiredService<IOAuth2MtlsHandlerFactory>());
        Assert.False(FollowsRedirects(GetTokenClientPrimaryHandler(serviceProvider)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddCoreAIOAuth2TokenService_KeepsTheHostPrimaryHandlerAndTurnsOffRedirects(bool hostConfiguresClientFirst)
    {
        var connectTimeout = TimeSpan.FromSeconds(7);
        var services = CreateBaseServices();

        if (!hostConfiguresClientFirst)
        {
            services.AddCoreAIOAuth2TokenService();
        }

        services.AddHttpClient(DefaultOAuth2TokenService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectTimeout = connectTimeout,
            });

        if (hostConfiguresClientFirst)
        {
            services.AddCoreAIOAuth2TokenService();
        }

        using var serviceProvider = services.BuildServiceProvider();

        var primaryHandler = Assert.IsType<SocketsHttpHandler>(GetTokenClientPrimaryHandler(serviceProvider));
        Assert.Equal(connectTimeout, primaryHandler.ConnectTimeout);
        Assert.False(primaryHandler.AllowAutoRedirect);
    }

    [Fact]
    public void AddCoreAIOAuth2TokenService_WarnsWhenItCannotTurnOffRedirectsOnThePrimaryHandler()
    {
        var loggerProvider = new WarningCapturingLoggerProvider();
        var services = CreateBaseServices();
        services.AddLogging(logging => logging.AddProvider(loggerProvider));
        services.AddCoreAIOAuth2TokenService();
        services.AddHttpClient(DefaultOAuth2TokenService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubPrimaryHandler());

        using var serviceProvider = services.BuildServiceProvider();

        Assert.IsType<StubPrimaryHandler>(GetTokenClientPrimaryHandler(serviceProvider));
        Assert.Contains(typeof(StubPrimaryHandler).FullName, Assert.Single(loggerProvider.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddCoreAIOAuth2TokenService_TokenRequestDoesNotFollowARedirect()
    {
        // Arrange
        // A loopback listener stands in for a token endpoint that answers every request with a 307 to another path. The
        // host sets its own primary handler after the token service is registered, the order hosts usually use.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stopListening = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var requestLines = new ConcurrentQueue<string>();
        var answering = AnswerEveryRequestWithRedirectAsync(listener, $"http://127.0.0.1:{port}/collector/token", requestLines, stopListening.Token);

        var services = CreateBaseServices();
        services.AddCoreAIOAuth2TokenService();
        services.AddHttpClient(DefaultOAuth2TokenService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler());

        using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<IOAuth2TokenService>();

        // Act
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => tokenService.AcquireTokenAsync($"http://127.0.0.1:{port}/old-address/token", "client-id", "client-secret", cancellationToken: TestContext.Current.CancellationToken));
        stopListening.Cancel();
        await answering;

        // Assert
        Assert.Contains(HttpStatusCode.TemporaryRedirect.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Equal("POST /old-address/token HTTP/1.1", Assert.Single(requestLines));
    }

    private static HttpMessageHandler GetTokenClientPrimaryHandler(IServiceProvider serviceProvider)
    {
        var handler = serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(DefaultOAuth2TokenService.HttpClientName);

        while (handler is DelegatingHandler delegatingHandler)
        {
            handler = delegatingHandler.InnerHandler;
        }

        return handler;
    }

    private static bool FollowsRedirects(HttpMessageHandler handler)
    {
        return handler switch
        {
            SocketsHttpHandler socketsHttpHandler => socketsHttpHandler.AllowAutoRedirect,
            HttpClientHandler httpClientHandler => httpClientHandler.AllowAutoRedirect,
            _ => throw new InvalidOperationException($"Unexpected primary handler '{handler.GetType()}'."),
        };
    }

    private static async Task AnswerEveryRequestWithRedirectAsync(TcpListener listener, string location, ConcurrentQueue<string> requestLines, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                using var socket = await listener.AcceptSocketAsync(cancellationToken);
                await using var stream = new NetworkStream(socket);
                requestLines.Enqueue(await ReadRequestLineAsync(stream, cancellationToken));
                var response = $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cancellationToken);
                await stream.FlushAsync(cancellationToken);
                socket.Shutdown(SocketShutdown.Send);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<string> ReadRequestLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var received = new List<byte>();
        var buffer = new byte[4096];
        var headerEnd = -1;
        var contentLength = 0;

        while (headerEnd < 0 || received.Count < headerEnd + contentLength)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);

            if (read == 0)
            {
                break;
            }

            received.AddRange(buffer.AsSpan(0, read).ToArray());

            if (headerEnd < 0)
            {
                var text = Encoding.ASCII.GetString([.. received]);
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);

                if (end >= 0)
                {
                    headerEnd = end + 4;
                    var lengthLine = text[..end].Split("\r\n").FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    contentLength = lengthLine is null
                        ? 0
                        : int.Parse(lengthLine["Content-Length:".Length..].Trim());
                }
            }
        }

        var request = Encoding.ASCII.GetString([.. received]);

        return request[..request.IndexOf("\r\n", StringComparison.Ordinal)];
    }

    private static ServiceCollection CreateBaseServices()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddLocalization();
        services.AddOptions();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        return services;
    }

    private sealed class StubPrimaryHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class WarningCapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return new WarningCapturingLogger(Warnings);
        }

        public void Dispose()
        {
        }

        private sealed class WarningCapturingLogger : ILogger
        {
            private readonly ConcurrentQueue<string> _warnings;

            public WarningCapturingLogger(ConcurrentQueue<string> warnings)
            {
                _warnings = warnings;
            }

            public IDisposable BeginScope<TState>(TState state)
                where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return logLevel == LogLevel.Warning;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception exception,
                Func<TState, Exception, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    _warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
