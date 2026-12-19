using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.Tests.Core.Tooling;

/// <summary>
/// Keeps the completion context a tool is bound to for the length of its call, so arguments handed on to another tool
/// never carry the binding.
/// </summary>
public sealed class OfferedContextAIFunctionTests
{
    [Fact]
    public async Task Invoke_BindsTheContextForTheCall_AndRemovesItAfterwards()
    {
        var offered = new AICompletionContext();
        AICompletionContext seen = null;
        var tool = new OfferedContextAIFunction(CreateTool(arguments => seen = arguments.GetOfferedCompletionContext()), offered);
        var arguments = new AIFunctionArguments { Context = new Dictionary<object, object> { ["other"] = 1 } };

        await tool.InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Same(offered, seen);
        Assert.Null(arguments.GetOfferedCompletionContext());
        Assert.Equal(1, arguments.Context["other"]);
    }

    [Fact]
    public async Task Invoke_ArgumentsThatCarriedABinding_GetItBack()
    {
        var outer = new AICompletionContext();
        var inner = new AICompletionContext();
        var arguments = new AIFunctionArguments();
        arguments.SetOfferedCompletionContext(outer);
        var tool = new OfferedContextAIFunction(CreateTool(_ => { }), inner);

        await tool.InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Same(outer, arguments.GetOfferedCompletionContext());
    }

    [Fact]
    public async Task Invoke_ArgumentsWithoutAContextDictionary_GetNoneBack()
    {
        var arguments = new AIFunctionArguments();
        var tool = new OfferedContextAIFunction(CreateTool(_ => { }), new AICompletionContext());

        await tool.InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Null(arguments.Context);
    }

    [Fact]
    public async Task Invoke_ACallThatThrows_StillRemovesTheBinding()
    {
        var arguments = new AIFunctionArguments { Context = new Dictionary<object, object>() };
        var tool = new OfferedContextAIFunction(CreateTool(_ => throw new InvalidOperationException("failed")), new AICompletionContext());

        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.InvokeAsync(arguments, TestContext.Current.CancellationToken).AsTask());

        Assert.Null(arguments.GetOfferedCompletionContext());
    }

    private static AIFunction CreateTool(Action<AIFunctionArguments> onInvoke)
    {
        return AIFunctionFactory.Create(
            (AIFunctionArguments arguments) =>
            {
                onInvoke(arguments);

                return "ok";
            },
            "bound_tool");
    }
}
