using A2A;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.A2A.Services;

/// <summary>
/// The skills of a remote agent that can be offered, and the tool name each is offered under. The tool registry and the
/// functions that list or find agents use the same skills, so a skill the registry leaves out is never listed either.
/// </summary>
internal static class A2AOfferedSkills
{
    /// <summary>
    /// The most tags of a remote skill a model reads.
    /// </summary>
    public const int MaxTags = 20;

    /// <summary>
    /// Gets the skills of an agent card that can be offered, each with its tool name. Skills whose names are the same once
    /// they are made valid (compared ignoring case, as tool names are matched) are all left out: which one the model would
    /// get must not depend on the order the remote agent lists them in.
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

        var offered = new List<(AgentSkill Skill, string Name)>(named.Count);

        foreach (var pair in named)
        {
            if (nameCounts[pair.Name] > 1)
            {
                logger?.LogWarning(
                    "The skill '{SkillName}' of A2A connection '{ConnectionId}' is not offered because another skill of the agent has the same name.",
                    pair.Name,
                    connection.ItemId);

                continue;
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
