using CrestApps.Core.AI.Tooling;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Tests.Tooling;

public sealed class DefaultAIToolPermissionResolverTests
{
    /// <summary>
    /// Verifies that a resolver asked for the default permission of records while no default policy is configured lets
    /// nobody in, and says so once in a warning rather than on every call.
    /// </summary>
    [Fact]
    public async Task ResolveDefaultAsync_WithoutADefaultPolicy_WarnsOnce()
    {
        var (provider, warnings) = CreateServices(defaultPolicyName: null);

        using (provider)
        {
            var resolver = provider.GetRequiredService<IAIToolPermissionResolver>();

            Assert.Null(await resolver.ResolveDefaultAsync(new AIToolAccessResource(AIToolAccessResourceType.ToolInstance, "1", "docs"), TestContext.Current.CancellationToken));
            Assert.Null(await resolver.ResolveDefaultAsync(new AIToolAccessResource(AIToolAccessResourceType.McpConnection, "2", "files"), TestContext.Current.CancellationToken));
            Assert.Null(await resolver.ResolveDefaultAsync(new AIToolAccessResource(AIToolAccessResourceType.ToolInstance, "1", "docs"), TestContext.Current.CancellationToken));
        }

        var warning = Assert.Single(warnings);
        Assert.Contains(nameof(AIToolPermissionOptions.DefaultPolicyName), warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that the resolver, which is scoped, warns about the missing default policy once, not once per request.
    /// </summary>
    [Fact]
    public async Task ResolveDefaultAsync_WithoutADefaultPolicy_WarnsOnce_AcrossRequests()
    {
        var (provider, warnings) = CreateServices(defaultPolicyName: null);

        using (provider)
        {
            for (var request = 0; request < 3; request++)
            {
                using var scope = provider.CreateScope();
                var resolver = scope.ServiceProvider.GetRequiredService<IAIToolPermissionResolver>();

                Assert.Null(await resolver.ResolveDefaultAsync(new AIToolAccessResource(AIToolAccessResourceType.ToolInstance, "1", "docs"), TestContext.Current.CancellationToken));
            }
        }

        Assert.Single(warnings);
    }


    /// <summary>
    /// Verifies that a configured default policy decides the default permission without a warning.
    /// </summary>
    [Fact]
    public async Task ResolveDefaultAsync_WithADefaultPolicy_UsesItWithoutAWarning()
    {
        var (provider, warnings) = CreateServices(defaultPolicyName: "AIToolsDefault");

        using (provider)
        {
            var resolver = provider.GetRequiredService<IAIToolPermissionResolver>();

            Assert.NotNull(await resolver.ResolveDefaultAsync(new AIToolAccessResource(AIToolAccessResourceType.ToolInstance, "1", "docs"), TestContext.Current.CancellationToken));
        }

        Assert.Empty(warnings);
    }

    private static (ServiceProvider Provider, List<string> Warnings) CreateServices(string defaultPolicyName)
    {
        var warnings = new List<string>();
        var services = new ServiceCollection();

        services.AddLogging(logging => logging.AddProvider(new WarningCollector(warnings)));
        services.AddAuthorizationCore(options => options.AddPolicy("AIToolsDefault", policy => policy.RequireAuthenticatedUser()));
        services.Configure<AIToolPermissionOptions>(options => options.DefaultPolicyName = defaultPolicyName);
        services.AddScoped<IAIToolPermissionResolver, DefaultAIToolPermissionResolver>();

        return (services.BuildServiceProvider(), warnings);
    }

    private sealed class WarningCollector : ILoggerProvider, ILogger
    {
        private readonly List<string> _warnings;

        public WarningCollector(List<string> warnings)
        {
            _warnings = warnings;
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Add(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
