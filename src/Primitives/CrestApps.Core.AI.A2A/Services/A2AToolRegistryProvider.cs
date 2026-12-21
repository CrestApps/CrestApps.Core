using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.A2A.Services;

/// <summary>
/// Provides tool registry entries for agents from remote A2A connections.
/// Each agent exposed by a connected A2A host becomes a tool entry that the orchestrator can invoke.
/// </summary>
internal sealed class A2AToolRegistryProvider : IToolRegistryProvider
{
    private readonly ICatalog<A2AConnection> _connectionStore;
    private readonly IA2AAgentCardCacheService _agentCardCache;
    private readonly IAIToolAccessGate _accessGate;
    private readonly IUserAccessor _userAccessor;
    private readonly ILogger<A2AToolRegistryProvider> _logger;
    private readonly AIToolOfferNotes _offerNotes;

    /// <summary>
    /// Initializes a new instance of the <see cref="A2AToolRegistryProvider"/> class.
    /// </summary>
    /// <param name="connectionStore">The connection store.</param>
    /// <param name="agentCardCache">The agent card cache.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="accessGate">
    /// The access gate, which decides whether the caller may use a connection before its agent card is fetched, or
    /// <see langword="null"/> when none is registered: then no connection's skills are listed.
    /// </param>
    /// <param name="userAccessor">The accessor of the caller, or <see langword="null"/> when there is none: then the caller is a visitor.</param>
    public A2AToolRegistryProvider(
        ICatalog<A2AConnection> connectionStore,
        IA2AAgentCardCacheService agentCardCache,
        ILogger<A2AToolRegistryProvider> logger,
        IAIToolAccessGate accessGate = null,
        IUserAccessor userAccessor = null,
        AIToolOfferNotes offerNotes = null)
    {
        _offerNotes = offerNotes;
        _connectionStore = connectionStore;
        _agentCardCache = agentCardCache;
        _logger = logger;
        _accessGate = accessGate;
        _userAccessor = userAccessor;
    }

    /// <summary>
    /// Gets tools.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The A2A tool registry entries.</returns>
    public async Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(
        AICompletionContext context,
        CancellationToken cancellationToken = default)
    {
        var connectionIds = context?.A2AConnectionIds;

        if (connectionIds is null || connectionIds.Length == 0)
        {
            return [];
        }

        var entries = new List<ToolRegistryEntry>();
        var caller = AIToolCaller.From(_userAccessor);

        foreach (var connectionId in connectionIds)
        {
            var connection = await _connectionStore.FindByIdAsync(connectionId, cancellationToken);

            if (connection is null || string.IsNullOrWhiteSpace(connection.Endpoint))
            {
                continue;
            }

            // A profile's connections reach here without the selection filter an interaction's go through. A caller who
            // may use none of the agent's skills must not make the application fetch its card with the connection's
            // stored credentials: the connection is skipped before the remote host is asked.
            if (!await A2AConnectionAccess.CanUseAsync(_accessGate, connection, caller, cancellationToken))
            {
                // Recorded with the tools the request did not offer, under the connection's name.
                _offerNotes?.NoteRefused(connection.DisplayText ?? connection.ItemId, AIToolOfferNotes.ConnectionAccess);

                continue;
            }

            try
            {
                var agentCard = await _agentCardCache.GetAgentCardAsync(connectionId, connection, cancellationToken);

                if (agentCard?.Skills is null)
                {
                    continue;
                }

                foreach (var (skill, skillName) in A2AOfferedSkills.Get(agentCard, connection, _logger))
                {
                    var capturedConnectionId = connectionId;

                    // The remote agent wrote the description: it is cut to a length so it cannot crowd out the prompt.
                    var description = RemoteToolText.Limit(skill.Description ?? agentCard.Description);
                    var subject = connection.CreateAccessSubject(skillName);

                    entries.Add(new ToolRegistryEntry
                    {
                        Id = A2AOfferedSkills.ToolId(connectionId, skillName),
                        Name = skillName,
                        Description = description,
                        Source = ToolRegistryEntrySource.A2AAgent,
                        SourceId = connectionId,
                        Kind = subject.Kind,
                        RequiresApproval = subject.RequiresApproval,

                        // An administrator's "always ask" on the connection is a floor no approval policy lowers.
                        ApprovalFloor = subject.ApprovalFloor,
                        AccessSubject = subject,
                        CreateAsync = _ => ValueTask.FromResult<AITool>(
                            new A2AAgentProxyTool(skillName, description, connection.Endpoint, capturedConnectionId, skill.Id ?? skill.Name)),
                    });
                }
            }
            catch (Exception ex)
            {
                A2ALog.FailedToLoadAgentCardForConnection(_logger, connectionId, ex);
            }
        }

        return entries;
    }
}
