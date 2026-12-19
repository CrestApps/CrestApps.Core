using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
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
    private readonly ILogger<A2AToolRegistryProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="A2AToolRegistryProvider"/> class.
    /// </summary>
    /// <param name="connectionStore">The connection store.</param>
    /// <param name="agentCardCache">The agent card cache.</param>
    /// <param name="logger">The logger.</param>
    public A2AToolRegistryProvider(
        ICatalog<A2AConnection> connectionStore,
        IA2AAgentCardCacheService agentCardCache,
        ILogger<A2AToolRegistryProvider> logger)
    {
        _connectionStore = connectionStore;
        _agentCardCache = agentCardCache;
        _logger = logger;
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

        foreach (var connectionId in connectionIds)
        {
            var connection = await _connectionStore.FindByIdAsync(connectionId, cancellationToken);

            if (connection is null || string.IsNullOrWhiteSpace(connection.Endpoint))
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

                foreach (var skill in agentCard.Skills)
                {
                    var skillName = SanitizeToolName(skill.Id ?? skill.Name ?? connection.DisplayText);

                    if (skillName is null)
                    {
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
