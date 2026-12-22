using CrestApps.Core.AI;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Templates.Models;
using CrestApps.Core.Templates.Services;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Tests.Core.Orchestration;

public sealed class DataSourceOrchestrationHandlerTests
{
    [Fact]
    public async Task BuiltAsync_WithConfiguredDataSource_AddsAvailabilityInstructions()
    {
        var handler = CreateHandler();
        var context = new OrchestrationContext
        {
            CompletionContext = new AICompletionContext
            {
                DataSourceId = "ds1",
            },
        };
        await handler.BuiltAsync(new OrchestrationContextBuiltContext(new AIProfile(), context), TestContext.Current.CancellationToken);
        var systemMessage = context.SystemMessageBuilder.ToString();
        Assert.Contains("[Configured Data Source]", systemMessage);
        Assert.Contains(SystemToolNames.SearchDataSources, systemMessage);
        Assert.Contains(SystemToolNames.SearchDataSources, context.MustIncludeTools);
    }

    [Fact]
    public async Task BuiltAsync_WithoutConfiguredDataSource_DoesNothing()
    {
        var handler = CreateHandler();
        var context = new OrchestrationContext
        {
            CompletionContext = new AICompletionContext(),
        };
        await handler.BuiltAsync(new OrchestrationContextBuiltContext(new AIProfile(), context), TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, context.SystemMessageBuilder.ToString());
        Assert.Empty(context.MustIncludeTools);
    }

    [Fact]
    public async Task BuiltAsync_ASearchToolTheCallerMayNotUse_IsNotNamedInTheSystemMessage()
    {
        // No services, so the caller is a visitor, and the tool needs a permission.
        var handler = CreateHandler(AIToolAccessRule.ForPermission(new RolesAuthorizationRequirement(["Admin"])));
        var context = new OrchestrationContext
        {
            CompletionContext = new AICompletionContext
            {
                DataSourceId = "ds1",
            },
        };

        await handler.BuiltAsync(new OrchestrationContextBuiltContext(new AIProfile(), context), TestContext.Current.CancellationToken);

        Assert.DoesNotContain(SystemToolNames.SearchDataSources, context.SystemMessageBuilder.ToString());
        Assert.DoesNotContain(SystemToolNames.SearchDataSources, context.MustIncludeTools);
    }

    private static DataSourceOrchestrationHandler CreateHandler(AIToolAccessRule rule = null)
    {
        var toolOptions = new AIToolDefinitionOptions();
        toolOptions.SetTool(SystemToolNames.SearchDataSources, new AIToolDefinitionEntry(typeof(object)) { Name = SystemToolNames.SearchDataSources, Description = "Searches configured data sources.", Purpose = AIToolPurposes.DataSourceSearch, AccessRule = rule ?? AIToolAccessRule.AnonymousSafe, });

        return new DataSourceOrchestrationHandler(Options.Create(toolOptions), new FakeTemplateService(), NullLogger<DataSourceOrchestrationHandler>.Instance);
    }

    private sealed class FakeTemplateService : ITemplateService
    {
        public Task<IReadOnlyList<Template>> ListAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<Template>>([]);
        }

        public Task<Template> GetAsync(string id, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<Template>(null);
        }

        public Task<string> RenderAsync(string id, IDictionary<string, object> arguments = null, CancellationToken cancellationToken = default)
        {
            if (id == AITemplateIds.DataSourceAvailability)
            {
                var searchToolName = arguments != null && arguments.TryGetValue("searchToolName", out var searchToolNameObject) ? searchToolNameObject?.ToString() : null;

                return Task.FromResult(string.IsNullOrWhiteSpace(searchToolName) ? "[Configured Data Source]" : $"[Configured Data Source]{Environment.NewLine}{searchToolName}");
            }

            return Task.FromResult($"[Template: {id}]");
        }

        public Task<string> MergeAsync(IEnumerable<string> ids, IDictionary<string, object> arguments = null, string separator = "\n\n", CancellationToken cancellationToken = default)
        {
            return Task.FromResult(string.Join(separator, ids.Select(id => $"[Template: {id}]")));
        }
    }
}
