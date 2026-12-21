using CrestApps.Core.AI.Models;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Default <see cref="IToolMaterializer"/>. Resolves each scoped <see cref="ToolRegistryEntry"/> to an
/// <see cref="AITool"/> via its factory, de-duplicating by function name, and ordering the application's tools ahead of
/// remote ones (MCP tools and A2A skills), so a remote tool never takes the name of a tool of the application. Only the
/// entries the <see cref="IAIToolAccessGate"/> offers to the caller are created, and each created
/// function is wrapped in one access check, outside its approval wrapper, that asks the gate before every call.
/// </summary>
public sealed class DefaultToolMaterializer : IToolMaterializer
{
    private readonly IAIToolAccessGate _accessGate;
    private readonly IUserAccessor _userAccessor;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<DefaultToolMaterializer> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultToolMaterializer"/> class.
    /// </summary>
    /// <param name="accessGate">The access gate, which decides which entries are offered to the caller.</param>
    /// <param name="serviceProvider">The service provider passed to each tool factory.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="userAccessor">The accessor of the caller, or <see langword="null"/> when there is none: then the caller is a visitor.</param>
    public DefaultToolMaterializer(
        IAIToolAccessGate accessGate,
        IServiceProvider serviceProvider,
        ILogger<DefaultToolMaterializer> logger,
        IUserAccessor userAccessor = null)
    {
        _accessGate = accessGate;
        _userAccessor = userAccessor;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ToolMaterializationResult> MaterializeAsync(
        IReadOnlyList<ToolRegistryEntry> entries,
        ToolMaterializationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        options ??= ToolMaterializationOptions.Default;

        if (entries.Count == 0)
        {
            return new ToolMaterializationResult();
        }

        // The caller is whoever owns the request now; a null principal is a visitor. Entries from the registry were
        // offered to the same caller already, and the gate remembers its answers for the request.
        var caller = AIToolCaller.From(_userAccessor);

        var addedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tools = new List<AITool>(entries.Count);
        Dictionary<string, string> denied = null;
        var offerNotes = _serviceProvider?.GetService<AIToolOfferNotes>();

        // Snapshot a stable partition before authorization or factory callbacks can mutate the source: the
        // application's tools keep their order, remote tools (MCP tools and A2A skills) are appended in original order
        // after them, so a name both use is the application's.
        var orderedEntries = new ToolRegistryEntry[entries.Count];
        var localIndex = 0;
        var remoteIndex = orderedEntries.Length;

        foreach (var entry in entries)
        {
            if (IsRemote(entry))
            {
                orderedEntries[--remoteIndex] = entry;
            }
            else
            {
                orderedEntries[localIndex++] = entry;
            }
        }

        Array.Reverse(orderedEntries, remoteIndex, orderedEntries.Length - remoteIndex);

        foreach (var entry in orderedEntries)
        {
            if (entry.AccessSubject is null)
            {
                AITelemetry.ToolDenials.Add(1, new KeyValuePair<string, object>(AITelemetry.ReasonTag, "no_subject"));

                _logger.LogWarning(
                    "Tool '{ToolName}' from {Source} ({Id}) is not offered because its registry entry does not say who may call it. Set ToolRegistryEntry.AccessSubject.",
                    entry.Name, entry.Source, entry.Id);

                (denied ??= new(StringComparer.OrdinalIgnoreCase))[entry.Name] = AIToolOfferNotes.NoRule;

                continue;
            }

            if (!await _accessGate.CanOfferAsync(entry.AccessSubject, caller, cancellationToken))
            {
                AITelemetry.ToolDenials.Add(1, new KeyValuePair<string, object>(AITelemetry.ReasonTag, entry.AccessSubject.Rule is null ? "no_rule" : "access"));

                (denied ??= new(StringComparer.OrdinalIgnoreCase))[entry.Name] = entry.AccessSubject.Rule is null
                    ? AIToolOfferNotes.NoRule
                    : offerNotes?.GetReason(entry.AccessSubject) ?? AIToolOfferNotes.NotAllowed;

                continue;
            }

            if (entry.CreateAsync is null)
            {
                _logger.LogWarning("Tool entry '{ToolName}' ({Id}) has no ToolFactory. Skipping.", entry.Name, entry.Id);
                continue;
            }

            // Skip duplicate function names.
            if (!addedNames.Add(entry.Name))
            {
                if (IsRemote(entry))
                {
                    _logger.LogWarning(
                        "The remote tool '{ToolName}' from {Source} ({Id}) is not offered because another tool of the same name is.",
                        entry.Name, entry.Source, entry.Id);
                }
                else if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Skipping tool '{ToolName}' from {Source} ({Id}) - name already registered.",
                        entry.Name, entry.Source, entry.Id);
                }

                continue;
            }

            try
            {
                var tool = await entry.CreateAsync(_serviceProvider);

                if (tool is null)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("ToolFactory returned null for '{ToolName}' ({Id}).", entry.Name, entry.Id);
                    }

                    continue;
                }

                var offered = WrapForApproval(tool, entry, options, _logger);

