using System.Runtime.CompilerServices;
using A2A;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.A2A.Services;

/// <summary>
/// The skills of a remote agent that can be offered, and the tool name each is offered under. The tool registry offers
/// these; the registry then leaves out more (a name that shadows another tool, for example), so the functions that list
/// or find agents list only the skills the request actually offered (<see cref="GetOfferedToolIds"/>).
/// </summary>
internal static class A2AOfferedSkills
{
    /// <summary>
    /// The most tags of a remote skill a model reads.
    /// </summary>
    public const int MaxTags = 20;

    /// <summary>
    /// The most skills of one remote agent that are offered. A card that lists more offers the first ones only: every
    /// skill becomes a tool, and a card with too many would push a request past the provider's limit on tools.
    /// </summary>
    public const int MaxSkillsPerConnection = 64;

    // The cards whose dropped skills were already logged. The card cache keeps one instance per fetch, so each fetched
    // version of a card is logged once, not on every request.
    private static readonly ConditionalWeakTable<AgentCard, object> _loggedCards = [];

    /// <summary>
    /// Gets the id of the tool registry entry of a remote skill.
    /// </summary>
    /// <param name="connectionId">The id of the connection.</param>
    /// <param name="skillName">The tool name of the skill.</param>
    /// <returns>The entry id.</returns>
    public static string ToolId(string connectionId, string skillName)
        => $"a2a:{connectionId}:{skillName}";

    /// <summary>
    /// Gets the ids of the remote skills a request handed to the model: the entries the tool registry kept after it left
    /// out the skills the caller may not use and the ones whose names shadow other tools.
    /// </summary>
    /// <param name="offeredContext">The completion context the discovery function was offered for.</param>
    /// <returns>The entry ids (see <see cref="ToolId"/>).</returns>
    public static HashSet<string> GetOfferedToolIds(AICompletionContext offeredContext)
    {
        return offeredContext is null
            ? []
            : offeredContext.GetOfferedToolEntries()
                .Where(entry => entry.Source == ToolRegistryEntrySource.A2AAgent && !string.IsNullOrEmpty(entry.Id))
                .Select(entry => entry.Id)
                .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Determines whether a request offered any skill of a connection, so a discovery function does not fetch the card
    /// of a connection it would list nothing of.
    /// </summary>
    /// <param name="offeredIds">The offered entry ids (see <see cref="GetOfferedToolIds"/>).</param>
    /// <param name="connectionId">The id of the connection.</param>
    /// <returns><see langword="true"/> when one of its skills was offered.</returns>
    public static bool OffersAnySkillOf(HashSet<string> offeredIds, string connectionId)
    {
        var prefix = ToolId(connectionId, string.Empty);

        return offeredIds.Any(id => id.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Gets the skills of an agent card that can be offered, each with its tool name. Skills whose names are the same once
    /// they are made valid (compared ignoring case, as tool names are matched) are all left out: which one the model would
    /// get must not depend on the order the remote agent lists them in. A name longer than
    /// <see cref="RemoteToolText.MaxToolNameLength"/> is left out too, and past <see cref="MaxSkillsPerConnection"/> the
    /// rest of the card is. What is left out is logged once for each fetched card.
    /// </summary>
    /// <param name="agentCard">The agent card.</param>
    /// <param name="connection">The connection the card came from.</param>
    /// <param name="logger">The logger, or <see langword="null"/> to log nothing.</param>
    /// <returns>The skills and their tool names.</returns>
    public static List<(AgentSkill Skill, string Name)> Get(AgentCard agentCard, A2AConnection connection, ILogger logger)
    {
        if (agentCard?.Skills is null)
        {
            return [];
        }

        var named = agentCard.Skills
            .Select(skill => (Skill: skill, Name: SanitizeToolName(skill?.Id ?? skill?.Name ?? connection.DisplayText)))
            .Where(pair => pair.Skill is not null && pair.Name is not null)
            .ToList();
        var nameCounts = named
            .GroupBy(pair => pair.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var offered = new List<(AgentSkill Skill, string Name)>(Math.Min(named.Count, MaxSkillsPerConnection));

        // The skills a remote agent controls the names of are logged once for each fetched card, not on every request.
        var log = logger is not null && _loggedCards.TryAdd(agentCard, null) ? logger : null;

        foreach (var pair in named)
        {
            if (nameCounts[pair.Name] > 1)
            {
                log?.LogWarning(
                    "The skill '{SkillName}' of A2A connection '{ConnectionId}' is not offered because another skill of the agent has the same name.",
                    RemoteToolText.LimitName(pair.Name),
                    connection.ItemId);

                continue;
            }

            if (!RemoteToolText.IsValidToolName(pair.Name))
            {
                log?.LogWarning(
                    "The skill '{SkillName}' of A2A connection '{ConnectionId}' is not offered because its name is longer than {MaxLength} characters.",
                    RemoteToolText.LimitName(pair.Name),
                    connection.ItemId,
                    RemoteToolText.MaxToolNameLength);

                continue;
            }

            if (offered.Count >= MaxSkillsPerConnection)
            {
                log?.LogWarning(
                    "A2A connection '{ConnectionId}' lists more than {MaxSkills} skills, so only the first {MaxSkills} are offered.",
                    connection.ItemId,
                    MaxSkillsPerConnection,
                    MaxSkillsPerConnection);

                break;
            }

            offered.Add(pair);
        }

        return offered;
    }

    /// <summary>
    /// Cleans the tags of a remote skill for a model to read: each is cut like a name, and at most
    /// <see cref="MaxTags"/> are kept.
    /// </summary>
    /// <param name="tags">The tags.</param>
    /// <returns>The cleaned tags, or <see langword="null"/> when there are none.</returns>
    public static string[] LimitTags(IEnumerable<string> tags)
    {
        if (tags is null)
        {
            return null;
        }

        var limited = tags
            .Select(RemoteToolText.LimitName)
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Take(MaxTags)
            .ToArray();

        return limited.Length > 0 ? limited : null;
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
