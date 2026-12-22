using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Handlers;

/// <summary>
/// Completion service handler that resolves scoped tool entries from the context
/// and configures <see cref="ChatOptions.Tools"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every entry reaching this handler has already been scoped to its resource's configuration
/// (profile- or interaction-selected tools, admin-attached MCP connections, and context-driven
/// system tools) and offered to the caller of the request by the registry.
/// </para>
/// <para>
/// The same rules apply to an AI session, a chat interaction and an agent: the materializer offers an entry only when
/// <see cref="IAIToolAccessGate"/> offers it to the caller, and wraps each tool in the access check that runs before
/// every call. A visitor gets only the tools every visitor may call.
/// </para>
/// </remarks>
public sealed class FunctionInvocationAICompletionServiceHandler : IAICompletionServiceHandler
{
    /// <summary>
    /// Key used to store scoped <see cref="ToolRegistryEntry"/> instances in
    /// <see cref="AICompletionContext.AdditionalProperties"/> so the handler can
    /// resolve tools from their factories without a second registry lookup.
    /// </summary>
    public const string ScopedEntriesKey = "_scopedToolEntries";

    private readonly IToolMaterializer _toolMaterializer;
    private readonly ILogger<FunctionInvocationAICompletionServiceHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FunctionInvocationAICompletionServiceHandler"/> class.
    /// </summary>
    /// <param name="toolMaterializer">The shared scoped-entries-to-tools materializer.</param>
    /// <param name="logger">The logger.</param>
    public FunctionInvocationAICompletionServiceHandler(
        IToolMaterializer toolMaterializer,
        ILogger<FunctionInvocationAICompletionServiceHandler> logger)
    {
        _toolMaterializer = toolMaterializer;
        _logger = logger;
    }

    /// <summary>
    /// Configures the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task ConfigureAsync(CompletionServiceConfigureContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.IsFunctionInvocationSupported ||
            context.CompletionContext is null ||
                !context.CompletionContext.AdditionalProperties.TryGetValue(ScopedEntriesKey, out var entriesObj) ||
                    entriesObj is not IReadOnlyList<ToolRegistryEntry> scopedEntries ||
                        scopedEntries.Count == 0)
        {
            return;
        }

        context.ChatOptions.Tools ??= [];

        // The registry offered these entries to the caller of the request, and the materializer offers each one again
        // and wraps it in the access check, whether the request is an AI session, a chat interaction or an agent.
        var result = await _toolMaterializer.MaterializeAsync(
            scopedEntries,
            new ToolMaterializationOptions
            {
                // A tool that requires an approval never runs without one: when this request cannot ask a person,
                // the tool is replaced with one that tells the model why it was not run.
                SupportsToolApproval = context.CompletionContext.AdditionalProperties.TryGetValue(AICompletionContextKeys.ToolApprovalSupported, out var approvalValue) &&
                    approvalValue is true,

                // Unless the request's approval policy lets the tool run without asking; each such call is audited.
                ApprovalPolicy = context.CompletionContext.GetToolApprovalPolicy(),
            },
            cancellationToken);

        foreach (var tool in result.Tools)
        {
            context.ChatOptions.Tools.Add(tool);
        }

        // Tools that describe other tools to the model (findToolsForTask) name only these.
        context.CompletionContext.SetOfferedToolEntries(scopedEntries, result.Tools);
    }
}
