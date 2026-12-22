using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIToolPermissionResolver"/>: a permission name is the name of an ASP.NET Core authorization
/// policy, and the default permission of every record is the policy named in
/// <see cref="AIToolPermissionOptions.DefaultPolicyName"/>. A name with no policy, and a default without one, let nobody in.
/// </summary>
/// <remarks>
/// The default permission does not depend on the record: every tool configured as data that is left on its default rule
/// shares the one policy. When none is configured, such tools are callable by nobody, and the resolver logs a warning the
/// first time it is asked for a default: once for the process (once for each logger, which a host registers as a
/// singleton), not once for each request, though the resolver is scoped. A host that gives each record its own
/// permission, such as one permission per connection, registers its own resolver.
/// </remarks>
public sealed class DefaultAIToolPermissionResolver : IAIToolPermissionResolver
{
    // The loggers that already said that no default permission is configured. The resolver is scoped, so a flag of its
    // own would say it on every request; the logger is a singleton of the host, so this says it once for the process.
    private static readonly ConditionalWeakTable<ILogger, object> _missingDefaultLogged = new();

    private readonly IServiceProvider _services;
    private readonly AIToolPermissionOptions _options;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultAIToolPermissionResolver"/> class.
    /// </summary>
    /// <param name="services">The services the authorization policy provider is read from; without one, no name is known.</param>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger, or <see langword="null"/> to log nothing.</param>
    public DefaultAIToolPermissionResolver(
        IServiceProvider services,
        IOptions<AIToolPermissionOptions> options,
        ILogger<DefaultAIToolPermissionResolver> logger = null)
    {
        _services = services;
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public async ValueTask<AIToolPermissionCheck> ResolveAsync(string permissionName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(permissionName))
        {
            return null;
        }

        var policyProvider = _services.GetService<IAuthorizationPolicyProvider>();

        if (policyProvider is null)
        {
            return null;
        }

        var policy = await policyProvider.GetPolicyAsync(permissionName.Trim());

        return policy is { Requirements.Count: > 0 }
            ? new AIToolPermissionCheck(policy.Requirements)
            : null;
    }

    /// <inheritdoc />
    public ValueTask<AIToolPermissionCheck> ResolveDefaultAsync(AIToolAccessResource resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);

        if (string.IsNullOrWhiteSpace(_options.DefaultPolicyName))
        {
            // Said once, not on every call nor on every request: each tool configured as data and left on its default
            // rule asks.
            if (_logger is not null && _missingDefaultLogged.TryAdd(_logger, null))
            {
                _logger.LogWarning(
                    "The AI tools configured as data that are left on their default access rule (tool instances, MCP and A2A connections, agents, MCP prompts and resources), such as the {ResourceType} '{ResourceName}', cannot be called by anyone, because no default permission is configured. Set {OptionName} in {OptionsName} to the name of an authorization policy, give each record a rule of its own, or register an IAIToolPermissionResolver that decides the default permission.",
                    resource.Type,
                    resource.Name,
                    nameof(AIToolPermissionOptions.DefaultPolicyName),
                    nameof(AIToolPermissionOptions));
            }

            return ValueTask.FromResult<AIToolPermissionCheck>(null);
        }

        return ResolveAsync(_options.DefaultPolicyName, cancellationToken);
    }
}
