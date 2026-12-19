using System.Security.Claims;

namespace CrestApps.Core.Security;

/// <summary>
/// Provides access to the <see cref="ClaimsPrincipal"/> that owns the current operation.
/// </summary>
/// <remarks>
/// Services that make security decisions must resolve the caller through this abstraction rather than through
/// <c>IHttpContextAccessor</c>. SignalR dispatches hub methods outside the request pipeline, so
/// <c>IHttpContextAccessor.HttpContext</c> is unreliable during a hub invocation and is frequently <see langword="null"/>.
/// The default implementation returns the principal a hub assigned for the current invocation and falls back to the
/// HTTP request principal when the operation did not originate from a hub.
/// </remarks>
public interface IUserAccessor
{
    /// <summary>
    /// Gets or sets the principal that owns the current operation, or <see langword="null"/> when the operation names
    /// nobody. A <see langword="null"/> principal is not trusted: the AI tool gate treats it as a visitor who is not
    /// signed in, the same as a principal whose identity is not authenticated. Background work that acts as someone
    /// runs in a scope that names them (see <see cref="BeginScope"/>).
    /// </summary>
    ClaimsPrincipal User { get; set; }

    /// <summary>
    /// Makes a principal the owner of the current asynchronous flow until the returned scope is disposed, and then
    /// restores the principal that owned it before. Background work, such as post-session tasks, uses it to run as the
    /// identity it was given, and never as whoever started it, such as a staff member whose request triggered it.
    /// </summary>
    /// <param name="user">
    /// The principal, or <see langword="null"/> for a visitor: a principal that is not authenticated, so the scope does
    /// not fall back to the principal of the current HTTP request.
    /// </param>
    /// <returns>The scope. Dispose it to restore the earlier principal.</returns>
    /// <remarks>
    /// <para>
    /// Begin the scope in the method that runs the work, not inside an <see langword="async"/> helper: the default
    /// <c>UserAccessor</c> keeps the principal in an <see cref="System.Threading.AsyncLocal{T}"/>, and a value set
    /// inside an <see langword="async"/> method is undone when that method returns.
    /// </para>
    /// <para>
    /// The default implementation of this method writes through the <see cref="User"/> setter and puts the earlier
    /// principal back on dispose. That is only as isolated as the setter: an accessor that keeps the principal in a
    /// singleton field or in <c>HttpContext.User</c> shows it to concurrent work for the length of the scope, and work
    /// started inside the scope, such as a <c>Task.Run</c>, may still see it after the scope is disposed. An accessor that
    /// is used for background work overrides this method and keeps the principal per asynchronous flow, as
    /// <c>UserAccessor</c> does.
    /// </para>
    /// </remarks>
    IDisposable BeginScope(ClaimsPrincipal user)
    {
        var previous = User;

        User = user ?? new ClaimsPrincipal(new ClaimsIdentity());

        return new UserAccessorScope(this, previous);
    }
}
