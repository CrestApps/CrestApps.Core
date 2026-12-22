using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIToolAccessGate"/>. Offer mode and call mode go through one decision, which reads the
/// tool's rule: a tool without a rule is refused, an anonymous-safe tool is allowed, a tool for signed-in users needs a
/// signed-in person, the application's authorization service decides about a permission, and a policy decides about
/// its tool. Offer decisions are cached for the lifetime of the instance, which is registered per DI scope (a request,
/// but also a Blazor circuit, a realtime voice session or a background worker's scope).
/// </summary>
/// <remarks>
/// <para>
/// A host derives from this class to change how a permission is checked (<see cref="AuthorizePermissionAsync"/>, which
/// decides every permission check: a rule's requirement and the permissions a rule names as data alike) or how a policy
/// is asked (<see cref="OfferPolicyAsync"/> and <see cref="AuthorizePolicyAsync"/>), and keeps the rest.
/// </para>
/// <para>
/// An offer decision is remembered by tool, caller and rule for the rest of the scope, so whether a tool is offered may
/// depend only on those: a policy's <see cref="IAIToolAccessPolicy.CanOfferAsync"/> must not read conversation state,
/// and a permission revoked during a long scope stays offered until the scope ends. Every call is checked again, so
/// such a tool is still refused when it is called. A check that throws is not remembered: the tool is left out of that
/// offer only.
/// </para>
/// </remarks>
public class DefaultAIToolAccessGate : IAIToolAccessGate
{
    private static readonly AsyncLocal<bool> _insideCallAuthorizer = new();

    /// <summary>
    /// The most offer decisions kept. A scope that lives long, such as a Blazor circuit or a realtime voice session, would
    /// otherwise keep one for every tool, caller and rule it ever saw; past this many the decisions are dropped and made
    /// again.
    /// </summary>
    internal const int MaxRememberedOffers = 2048;

    private readonly Dictionary<OfferKey, bool> _offers = [];
    private readonly IServiceProvider _services;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultAIToolAccessGate"/> class.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="logger">The logger.</param>
    public DefaultAIToolAccessGate(
        IServiceProvider services,
        ILogger<DefaultAIToolAccessGate> logger)
    {
        _services = services;
        _logger = logger;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tool);

        caller ??= AIToolCaller.Visitor;

        if (tool.Rule is null)
        {
            return false;
        }

        if (tool.Rule.IsAnonymousSafe)
        {
            return true;
        }

        var key = OfferKey.Create(tool, caller);

        lock (_offers)
        {
            if (_offers.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        bool offered;

        try
        {
            var decision = await DecideAsync(tool, caller, null, _services, cancellationToken);

            offered = decision.IsAllowed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A check that fails leaves the tool out: it would refuse every call too. It is not remembered, so an error
            // that passes does not hide the tool for the rest of a long scope.
            _logger.LogError(ex, "The AI tool '{ToolName}' is not offered because whether the caller may use it could not be checked.", tool.Name);

            _services?.GetService<AIToolOfferNotes>()?.NoteFailure(tool);

            return false;
        }

        lock (_offers)
        {
            if (_offers.Count >= MaxRememberedOffers)
            {
                _offers.Clear();
            }

            _offers[key] = offered;
        }

        return offered;
    }

    /// <inheritdoc />
    public async ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(arguments);

        caller ??= AIToolCaller.Visitor;

        if (tool.Rule is null)
        {
            return AIToolAccessDecision.Refuse();
        }

        if (tool.Rule.IsAnonymousSafe)
        {
            return AIToolAccessDecision.Allow();
        }

        // The services that belong to the call are the ones that came with it.
        var services = arguments.Services
            ?? throw new InvalidOperationException($"The call of the AI tool '{tool.Name}' carries no services. Set '{nameof(AIFunctionArguments)}.{nameof(AIFunctionArguments.Services)}'.");

        var decision = await DecideAsync(tool, caller, arguments, services, cancellationToken)
            ?? throw new InvalidOperationException($"The access check of the AI tool '{tool.Name}' gave no decision.");

        // The obsolete call authorizer was written for tool calls: getting an MCP prompt or reading a resource, which the
        // gate checks as a call, is not one, so it is not asked about those.
        if (!decision.IsAllowed ||
            (!tool.Rule.IsPermission && tool.Rule.PolicyType is null) ||
            tool.Type is AIToolAccessSubjectType.McpPrompt or AIToolAccessSubjectType.McpResource)
        {
            return decision;
        }

        // A host that still registers its own call authorizer meant to decide calls: it is asked too, and both must
        // allow the call. The default authorizer hands each call to the gate, so it is not asked.
#pragma warning disable CS0618 // IAIToolCallAuthorizer is obsolete; a host's own is still honored.
        var authorizer = services.GetService<IAIToolCallAuthorizer>();

        // An authorizer that decorates the default one, or asks the gate itself, would call back into this method: inside
        // an authorizer's call the gate's own decision stands, so the authorizer is asked once, not forever.
        if (authorizer is null or DefaultAIToolCallAuthorizer || _insideCallAuthorizer.Value)
        {
            return decision;
        }

        AIToolAccessDecision hostDecision;

        _insideCallAuthorizer.Value = true;

        try
        {
            hostDecision = await authorizer.AuthorizeAsync(new AIToolAccessContext(tool, caller, arguments, services), cancellationToken);
        }
        finally
        {
            _insideCallAuthorizer.Value = false;
        }
#pragma warning restore CS0618

        return hostDecision?.IsAllowed == true
            ? decision
            : hostDecision ?? AIToolAccessDecision.Refuse();
    }

