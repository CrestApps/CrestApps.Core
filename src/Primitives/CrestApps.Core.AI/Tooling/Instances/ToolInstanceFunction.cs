using CrestApps.Core.AI.Models;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling.Instances;

/// <summary>
/// The function of a configured <see cref="AIToolInstance"/>. An administrator may change or delete the instance while a
/// long session, such as a realtime voice one, still offers it, so each call reads the instance again: it is checked
/// against the rule it has now and runs with the settings and credentials it has now.
/// </summary>
internal sealed class ToolInstanceFunction : DelegatingAIFunction, ICurrentAccessSubject
{
    private readonly AIToolInstance _instance;
    private readonly string _functionName;

    /// <summary>
    /// Initializes a new instance of the <see cref="ToolInstanceFunction"/> class.
    /// </summary>
    /// <param name="innerFunction">The function the instance's source created when the instance was offered.</param>
    /// <param name="instance">The instance as it was offered.</param>
    /// <param name="functionName">The name the function is offered by.</param>
    public ToolInstanceFunction(AIFunction innerFunction, AIToolInstance instance, string functionName)
        : base(innerFunction)
    {
        _instance = instance;
        _functionName = functionName;
    }

    /// <inheritdoc/>
    public async ValueTask<AIToolAccessSubject> GetCurrentSubjectAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var current = await FindCurrentAsync(services, cancellationToken);

        return current is null
            ? null
            : services.GetService<IOptions<AIOptions>>()?.Value.CreateToolInstanceSubject(current, _functionName);
    }

    /// <inheritdoc/>
    protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (arguments?.Services?.GetService<INamedCatalog<AIToolInstance>>() is null)
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken);
        }

        var services = arguments.Services;
        var current = await FindCurrentAsync(services, cancellationToken);

        if (current is null ||
            services.GetKeyedService<IAIToolInstanceSource>(current.Source)?.CreateTool(current) is not AIFunction function)
        {
            AIToolInvocation.ReportFailure();

            return $"The tool '{_functionName}' was not run: it was removed or replaced since it was offered.";
        }

        return await function.InvokeAsync(arguments, cancellationToken);
    }

    /// <summary>
    /// Finds the instance as it is now.
    /// </summary>
    /// <returns>The instance, or <see langword="null"/> when it is gone or is no longer the tool that was offered.</returns>
    private async ValueTask<AIToolInstance> FindCurrentAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<INamedCatalog<AIToolInstance>>() is not { } catalog)
        {
            return null;
        }

        var current = await catalog.FindByNameAsync(_instance.Name, cancellationToken);

        return current is not null &&
            string.Equals(current.ItemId, _instance.ItemId, StringComparison.Ordinal) &&
            string.Equals(current.Source, _instance.Source, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.GetFunctionName(), _functionName, StringComparison.Ordinal)
                ? current
                : null;
    }
}
