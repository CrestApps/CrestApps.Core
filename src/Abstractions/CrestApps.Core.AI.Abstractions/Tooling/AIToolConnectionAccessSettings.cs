namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Who may call the tools of a remote connection (an MCP server or an A2A agent), what they do and whether each call
/// needs an approval. A connection saved without these settings reads as the defaults: the connection's default
/// permission, <see cref="AIToolKind.External"/>, and the approval that kind needs.
/// </summary>
public class AIToolConnectionAccessSettings : AIToolCallerSettings
{
    /// <summary>
    /// Gets or sets what the remote tools do. <see cref="AIToolKind.Unspecified"/> means <see cref="AIToolKind.External"/>:
    /// a remote server is outside the application, so its tools reach the outside world unless an administrator says
    /// otherwise.
    /// </summary>
    public AIToolKind Kind { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether each call needs a person's approval even when the kind does not ask for one.
    /// </summary>
    public bool RequiresApproval { get; set; }

    /// <summary>
    /// Works out who may call a remote tool, its kind and its approval from the connection's settings and, for one tool,
    /// the settings that override them. An override with <see cref="AIToolCallers.Default"/> keeps the connection's
    /// callers, one with <see cref="AIToolKind.Unspecified"/> keeps its kind, and an approval on either applies.
    /// </summary>
    /// <param name="connection">The connection's settings, or <see langword="null"/> for a connection saved without them.</param>
    /// <param name="tool">The settings of one tool, or <see langword="null"/>.</param>
    /// <param name="resource">The connection, as the record its default permission belongs to.</param>
    /// <returns>The rule, the kind and the approval.</returns>
    public static (AIToolAccessRule Rule, AIToolKind Kind, bool RequiresApproval) Resolve(
        AIToolConnectionAccessSettings connection,
        AIToolConnectionAccessSettings tool,
        AIToolAccessResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        connection ??= new AIToolConnectionAccessSettings();

        var callers = tool is not null && tool.Callers != AIToolCallers.Default
            ? tool
            : connection;

        var kind = tool is not null && tool.Kind != AIToolKind.Unspecified && Enum.IsDefined(tool.Kind)
            ? tool.Kind
            : connection.Kind;

        // A kind that is not set, or that no version of the framework defines (such as a value edited by hand in
        // stored data), is treated as a remote tool's default: it reaches outside the application.
        if (kind == AIToolKind.Unspecified || !Enum.IsDefined(kind))
        {
            kind = AIToolKind.External;
        }

        var settings = new AIToolCallerSettings
        {
            // Callers no version of the framework defines need the default permission.
            Callers = Enum.IsDefined(callers.Callers) ? callers.Callers : AIToolCallers.Default,
            Permissions = [.. callers.GetPermissionNames()],
        };

        // A remote tool that destroys data or changes security settings is never open to anyone.
        if (settings.Callers == AIToolCallers.Anyone && kind is AIToolKind.Destructive or AIToolKind.Security)
        {
            settings.Callers = AIToolCallers.Default;
        }

        var requiresApproval = connection.RequiresApproval || tool?.RequiresApproval == true || kind.RequiresApproval();

        return (settings.ToAccessRule(resource), kind, requiresApproval);
    }
}
