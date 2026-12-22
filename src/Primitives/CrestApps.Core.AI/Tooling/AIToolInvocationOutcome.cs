namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// What a tool invoked through <see cref="AIToolInvocation.InvokeWithOutcomeAsync"/> returned, and whether it reported
/// a failure.
/// </summary>
public sealed class AIToolInvocationOutcome
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolInvocationOutcome"/> class.
    /// </summary>
    /// <param name="result">The result the tool returned.</param>
    /// <param name="failed">Whether the tool reported a failure with <see cref="AIToolInvocation.ReportFailure"/>.</param>
    public AIToolInvocationOutcome(object result, bool failed)
    {
        Result = result;
        Failed = failed;
    }

    /// <summary>
    /// Gets the result the tool returned, unchanged.
    /// </summary>
    public object Result { get; }

    /// <summary>
    /// Gets a value indicating whether the tool reported a failure, such as a refused call or an error it handed back
    /// as its result.
    /// </summary>
    public bool Failed { get; }
}
