using System.Security.Claims;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Controls how <see cref="IToolMaterializer"/> materializes tools.
/// </summary>
public sealed class ToolMaterializationOptions
{
    /// <summary>
    /// Gets the default options: the caller cannot ask a person for an approval and no approval policy applies. Which
    /// tools are offered is decided for the caller of the request by <see cref="IAIToolAccessGate"/>, whatever the
    /// options.
    /// </summary>
    public static ToolMaterializationOptions Default { get; } = new();

    /// <summary>
    /// Gets a value that is no longer read. Every entry is offered only when <see cref="IAIToolAccessGate"/> offers it to
    /// the caller of the request, for every kind of request.
    /// </summary>
    [Obsolete("Every request is checked: the materializer offers an entry only when IAIToolAccessGate offers it to the caller. This value is ignored.")]
    public bool EnforceListableAccess { get; init; }

    /// <summary>
    /// Gets a value that is no longer read. The caller of the request comes from <see cref="CrestApps.Core.Security.IUserAccessor"/>,
    /// and a <see langword="null"/> principal is a visitor.
    /// </summary>
    [Obsolete("The caller comes from IUserAccessor; background work sets it with IUserAccessor.BeginScope. This value is ignored.")]
    public ClaimsPrincipal User { get; init; }

    /// <summary>
    /// Gets a value indicating whether the caller can ask a person to approve a tool call. When it is
    /// <see langword="true"/>, the tools whose entry sets <see cref="Models.ToolRegistryEntry.RequiresApproval"/>
    /// are wrapped in <see cref="Microsoft.Extensions.AI.ApprovalRequiredAIFunction"/>, so the function invocation
    /// pauses for an approval instead of running them. When it is <see langword="false"/> (the default), those tools
    /// never run: each is replaced with a function of the same name and schema that does not run the tool and tells
    /// the model that this conversation cannot ask a person for the approval, so the model can tell the user.
    /// </summary>
    public bool SupportsToolApproval { get; init; }

    /// <summary>
    /// Gets the approval policy of the request, or <see langword="null"/> when every call that requires an approval
    /// asks. A tool the policy lets run without asking (see <see cref="ToolApprovalPolicy.RunsWithoutAsking"/>) is
    /// neither wrapped for an approval nor replaced, whether the caller can ask or not: it runs, and each call is
    /// logged and counted. Only the approval is skipped; the access checks are unchanged.
    /// </summary>
    public ToolApprovalPolicy ApprovalPolicy { get; init; }
}
