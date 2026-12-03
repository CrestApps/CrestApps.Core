namespace CrestApps.Core.AI.Agents;

/// <summary>
/// The specialist AI agents defined in code with <c>AddAIAgent</c>, by name, and the settings every one of them shares.
/// </summary>
public sealed class AIAgentOptions
{
    /// <summary>
    /// The default largest number of tools a code-defined agent carries.
    /// </summary>
    public const int DefaultMaxToolCount = 20;

    /// <summary>
    /// The default rules every code-defined agent follows, added to its system message after its own instructions.
    /// </summary>
    /// <remarks>
    /// The lines are joined with <c>\n</c> rather than written as a multi-line literal, so the text is the same whatever
    /// line endings the source file was checked out with.
    /// </remarks>
    public const string DefaultSharedInstructions =
        "How you work:\n" +
        "- Look things up with your tools before you change them, and use the ids they return. Never guess an id or a name.\n" +
        "- Do only what the job asks. When it leaves out something you need and your tools can't find it, say what is missing instead of guessing.\n" +
        "- When part of the job needs a tool you don't have, say that this part isn't available here. Don't say you couldn't retrieve it.\n" +
        "- Some tools ask the person for approval before they run. When a tool says you are not allowed, or that nothing was changed, report that as it is and don't look for a way around it.\n" +
        "- When you are done, say what you changed or found, with names and ids, in a few plain sentences. Never say something was done when a tool said it wasn't.";

    private readonly Dictionary<string, AIAgentDefinition> _agents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the agents by name.
    /// </summary>
    public IReadOnlyDictionary<string, AIAgentDefinition> Agents => _agents;

    /// <summary>
    /// Gets or sets the largest number of tools a code-defined agent carries, so its instructions can be written for
    /// every one of them. The tools past the limit are dropped in the order the agent names them. A value less than
    /// <c>1</c> means no limit. Defaults to <see cref="DefaultMaxToolCount"/>.
    /// </summary>
    public int MaxToolCount { get; set; } = DefaultMaxToolCount;

    /// <summary>
    /// Gets or sets the rules every code-defined agent follows, added to its system message after its own
    /// instructions. Set it to word the rules for the host, or to an empty string to leave them out. Defaults to
    /// <see cref="DefaultSharedInstructions"/>.
    /// </summary>
    public string SharedInstructions { get; set; } = DefaultSharedInstructions;

    /// <summary>
    /// Gets the agent with the name, adding it when it isn't there yet.
    /// </summary>
    /// <param name="name">The technical name of the agent.</param>
    /// <returns>The agent's definition.</returns>
    public AIAgentDefinition GetOrAdd(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (!_agents.TryGetValue(name, out var definition))
        {
            definition = new AIAgentDefinition(name);
            _agents[name] = definition;
        }

        return definition;
    }
}
