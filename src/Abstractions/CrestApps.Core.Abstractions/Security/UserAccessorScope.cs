using System.Security.Claims;

namespace CrestApps.Core.Security;

/// <summary>
/// Restores the principal that owned an asynchronous flow before a scope of <see cref="IUserAccessor.BeginScope"/>
/// began, for an accessor that does not implement scopes of its own.
/// </summary>
internal sealed class UserAccessorScope : IDisposable
{
    private readonly ClaimsPrincipal _previous;
    private IUserAccessor _accessor;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserAccessorScope"/> class.
    /// </summary>
    /// <param name="accessor">The accessor.</param>
    /// <param name="previous">The principal to restore.</param>
    public UserAccessorScope(IUserAccessor accessor, ClaimsPrincipal previous)
    {
        _accessor = accessor;
        _previous = previous;
    }

    /// <summary>
    /// Restores the earlier principal.
    /// </summary>
    public void Dispose()
    {
        var accessor = Interlocked.Exchange(ref _accessor, null);

        if (accessor is not null)
        {
            accessor.User = _previous;
        }
    }
}
