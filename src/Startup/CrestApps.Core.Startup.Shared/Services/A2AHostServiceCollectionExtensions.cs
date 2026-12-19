using A2A;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// Registers the A2A request handling of the sample A2A hosts.
/// </summary>
public static class A2AHostServiceCollectionExtensions
{
    /// <summary>
    /// Registers the SDK's <see cref="A2AServer"/> with <typeparamref name="TAgentHandler"/> and an in-memory task store,
    /// behind an <see cref="A2AHostRequestHandler"/> that refuses the methods that read, list, cancel, follow or continue
    /// a task by its id, so no client can reach the tasks of another client.
    /// </summary>
    /// <typeparam name="TAgentHandler">The handler that answers each message.</typeparam>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddA2AHostRequestHandler<TAgentHandler>(this IServiceCollection services)
        where TAgentHandler : class, IAgentHandler
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IAgentHandler, TAgentHandler>();
        services.AddSingleton<ChannelEventNotifier>();
        services.AddSingleton<ITaskStore, InMemoryTaskStore>();
        services.AddSingleton<IA2ARequestHandler>(serviceProvider =>
            new A2AHostRequestHandler(
                new A2AServer(
                    serviceProvider.GetRequiredService<IAgentHandler>(),
                    serviceProvider.GetRequiredService<ITaskStore>(),
                    serviceProvider.GetRequiredService<ChannelEventNotifier>(),
                    serviceProvider.GetRequiredService<ILogger<A2AServer>>())));

        return services;
    }
}
