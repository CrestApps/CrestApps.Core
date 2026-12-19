using CrestApps.Core.AI;
using CrestApps.Core.AI.A2A;
using CrestApps.Core.AI.Documents;
using CrestApps.Core.AI.Documents.Pdf;
using CrestApps.Core.AI.Documents.Word;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.SharedState;
using CrestApps.Core.AI.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Keeps every tool the framework ships usable in a host that sets
/// <see cref="AIToolDefinitionOptions.RequireAccessRules"/>.
/// </summary>
public sealed class CoreToolsDeclareAccessRulesTests
{
    [Fact]
    public void EveryToolOfTheFramework_DeclaresWhoMayCallIt()
    {
        Assert.Empty(GetToolDefinitions().GetToolsWithoutAccessRule());
    }

    [Fact]
    public void TheToolsChecked_AreAllTheToolsOfTheFramework()
    {
        // A tool names itself with one of these constants. A tool that is missing here is registered by a method that
        // GetToolDefinitions does not call yet. The shared state tool is created for one run and never registered.
        var registered = GetToolDefinitions().Tools.Values
            .Select(tool => tool.ToolType)
            .ToHashSet();
        var missing = registered
            .Select(type => type.Assembly)
            .Distinct()
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.IsAssignableTo(typeof(AITool)) && !type.IsAbstract)
            .Where(type => type.GetField("TheName") is { IsLiteral: true } || type.GetField("FunctionName") is { IsLiteral: true })
            .Where(type => !registered.Contains(type) && type != typeof(UpdateSharedStateFunction))
            .Select(type => type.FullName)
            .ToList();

        Assert.Empty(missing);
    }

    [Fact]
    public void TheCurrentDateTimeTool_IsAReadTool_ThatExposingEveryToolIncludes()
    {
        Assert.True(GetToolDefinitions().TryGetTool(CurrentDateTimeTool.TheName, out var definition));
        Assert.Equal(AIToolKind.Read, definition.Kind);
        Assert.True(definition.IsExposedToDirectClients(CurrentDateTimeTool.TheName, exposeAll: true, new HashSet<string>()));
    }

    private static AIToolDefinitionOptions GetToolDefinitions()
    {
        var services = new ServiceCollection();

        services.AddCoreAIServices();
        services.AddCoreAIOrchestration();
        services.AddCoreAIMemory();
        services.AddCoreAIDataSourceRag();
        services.AddCoreAIDocumentProcessing();
        services.AddCoreAIPresentationAgent();
        services.AddCoreAIPdfDocumentProcessing();
        services.AddCoreAIWordDocumentProcessing();
        services.AddCoreAIA2AClient();
        services.AddCoreAIMcpClient();

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value;
    }
}
