using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Passes the completion context a tool was offered for to each call of the tool (see
/// <see cref="AIToolOfferedContextExtensions.GetOfferedCompletionContext"/>).
/// </summary>
internal sealed class OfferedContextAIFunction : DelegatingAIFunction
{
    private readonly AICompletionContext _completionContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="OfferedContextAIFunction"/> class.
    /// </summary>
    /// <param name="innerFunction">The tool.</param>
    /// <param name="completionContext">The completion context the tool is offered for.</param>
    public OfferedContextAIFunction(AIFunction innerFunction, AICompletionContext completionContext)
        : base(innerFunction)
    {
        _completionContext = completionContext;
    }

    /// <inheritdoc />
    protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        arguments.SetOfferedCompletionContext(_completionContext);

        return base.InvokeCoreAsync(arguments, cancellationToken);
    }
}
