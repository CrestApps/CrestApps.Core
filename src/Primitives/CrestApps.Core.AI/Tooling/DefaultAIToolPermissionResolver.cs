using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIToolPermissionResolver"/>: a permission name is the name of an ASP.NET Core authorization
/// policy, and the default permission of every record is the policy named in
/// <see cref="AIToolPermissionOptions.DefaultPolicyName"/>. A name with no policy, and a default without one, let nobody in.
/// </summary>
public sealed class DefaultAIToolPermissionResolver : IAIToolPermissionResolver
{
    private readonly IServiceProvider _services;
    private readonly AIToolPermissionOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultAIToolPermissionResolver"/> class.
    /// </summary>
    /// <param name="services">The services the authorization policy provider is read from; without one, no name is known.</param>
    /// <param name="options">The options.</param>
    public DefaultAIToolPermissionResolver(
        IServiceProvider services,
        IOptions<AIToolPermissionOptions> options)
    {
        _services = services;
        _options = options.Value;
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

        return ResolveAsync(_options.DefaultPolicyName, cancellationToken);
    }
}
