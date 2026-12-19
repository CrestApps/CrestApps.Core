using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Passes the completion context a tool was offered for to each call of the tool (see
/// <see cref="AIToolOfferedContextExtensions.GetOfferedCompletionContext"/>). The binding lasts for the call only: the
/// arguments get back what they carried before, so arguments handed on to another tool never carry it.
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
    protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var originalContext = arguments.Context;
        var previousBinding = arguments.GetOfferedCompletionContext();

        arguments.SetOfferedCompletionContext(_completionContext);

        try
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken);
        }
        finally
        {
            if (!ReferenceEquals(arguments.Context, originalContext))
            {
                // The binding needed a new dictionary (there was none, or it was read-only): put the original back.
                arguments.Context = originalContext;
            }
            else if (previousBinding is not null)
            {
                arguments.SetOfferedCompletionContext(previousBinding);
            }
            else
            {
                arguments.RemoveOfferedCompletionContext();
            }
        }
    }
}
