using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// A fluent builder for configuring an AI tool registration.
/// By default, tools are registered as system tools (not visible in the UI).
/// Call <see cref="Selectable"/> to make the tool visible in the UI for user selection.
/// </summary>
/// <typeparam name="TTool">The tool type implementing <see cref="AITool"/>.</typeparam>
public sealed class AIToolBuilder<TTool>
    where TTool : AITool
{
    private readonly AIToolDefinitionEntry _entry;

    internal AIToolBuilder(AIToolDefinitionEntry entry)
    {
        _entry = entry;
    }

    /// <summary>
    /// Sets the display title for this tool.
    /// </summary>
    /// <param name="title">The title.</param>
    public AIToolBuilder<TTool> WithTitle(string title)
    {
        _entry.Title = title;

        return this;
    }

    /// <summary>
    /// Sets the description for this tool.
    /// </summary>
    /// <param name="description">The description.</param>
    public AIToolBuilder<TTool> WithDescription(string description)
    {
        _entry.Description = description;

        return this;
    }

    /// <summary>
    /// Sets the category for grouping this tool in the UI.
    /// </summary>
    /// <param name="category">The category.</param>
    public AIToolBuilder<TTool> WithCategory(string category)
    {
        _entry.Category = category;

        return this;
    }

    /// <summary>
    /// Sets the purpose tag for this tool. Use well-known constants from <see cref="AIToolPurposes"/>
    /// or define custom purpose strings for domain-specific tool grouping.
    /// </summary>
    /// <param name="purpose">The purpose.</param>
    public AIToolBuilder<TTool> WithPurpose(string purpose)
    {
        _entry.Purpose = purpose;

        return this;
    }

    /// <summary>
    /// Adds a tool dependency that should be included when this tool is selected.
    /// </summary>
    /// <param name="toolName">The registered tool name of the dependency.</param>
    public AIToolBuilder<TTool> WithDependency(string toolName)
    {
        _entry.AddDependency(toolName);

        return this;
    }

    /// <summary>
    /// Adds tool dependencies that should be included when this tool is selected.
    /// </summary>
    /// <param name="toolNames">The registered tool names of the dependencies.</param>
    public AIToolBuilder<TTool> WithDependencies(params string[] toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        foreach (var toolName in toolNames)
        {
            _entry.AddDependency(toolName);
        }

        return this;
    }

    /// <summary>
    /// Removes a previously registered tool dependency.
    /// </summary>
    /// <param name="toolName">The registered tool name of the dependency to remove.</param>
    public AIToolBuilder<TTool> WithoutDependency(string toolName)
    {
        _entry.RemoveDependency(toolName);

        return this;
    }

    /// <summary>
    /// Removes previously registered tool dependencies.
    /// </summary>
    /// <param name="toolNames">The registered tool names of the dependencies to remove.</param>
    public AIToolBuilder<TTool> WithoutDependencies(params string[] toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        foreach (var toolName in toolNames)
        {
            _entry.RemoveDependency(toolName);
        }

        return this;
    }

    /// <summary>
    /// Makes this tool visible in the UI for user selection.
    /// By default, tools are system tools managed by the orchestrator and are not shown in the UI.
    /// </summary>
    public AIToolBuilder<TTool> Selectable()
    {
        _entry.IsSystemTool = false;
        _entry.Hidden = false;

        return this;
    }

    /// <summary>
    /// Registers this tool so it can be referenced by name from a profile (for example by a system
    /// agent) but is hidden from the user-facing tool picker. Unlike a system tool, a hidden tool is
    /// not auto-included by the orchestrator; it is only included when a profile explicitly names it.
    /// </summary>
    public AIToolBuilder<TTool> Hidden()
    {
        _entry.IsSystemTool = false;
        _entry.Hidden = true;

        return this;
    }

    /// <summary>
    /// Asks a person to approve each call of this tool before it runs, when the caller can ask for an approval
    /// (such as an AG-UI chat run). Use it for tools that change or delete data, send messages, or have other
    /// effects that are hard to undo.
    /// </summary>
    /// <remarks>
    /// A tool marked <see cref="AsDestructive"/>, <see cref="AsExternal"/> or <see cref="AsSecurity"/> requires an
    /// approval without this call. Call it for the exceptions: to ask for an approval on a tool of another kind,
    /// or, with <see langword="false"/>, to run a tool of one of those kinds without asking.
    /// </remarks>
    /// <param name="requiresApproval">Whether each call needs an approval.</param>
    public AIToolBuilder<TTool> RequireApproval(bool requiresApproval = true)
    {
        _entry.RequiresApproval = requiresApproval;

        return this;
    }

    /// <summary>
    /// Sets the function that writes the approval summary of a call: one plain sentence, shown on the approval card
    /// above the arguments, that says what the call would do, such as <c>Delete the page "Holiday schedule"</c>. Use it
    /// for a tool whose arguments do not tell a person what they allow, such as one that takes only an id.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The function runs on the server, when a person is about to be asked and only for a call the tool's access rule
    /// allows. It gets the arguments of the call, with the services of the request in
    /// <see cref="AIFunctionArguments.Services"/> and, for a tool with an <see cref="IAIToolAccessPolicy"/>, the record
    /// the policy authorized (see <see cref="AIToolAuthorizedRecordExtensions.GetAuthorizedRecord{TRecord}"/>).
    /// </para>
    /// <para>
    /// Write the sentence from the application's data, not from text the model sent. When the access rule does not look
    /// at the record, the function must check that the caller may see it, as the tool does before it acts on it, and
    /// return <see langword="null"/> when they may not: the person reads what it returns.
    /// </para>
    /// <para>
    /// When the function returns nothing or fails, the card shows the arguments alone. The sentence is text, not HTML
    /// or Markdown, and is cut at <see cref="ToolApprovalRequests.MaxSummaryLength"/> characters. The model never reads
    /// it. It does not make the tool require an approval.
    /// </para>
    /// </remarks>
    /// <param name="writer">The function that writes the sentence.</param>
    public AIToolBuilder<TTool> WithApprovalSummary(Func<AIFunctionArguments, CancellationToken, ValueTask<string>> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        return WithApprovalSummary(WriteAsync);

        async ValueTask<ToolApprovalSummary> WriteAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => await writer(arguments, cancellationToken);
    }

    /// <summary>
    /// Sets the function that writes the approval summary of a call about several records: one plain sentence, such as
    /// <c>Send 3 reminders</c>, and a line for each record, which the approval card lists below it. It runs, and checks,
    /// as the function of the other overload, which writes a sentence alone.
    /// </summary>
    /// <param name="writer">The function that writes the sentence and the lines.</param>
    public AIToolBuilder<TTool> WithApprovalSummary(Func<AIFunctionArguments, CancellationToken, ValueTask<ToolApprovalSummary>> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        _entry.ApprovalSummaryWriter = writer;

        return this;
    }

    /// <summary>
    /// Sets what this tool does to the application's data and to the outside world.
    /// </summary>
    /// <param name="kind">The kind of the tool.</param>
    public AIToolBuilder<TTool> WithKind(AIToolKind kind)
    {
        _entry.Kind = kind;

        return this;
    }

    /// <summary>
    /// Marks this tool as one that returns data and changes nothing.
    /// </summary>
    public AIToolBuilder<TTool> AsRead()
    {
        return WithKind(AIToolKind.Read);
    }

    /// <summary>
    /// Marks this tool as one that creates or changes data that can be changed back.
    /// </summary>
    public AIToolBuilder<TTool> AsWrite()
    {
        return WithKind(AIToolKind.Write);
    }

    /// <summary>
    /// Marks this tool as one that deletes data or does something that cannot be undone. Each call then needs a
    /// person's approval, and a setting that exposes every tool leaves the tool out unless it names it.
    /// </summary>
    public AIToolBuilder<TTool> AsDestructive()
    {
        return WithKind(AIToolKind.Destructive);
    }

    /// <summary>
    /// Marks this tool as one that sends something outside the application, calls a paid service, or moves money.
    /// Each call then needs a person's approval.
    /// </summary>
    public AIToolBuilder<TTool> AsExternal()
    {
        return WithKind(AIToolKind.External);
    }

    /// <summary>
    /// Marks this tool as one that changes who can access what, how people sign in, secrets, or what code or
    /// templates the application runs. Each call then needs a person's approval, and a setting that exposes every
    /// tool leaves the tool out unless it names it.
    /// </summary>
    public AIToolBuilder<TTool> AsSecurity()
    {
        return WithKind(AIToolKind.Security);
    }

    /// <summary>
    /// Declares that anyone may call this tool, signed in or not. Use it for a tool that only reads public data or
    /// acts on the caller's own session. A tool of kind <see cref="AIToolKind.Destructive"/> or
    /// <see cref="AIToolKind.Security"/> cannot be anonymous-safe.
    /// </summary>
    /// <exception cref="InvalidOperationException">The tool already declares who may call it.</exception>
    public AIToolBuilder<TTool> AnonymousSafe()
    {
        return DeclareAccess(AIToolAccessRule.AnonymousSafe);
    }

    /// <summary>
    /// Declares that any signed-in person may call this tool. A visitor who is not signed in and a service identity
    /// (see <see cref="AIServiceIdentity"/>), such as the one post-session tasks run as, may not. Use it for a tool
    /// that acts on the caller's own account, such as their memory or their past conversations.
    /// </summary>
    /// <exception cref="InvalidOperationException">The tool already declares who may call it.</exception>
    public AIToolBuilder<TTool> RequireSignedInUser()
    {
        return DeclareAccess(AIToolAccessRule.SignedInUser);
    }

    /// <summary>
    /// Declares the permission a caller needs to call this tool. The application's authorization service checks it
    /// before the tool is offered and before each call, also for a visitor who is not signed in, so a visitor may call
    /// the tool only where the application grants the permission to visitors. A call nobody makes, such as background
    /// work that runs without a service identity, is checked as a visitor's.
    /// </summary>
    /// <param name="requirement">The requirement the caller must meet.</param>
    /// <exception cref="InvalidOperationException">The tool already declares who may call it.</exception>
    public AIToolBuilder<TTool> RequirePermission(IAuthorizationRequirement requirement)
    {
        return DeclareAccess(AIToolAccessRule.ForPermission(requirement));
    }

    /// <summary>
    /// Declares the policy that decides each call of this tool. Use it when the answer depends on the record or the
    /// arguments, such as "only the caller's own invoice". A visitor who is not signed in is refused before the policy
    /// runs, unless the policy decides for visitors too (see <see cref="IAIToolAccessPolicy.DecidesForVisitors"/>).
    /// Whether the tool is offered at all is decided by <see cref="IAIToolAccessPolicy.CanOfferAsync"/>.
    /// </summary>
    /// <typeparam name="TPolicy">The policy.</typeparam>
    /// <exception cref="InvalidOperationException">The tool already declares who may call it.</exception>
    public AIToolBuilder<TTool> RequirePolicy<TPolicy>()
        where TPolicy : class, IAIToolAccessPolicy
    {
        return DeclareAccess(AIToolAccessRule.ForPolicy<TPolicy>());
    }

    /// <summary>
    /// Adds a name this tool was registered under before. A name stored on a profile, a template or a setting that
    /// matches the alias keeps resolving to this tool, and listings show the tool once, under its current name.
    /// Call it once for each earlier name.
    /// </summary>
    /// <remarks>
    /// An alias must not be the name or an alias of another tool: the tool definitions then fail to build, with a
    /// message that names both tools. Access granted for the earlier name grants access to this tool only when
    /// <paramref name="grantsAccess"/> is <see langword="true"/>.
    /// </remarks>
    /// <param name="alias">The earlier name of the tool.</param>
    /// <param name="grantsAccess">
    /// Whether access granted for the earlier name also grants access to this tool. Pass <see langword="true"/> for
    /// a rename. Leave it <see langword="false"/> when a narrower tool was merged into this one, so its grants do not
    /// reach what this tool can also do.
    /// </param>
    public AIToolBuilder<TTool> WithAlias(string alias, bool grantsAccess = false)
    {
        _entry.AddAlias(alias, grantsAccess);

        return this;
    }

    /// <summary>
    /// Adds names this tool was registered under before, without carrying their access. See <see cref="WithAlias"/>.
    /// </summary>
    /// <param name="aliases">The earlier names of the tool.</param>
    public AIToolBuilder<TTool> WithAliases(params string[] aliases)
    {
        ArgumentNullException.ThrowIfNull(aliases);

        foreach (var alias in aliases)
        {
            _entry.AddAlias(alias);
        }

        return this;
    }

    private AIToolBuilder<TTool> DeclareAccess(AIToolAccessRule rule)
    {
        if (_entry.AccessRule is not null)
        {
            throw new InvalidOperationException(
                $"The AI tool '{_entry.Name}' already declares who may call it. Declare only one of {nameof(AnonymousSafe)}, {nameof(RequireSignedInUser)}, {nameof(RequirePermission)} and {nameof(RequirePolicy)}.");
        }

        _entry.AccessRule = rule;

        return this;
    }
}
