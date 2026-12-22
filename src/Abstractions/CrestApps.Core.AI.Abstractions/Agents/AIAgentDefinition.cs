namespace CrestApps.Core.AI.Agents;

/// <summary>
/// A specialist AI agent defined in code with <c>AddAIAgent</c>. It is listed as an On demand agent profile, so it runs
/// only for the profiles that name it in their agent list, and it carries the tools it names that are registered.
/// </summary>
public sealed class AIAgentDefinition
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AIAgentDefinition"/> class.
    /// </summary>
    /// <param name="name">The technical name of the agent: letters, digits, <c>-</c> and <c>_</c> only.</param>
    /// <exception cref="ArgumentException">The name is empty or holds any other character.</exception>
    public AIAgentDefinition(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // The model calls the agent by its name, as a tool, and model providers accept only these characters there.
        if (!IsValidName(name))
        {
            throw new ArgumentException($"The agent name '{name}' is not valid. Use letters, digits, '-' and '_' only.", nameof(name));
        }

        Name = name;
    }

    /// <summary>
    /// Gets the technical name of the agent, such as <c>content-agent</c>. The model calls the agent by this name and
    /// profiles store it in their agent list, so it never changes: letters, digits, <c>-</c> and <c>_</c> only.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets or sets the name people see, such as "Content Agent". The <see cref="Name"/> is used when it is empty.
    /// </summary>
    public string DisplayText { get; set; }

    /// <summary>
    /// Gets or sets what the agent does and when to hand it a job. The model reads it to choose the agent, and agent
    /// pickers show it. An agent without a description is not listed.
    /// </summary>
    public string Description { get; set; }

    /// <summary>
    /// Gets or sets the agent's own instructions: how it goes about its jobs with its tools.
    /// </summary>
    public string Instructions { get; set; }

    /// <summary>
    /// Gets the names of the agent's tools, in order. A tool that is not registered is left out, so the agent simply
    /// doesn't have it, and an agent with none of its tools registered is not listed. The agent carries at most
    /// <see cref="AIAgentOptions.MaxToolCount"/> tools; the ones past the limit are dropped in this order.
    /// </summary>
    public IList<string> ToolNames { get; } = [];

    /// <summary>
    /// Gets the names of the tools, among <see cref="ToolNames"/>, that only support the agent's own tools, such as a
    /// search other agents also carry. They don't list the agent by themselves: an agent whose own tools are all
    /// unregistered is not listed even when a supporting tool is registered.
    /// </summary>
    public IList<string> SupportingToolNames { get; } = [];

    /// <summary>
    /// Gets or sets who may call the agent. The default, <see cref="Tooling.AIToolCallers.Default"/>, needs the agent's
    /// default permission, as an agent stored as a profile does (Orchard Core's <c>AccessAIAgent_{name}</c>). Each tool
    /// the agent runs is also offered and checked for the same caller.
    /// </summary>
    public Tooling.AIToolCallers Callers { get; set; }

    /// <summary>
    /// Gets the names of the permissions, any of which lets a caller call the agent, when <see cref="Callers"/> is
    /// <see cref="Tooling.AIToolCallers.Permissions"/>.
    /// </summary>
    public IList<string> Permissions { get; } = [];

    /// <summary>
    /// Adds tools to the agent, in the order given. Blank names and names the agent already has are skipped.
    /// </summary>
    /// <param name="toolNames">The names of the tools.</param>
    /// <returns>This definition.</returns>
    public AIAgentDefinition AddTools(params string[] toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        foreach (var toolName in toolNames)
        {
            if (!string.IsNullOrWhiteSpace(toolName) && !ToolNames.Contains(toolName, StringComparer.OrdinalIgnoreCase))
            {
                ToolNames.Add(toolName);
            }
        }

        return this;
    }

    /// <summary>
    /// Adds supporting tools to the agent: tools it carries that don't list it by themselves (see
    /// <see cref="SupportingToolNames"/>).
    /// </summary>
    /// <param name="toolNames">The names of the tools.</param>
    /// <returns>This definition.</returns>
    public AIAgentDefinition AddSupportingTools(params string[] toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        AddTools(toolNames);

        foreach (var toolName in toolNames)
        {
            if (!string.IsNullOrWhiteSpace(toolName) && !SupportingToolNames.Contains(toolName, StringComparer.OrdinalIgnoreCase))
            {
                SupportingToolNames.Add(toolName);
            }
        }

        return this;
    }

    /// <summary>
    /// Returns whether a name may be the technical name of an agent: ASCII letters, digits, <c>-</c> and <c>_</c> only.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><see langword="true"/> when the name is valid.</returns>
    public static bool IsValidName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var character in name)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')
            {
                return false;
            }
        }

        return true;
    }
}