                if (offered is null)
                {
                    // The tool requires a person's approval and cannot be wrapped for one, so it is never offered.
                    AITelemetry.ToolDenials.Add(1, new KeyValuePair<string, object>(AITelemetry.ReasonTag, "approval"));

                    _logger.LogWarning(
                        "Tool '{ToolName}' from {Source} ({Id}) requires approval but is not an AIFunction, so no approval can be asked for it. It is left out.",
                        entry.Name, entry.Source, entry.Id);
                }
                else if (offered is ApprovalUnavailableAIFunction)
                {
                    // The tool requires a person's approval and this request cannot ask for one, so it never runs.
                    AITelemetry.ToolDenials.Add(1, new KeyValuePair<string, object>(AITelemetry.ReasonTag, "approval"));

                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(
                            "Tool '{ToolName}' from {Source} ({Id}) requires approval and the caller cannot ask for one. It is offered as a tool that does not run.",
                            entry.Name, entry.Source, entry.Id);
                    }
                }

                if (offered is not null)
                {
                    // The access check goes outside the approval, so a call the caller may not make is refused before
                    // the tool, and an approval given earlier does not stand in for it.
                    tools.Add(WrapForAccess(offered, entry, _logger));
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create tool '{ToolName}' ({Id}). Skipping.", entry.Name, entry.Id);
            }
        }

        // Entries from the registry were offered already, so this is rare: entries a caller handed in directly.
        await AIToolAuditor.RecordOfferDenialsAsync(_serviceProvider, caller, (IReadOnlyDictionary<string, string>)denied, _logger, cancellationToken);

        return new ToolMaterializationResult
        {
            Tools = tools,
        };
    }

    /// <summary>
    /// Whether an entry is a remote tool: an MCP server's tool or an A2A agent's skill, by its source or its access
    /// subject.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns><see langword="true"/> for a remote tool.</returns>
    private static bool IsRemote(ToolRegistryEntry entry)
    {
        return entry.Source is ToolRegistryEntrySource.McpServer or ToolRegistryEntrySource.A2AAgent ||
            entry.AccessSubject?.Type is AIToolAccessSubjectType.McpTool or AIToolAccessSubjectType.A2AAgent;
    }

    /// <summary>
    /// Wraps a created tool in the access check of its registry entry, outside its approval wrapper, so the gate
    /// decides each call with the arguments of the call and the caller of the request. A tool that is not a function
    /// is not run by the function invocation, so it is returned as it is: the offer already decided it.
    /// </summary>
    /// <param name="tool">The tool, with its approval wrapper when it has one.</param>
    /// <param name="entry">The registry entry the tool came from.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>The wrapped tool, or <see langword="null"/> when <paramref name="tool"/> is.</returns>
    internal static AITool WrapForAccess(AITool tool, ToolRegistryEntry entry, ILogger logger = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (tool is not AIFunction function || entry.AccessSubject is null)
        {
            return tool;
        }

        // A function the provider already wrapped is kept only when it checks the entry's own subject: one wrapped with
        // another subject, which may be looser, is wrapped again so the entry's rule is checked too.
        if (function is AccessCheckedAIFunction { Subject: not null } checkedFunction && checkedFunction.Subject == entry.AccessSubject)
        {
            return function;
        }

        return new AccessCheckedAIFunction(entry.AccessSubject, function, logger);
    }

    /// <summary>
    /// Prepares a tool that requires an approval for the request. When the caller can ask a person, the tool is
    /// wrapped in <see cref="ApprovalRequiredAIFunction"/>, so the function invocation pauses for the approval instead
    /// of running it. When the caller cannot ask, the tool never runs: it is replaced with a function of the same
    /// name and schema that does not run it and tells the model why, so the model can tell the user. When the
    /// request's approval policy lets the tool run without asking (see <see cref="ToolApprovalPolicy.RunsWithoutAsking"/>),
    /// it is wrapped in <see cref="AutoApprovedAIFunction"/>, which runs it and logs and counts each call. A tool that
    /// does not require an approval is returned as it is.
    /// </summary>
    /// <param name="tool">The materialized tool.</param>
    /// <param name="entry">The registry entry the tool came from.</param>
    /// <param name="options">The materialization options.</param>
    /// <param name="logger">The logger the calls that run without asking are logged to.</param>
    /// <returns>
    /// The tool to offer, or <see langword="null"/> when the tool must be approved and is not an
    /// <see cref="AIFunction"/>: such a tool can be neither wrapped for an approval nor replaced, nor audited when it
    /// runs without asking, so it is left out, whatever the caller and the policy.
    /// </returns>
#pragma warning disable MEAI001 // ApprovalRequiredAIFunction is a preview API of Microsoft.Extensions.AI.
    internal static AITool WrapForApproval(AITool tool, ToolRegistryEntry entry, ToolMaterializationOptions options, ILogger logger = null)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(entry);
        options ??= ToolMaterializationOptions.Default;

        if (!entry.RequiresApproval ||
            tool is ApprovalRequiredAIFunction ||
            tool is ApprovalUnavailableAIFunction ||
            tool is AutoApprovedAIFunction)
        {
            return tool;
        }

        // A tool that is not a function (a provider-hosted tool, for example) is not run by the function invocation,
        // so an approval cannot be asked for it: offering it would let it run unasked.
        if (tool is not AIFunction function)
        {
            return null;
        }

        // The approval policy lets the tool run without asking: its kind requires the approval, not its own
        // registration. The call is audited when it runs.
        if (options.ApprovalPolicy?.RunsWithoutAsking(entry) == true)
        {
            return new AutoApprovedAIFunction(function, entry.Kind, logger ?? NullLogger.Instance);
        }

        if (options.SupportsToolApproval)
        {
            return new ApprovalRequiredAIFunction(function);
        }

        return new ApprovalUnavailableAIFunction(function);
    }
#pragma warning restore MEAI001
}
