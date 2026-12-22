using System.Text.Json;
using CrestApps.Core.AI.Extensions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.A2A.Functions;

/// <summary>
/// An AI system function that uses keyword search to find the most relevant AI tools for a given task. It searches only
/// the tools the request it was offered for handed to the model (see
/// <see cref="OfferedToolEntriesExtensions.GetOfferedToolEntries"/>), after the tools the caller may not use were left
/// out, and ranks them with <see cref="ToolRelevanceScoper.Search"/>, the scoring of tool search. It never resolves the
/// tool registry again.
/// </summary>
internal sealed class FindToolsForTaskFunction : AIFunction
{
    public const string TheName = "findToolsForTask";
    private static readonly JsonElement _jsonSchema = JsonSerializer.Deserialize<JsonElement>("""
    {
      "type": "object",
      "properties": {
        "taskDescription": {
          "type": "string",
          "description": "A description of the task to find relevant tools for."
        },
        "maxResults": {
          "type": "integer",
          "description": "Maximum number of tools to return. Defaults to 10."
        }
      },
      "required": ["taskDescription"],
      "additionalProperties": false
    }
    """);
    public override string Name => TheName;

    public override string Description
    {
        get
        {
            return "Finds the most relevant AI tools for a specific task using keyword and semantic matching. Returns tools ranked by relevance.";
        }
    }

    public override JsonElement JsonSchema => _jsonSchema;

    public override IReadOnlyDictionary<string, object> AdditionalProperties { get; } = new Dictionary<string, object>()
    {
        ["Strict"] = false,
    };

    /// <summary>
    /// Invokes core.
    /// </summary>
    /// <param name="arguments">The arguments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<object>(FindTools(arguments));
    }

    private static string FindTools(AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(arguments.Services);
        var logger = arguments.Services.GetRequiredService<ILogger<FindToolsForTaskFunction>>();
        if (!arguments.TryGetFirstString("taskDescription", out var taskDescription) || string.IsNullOrWhiteSpace(taskDescription))
        {
            return "A task description is required to find matching tools.";
        }

        var maxResults = 10;
        if (arguments.TryGetValue("maxResults", out var maxResultsObj))
        {
            if (maxResultsObj is int intVal)
            {
                maxResults = intVal;
            }
            else if (maxResultsObj is JsonElement element && element.TryGetInt32(out var parsed))
            {
                maxResults = parsed;
            }
        }

        // Only the tools the request the tool was offered for handed to the model are searched.
        var offeredContext = arguments.GetOfferedCompletionContext();

        if (offeredContext is null)
        {
            return "No tools were found matching the given task description.";
        }

        try
        {
            var scoper = arguments.Services.GetRequiredService<ToolRelevanceScoper>();
            var results = scoper.Search(taskDescription, maxResults, offeredContext.GetOfferedToolEntries());

            if (results is null || results.Count == 0)
            {
                return "No tools were found matching the given task description.";
            }

            var tools = results.Select(r => new
            {
                name = r.Name,
                description = r.Description,
                source = r.Source.ToString(),
            });

            return JsonSerializer.Serialize(tools);
        }
        catch (Exception ex)
        {
            A2ALog.FailedToSearchForTools(logger, ex);

            return "An error occurred while searching for tools.";
        }
    }
}
