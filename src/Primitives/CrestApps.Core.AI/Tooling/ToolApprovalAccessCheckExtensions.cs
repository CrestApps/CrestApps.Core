using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Adds the access check that runs before a person is asked to approve a tool call.
/// </summary>
public static class ToolApprovalAccessCheckExtensions
{
    /// <summary>
    /// Checks each call that waits for a person's approval with <see cref="IAIToolAccessGate.CanCallAsync"/> before the
    /// person is asked: a call the gate would refuse is refused without asking, so nobody approves a call that would then
    /// be refused. The gate still decides the call again when it runs after an approval. Add it right before
    /// <c>UseFunctionInvocation</c>, so it sits on top of the function-invoking client.
    /// </summary>
    /// <param name="builder">The chat client builder.</param>
    /// <returns>The builder.</returns>
    public static ChatClientBuilder UseToolApprovalAccessCheck(this ChatClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Use((innerClient, services) => new ToolApprovalAccessCheckChatClient(innerClient, services));
    }
}