    /// <summary>
    /// Checks a permission for a caller: every permission check of the gate comes here, a rule's
    /// <see cref="AIToolAccessRule.Requirement"/> (with no resource) and each check a rule's permission names or default
    /// permission resolve to (see <see cref="AuthorizeConfiguredPermissionAsync"/>). The default asks the application's
    /// authorization service, for a visitor too: an application can grant a permission to callers who are not signed in.
    /// </summary>
    /// <param name="caller">The caller.</param>
    /// <param name="resource">The resource the permission is checked on, or <see langword="null"/>.</param>
    /// <param name="requirements">The requirements of the permission, all of which must be met.</param>
    /// <param name="services">The services of the request or of the call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the caller has the permission.</returns>
    protected virtual async ValueTask<bool> AuthorizePermissionAsync(
        AIToolCaller caller,
        object resource,
        IEnumerable<IAuthorizationRequirement> requirements,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(services);

        var authorizationService = services.GetRequiredService<IAuthorizationService>();
        var result = await authorizationService.AuthorizeAsync(caller.Principal, resource, requirements);

        return result.Succeeded;
    }

    /// <summary>
    /// Asks a policy whether its tool may be offered.
    /// </summary>
    /// <param name="policy">The policy.</param>
    /// <param name="context">The tool and the caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the tool may be offered.</returns>
    protected virtual ValueTask<bool> OfferPolicyAsync(IAIToolAccessPolicy policy, AIToolOfferContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);

