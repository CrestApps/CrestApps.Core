using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.AI.Agents;

/// <summary>
/// Registers specialist AI agents defined in code.
/// </summary>
public static class AIAgentServiceCollectionExtensions
{
    /// <summary>
    /// Adds a specialist AI agent defined in code. <c>AddCoreAIServices()</c> lists it as an On demand agent profile,
    /// so it runs only for the profiles that name it in their agent list. Its tools may come from other packages: name
    /// them as strings, and the agent carries only the ones that are registered. Calling it again with the same name
    /// configures the same agent.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The technical name of the agent, such as <c>content-agent</c>. It never changes.</param>
    /// <param name="configure">Sets the agent's display text, description, instructions and tools.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddAIAgent(this IServiceCollection services, string name, Action<AIAgentDefinition> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        services.Configure<AIAgentOptions>(options => configure(options.GetOrAdd(name)));

        return services;
    }
}
