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
        IUserAccessor userAccessor = null)
    {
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
                continue;
            }

            try
            {
                var agentCard = await _agentCardCache.GetAgentCardAsync(connectionId, connection, cancellationToken);

                if (agentCard?.Skills is null)
                {
                    continue;
                }

                // Skills whose names are the same once they are made valid (compared ignoring case, as tool names are
                // matched) are all left out: which one the model would get must not depend on the order the remote
                // agent lists them in.
                var named = agentCard.Skills
                    .Select(skill => (Skill: skill, Name: SanitizeToolName(skill?.Id ?? skill?.Name ?? connection.DisplayText)))
                    .Where(pair => pair.Skill is not null && pair.Name is not null)
                    .ToList();
                var nameCounts = named
                    .GroupBy(pair => pair.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

                foreach (var (skill, skillName) in named)
                {
                    if (nameCounts[skillName] > 1)
                    {
                        _logger.LogWarning(
                            "The skill '{SkillName}' of A2A connection '{ConnectionId}' is not offered because another skill of the agent has the same name.",
                            skillName,
                            connectionId);

                        continue;
                    }

                    var capturedConnectionId = connectionId;

                    // The remote agent wrote the description: it is cut to a length so it cannot crowd out the prompt.
                    var description = RemoteToolText.Limit(skill.Description ?? agentCard.Description);
                    var subject = connection.CreateAccessSubject(skillName);

                    entries.Add(new ToolRegistryEntry
                    {
                        Id = $"a2a:{connectionId}:{skillName}",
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
                            new A2AAgentProxyTool(skillName, description, connection.Endpoint, capturedConnectionId)),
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

    /// <summary>
    /// Replaces each character that is not an ASCII letter, an ASCII digit or an underscore with an underscore. Letters
    /// and digits of other alphabets are replaced too, so a skill cannot take a name that only looks like another tool's.
    /// </summary>
    /// <param name="name">The tool name.</param>
    /// <returns>
    /// The original name when valid; otherwise, a sanitized name, or <see langword="null"/> when there is no name.
    /// </returns>
    private static string SanitizeToolName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];

            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                continue;
            }

            return string.Create(name.Length, name, static (sanitized, value) =>
            {
                for (var j = 0; j < value.Length; j++)
                {
                    var character = value[j];

                    if (char.IsAsciiLetterOrDigit(character) || character == '_')
                    {
                        sanitized[j] = character;
                    }
                    else
                    {
                        sanitized[j] = '_';
                    }
                }
            });
        }

        return name;
    }
}