        return policy.CanOfferAsync(context, cancellationToken);
    }

    /// <summary>
    /// Asks a policy whether one call of its tool may run.
    /// </summary>
    /// <param name="policy">The policy.</param>
    /// <param name="context">The call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decision.</returns>
    protected virtual ValueTask<AIToolAccessDecision> AuthorizePolicyAsync(IAIToolAccessPolicy policy, AIToolAccessContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);

        return policy.AuthorizeAsync(context, cancellationToken);
    }

    /// <summary>
    /// The one decision behind both modes. Without arguments it answers whether the tool may be offered; with them,
    /// whether the call may run.
    /// </summary>
    private async ValueTask<AIToolAccessDecision> DecideAsync(
        AIToolAccessSubject tool,
        AIToolCaller caller,
        AIFunctionArguments arguments,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var rule = tool.Rule;

        if (rule is null)
        {
            return AIToolAccessDecision.Refuse();
        }

        if (rule.IsAnonymousSafe)
        {
            return AIToolAccessDecision.Allow();
        }

        // A service identity is not a person, and a visitor is not signed in.
        if (rule.RequiresSignedInUser)
        {
            return caller.Trust == AIToolCallerTrust.User
                ? AIToolAccessDecision.Allow()
                : AIToolAccessDecision.Refuse();
        }

        if (rule.PolicyType is not null)
        {
            var policy = (IAIToolAccessPolicy)ActivatorUtilities.GetServiceOrCreateInstance(services, rule.PolicyType);

            // A policy that forgets to look at the caller must not open its tool to visitors, unless it says it decides
            // for them.
            if (caller.IsVisitor && !policy.DecidesForVisitors)
            {
                return AIToolAccessDecision.Refuse();
            }

            if (arguments is null)
            {
                return await OfferPolicyAsync(policy, new AIToolOfferContext(tool, caller, services), cancellationToken)
                    ? AIToolAccessDecision.Allow()
                    : AIToolAccessDecision.Refuse();
            }

            // A service identity is never let call what it is not offered: a policy that declares nothing offers its
            // tool to people only, and its call check, written for people, must not open it to a service.
            if (caller.Trust == AIToolCallerTrust.Service &&
                !await OfferPolicyAsync(policy, new AIToolOfferContext(tool, caller, services), cancellationToken))
            {
                return AIToolAccessDecision.Refuse();
            }

            return await AuthorizePolicyAsync(policy, new AIToolAccessContext(tool, caller, arguments, services), cancellationToken);
        }

        // A permission may be granted to visitors (an application can give its anonymous callers one, such as viewing
        // content), but a tool that destroys data or changes security settings is never opened to them by a permission:
        // only a rule marked safe for anonymous callers or a policy that decides for visitors can.
        if (caller.IsVisitor &&
            tool.Kind is AIToolKind.Destructive or AIToolKind.Security &&
            (rule.Requirement is not null || rule.PermissionNames is not null || rule.DefaultPermissionResource is not null))
        {
            return AIToolAccessDecision.Refuse();
        }

        if (rule.Requirement is not null)
        {
            return await AuthorizePermissionAsync(caller, resource: null, [rule.Requirement], services, cancellationToken)
                ? AIToolAccessDecision.Allow()
                : AIToolAccessDecision.Refuse();
        }

        if (rule.PermissionNames is not null || rule.DefaultPermissionResource is not null)
        {
            return await AuthorizeConfiguredPermissionAsync(caller, rule, services, cancellationToken)
                ? AIToolAccessDecision.Allow()
                : AIToolAccessDecision.Refuse();
        }

        return AIToolAccessDecision.Refuse();
    }

    /// <summary>
    /// Checks the permission of a tool configured as data: any of its permission names, or its record's default
    /// permission, as <see cref="IAIToolPermissionResolver"/> resolves them, each resolved check decided by
    /// <see cref="AuthorizePermissionAsync"/>. A name or a default the resolver does not know lets nobody in, and so does
    /// a host without a resolver.
    /// </summary>
    /// <param name="caller">The caller.</param>
    /// <param name="rule">The rule, with <see cref="AIToolAccessRule.PermissionNames"/> or <see cref="AIToolAccessRule.DefaultPermissionResource"/>.</param>
    /// <param name="services">The services of the request or of the call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the caller holds one of the permissions.</returns>
    protected virtual async ValueTask<bool> AuthorizeConfiguredPermissionAsync(
        AIToolCaller caller,
        AIToolAccessRule rule,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(services);

        var resolver = services.GetService<IAIToolPermissionResolver>();

        if (resolver is null)
        {
            return false;
        }

        var checks = new List<AIToolPermissionCheck>();

        if (rule.PermissionNames is not null)
        {
            foreach (var name in rule.PermissionNames)
            {
                var check = await resolver.ResolveAsync(name, cancellationToken);

                if (check is null)
                {
                    _logger.LogWarning("The permission '{PermissionName}' an AI tool names is not known to the application, so it lets nobody call the tool.", name);

                    continue;
                }

                checks.Add(check);
            }
        }
        else
        {
            var check = await resolver.ResolveDefaultAsync(rule.DefaultPermissionResource, cancellationToken);

            if (check is not null)
            {
                checks.Add(check);
            }
        }

        if (checks.Count == 0)
        {
            return false;
        }

        foreach (var check in checks)
        {
            if (await AuthorizePermissionAsync(caller, check.Resource, check.Requirements, services, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// What an offer decision depends on. The rule of a connection's tool, a tool instance or an agent is built anew each
    /// time, so a rule is compared by what it asks for, not as an object.
    /// </summary>
    private readonly record struct OfferKey(
        string Tool,
        AIToolKind Kind,
        ClaimsPrincipal Principal,
        bool RequiresSignedInUser,
        IAuthorizationRequirement Requirement,
        Type PolicyType,
        string PermissionNames,
        (AIToolAccessResourceType Type, string Id, string Name)? DefaultPermission)
    {
        public static OfferKey Create(AIToolAccessSubject tool, AIToolCaller caller)
        {
            var rule = tool.Rule;

            return new OfferKey(
                tool.Key,
                tool.Kind,
                caller.Principal,
                rule.RequiresSignedInUser,
                rule.Requirement,
                rule.PolicyType,
                rule.PermissionNames is null ? null : string.Join('\u001f', rule.PermissionNames),
                rule.DefaultPermissionResource is { } resource ? (resource.Type, resource.Id, resource.Name) : null);
        }
    }
}
