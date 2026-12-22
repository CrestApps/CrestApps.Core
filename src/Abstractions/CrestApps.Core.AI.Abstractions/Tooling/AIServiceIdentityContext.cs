namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Describes the work without a person that asks <see cref="IAIServiceIdentityProvider"/> for the identity it runs as.
/// </summary>
public sealed class AIServiceIdentityContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AIServiceIdentityContext"/> class.
    /// </summary>
    /// <param name="kind">The kind of work.</param>
    /// <param name="services">The services of the work.</param>
    public AIServiceIdentityContext(AIServiceIdentityKind kind, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        Kind = kind;
        Services = services;
    }

    /// <summary>
    /// Gets the kind of work.
    /// </summary>
    public AIServiceIdentityKind Kind { get; }

    /// <summary>
    /// Gets or sets the id of the AI profile the work runs for, when there is one.
    /// </summary>
    public string ProfileId { get; init; }

    /// <summary>
    /// Gets or sets the name of the AI profile the work runs for, when there is one.
    /// </summary>
    public string ProfileName { get; init; }

    /// <summary>
    /// Gets or sets the id of the chat session the work runs on, when there is one, such as the conversation that
    /// post-session tasks analyze.
    /// </summary>
    public string SessionId { get; init; }

    /// <summary>
    /// Gets or sets the id of the workflow the work runs in, when there is one.
    /// </summary>
    public string WorkflowId { get; init; }

    /// <summary>
    /// Gets or sets the id of the workflow instance the work runs in, when there is one.
    /// </summary>
    public string WorkflowInstanceId { get; init; }

    /// <summary>
    /// Gets the services of the work.
    /// </summary>
    public IServiceProvider Services { get; }

    /// <summary>
    /// Gets more values a host passes to its provider.
    /// </summary>
    public IDictionary<string, object> Properties { get; } = new Dictionary<string, object>(StringComparer.Ordinal);
}
