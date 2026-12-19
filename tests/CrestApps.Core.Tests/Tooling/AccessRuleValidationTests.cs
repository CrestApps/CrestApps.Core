using CrestApps.Core.AI.A2A.Handlers;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Models;
using Microsoft.Extensions.Localization;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Checks that the access rules of agents and A2A connections are validated on every save, as those of tool instances
/// and MCP connections are.
/// </summary>
public sealed class AccessRuleValidationTests
{
    [Theory]
    [InlineData(AIToolCallers.Anyone, true)]
    [InlineData(AIToolCallers.Permissions, false)]
    [InlineData((AIToolCallers)42, false)]
    public async Task AnAgentRule_IsValidatedOnSave(AIToolCallers callers, bool valid)
    {
        var agent = new AIProfile { ItemId = "agent-1", Name = "agent", Type = AIProfileType.Agent };
        agent.Put(new AIAgentAccessMetadata { Callers = callers });

        var context = new ValidatingContext<AIProfile>(agent);

        await new AIAgentAccessCatalogHandler(new KeyLocalizer<AIAgentAccessCatalogHandler>()).ValidatingAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(valid, context.Result.Succeeded);
    }

    [Theory]
    [InlineData(AIToolKind.External, AIToolCallers.Anyone, true)]
    [InlineData(AIToolKind.Security, AIToolCallers.Anyone, false)]
    [InlineData((AIToolKind)99, AIToolCallers.SignedInUsers, false)]
    public async Task AnA2AConnectionRule_IsValidatedOnSave(AIToolKind kind, AIToolCallers callers, bool valid)
    {
        var connection = new A2AConnection { ItemId = "a2a-1" };
        connection.Put(new A2AConnectionAccessMetadata { Kind = kind, Callers = callers });

        var context = new ValidatingContext<A2AConnection>(connection);

        await new A2AConnectionAccessCatalogHandler(new KeyLocalizer<A2AConnectionAccessCatalogHandler>()).ValidatingAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(valid, context.Result.Succeeded);
    }

    private sealed class KeyLocalizer<T> : IStringLocalizer<T>
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, name);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
