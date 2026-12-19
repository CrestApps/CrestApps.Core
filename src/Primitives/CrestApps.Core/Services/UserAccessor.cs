using System.Security.Claims;
using CrestApps.Core.Security;
using Microsoft.AspNetCore.Http;

namespace CrestApps.Core.Services;

/// <summary>
/// Default <see cref="IUserAccessor"/> implementation. The assigned principal is tracked with an
/// <see cref="AsyncLocal{T}"/>, following the same pattern as <see cref="HttpContextAccessor"/>, so it flows
/// across asynchronous continuations without depending on the service scope. When no principal has been
/// assigned, the accessor falls back to the principal of the current HTTP request. A scope begun with
/// <see cref="BeginScope"/> wins over both until it is disposed.
/// </summary>
/// <remarks>
/// <para>
/// Assigning <see cref="User"/> sets the principal the flow falls back to outside any scope, even when the assignment is
/// made inside a scope: the scope's principal is never replaced, so code that assigns its caller, such as a hub, cannot
/// raise the rights of work that runs as a service identity or as a visitor. Assigning <see langword="null"/> clears the
/// assigned principal, inside a scope as outside one, so the accessor falls back to the principal of the HTTP request
/// again; begin a scope with <see langword="null"/> to run as a visitor.
/// </para>
/// <para>
/// Scopes may be disposed in any order, and in any flow. Disposing a scope that is not the current one only marks it
/// disposed: the current scope keeps the flow, and when that one is disposed the flow goes back to the nearest enclosing
/// scope that is still open, never to one that was disposed. A scope disposed in another flow (a task the scope's flow
/// started, for example) ends there too: the flow that began it finds the nearest scope still open, or none.
/// </para>
/// </remarks>
public sealed class UserAccessor : IUserAccessor
{
    private static readonly AsyncLocal<UserHolder?> _current = new();
    private static readonly AsyncLocal<ScopeFrame?> _scope = new();

    private readonly IHttpContextAccessor _httpContextAccessor;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserAccessor"/> class.
    /// </summary>
    /// <param name="httpContextAccessor">The HTTP context accessor used when no principal has been assigned.</param>
    public UserAccessor(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Inside a scope, the getter returns the scope's principal, and the setter sets only the principal the flow falls back
    /// to once every scope has ended. <see langword="null"/> clears the assigned principal.
    /// </remarks>
    public ClaimsPrincipal? User
    {
        get
        {
            // A scope disposed in another flow is still this flow's current frame: only one still open counts.
            if (ScopeFrame.FirstOpen(_scope.Value) is { } frame)
            {
                return frame.User;
            }

            return _current.Value?.User ?? _httpContextAccessor.HttpContext?.User;
        }
        set
        {
            var holder = _current.Value;

            if (holder is not null)
            {
                // Detach the principal from the holder so that asynchronous flows which already
                // captured it stop observing the previous value.
                holder.User = null;
            }

            _current.Value = value is null
                ? null
                : new UserHolder
                {
                    User = value,
                };
        }
    }

    /// <inheritdoc />
    public IDisposable BeginScope(ClaimsPrincipal? user)
    {
        // The scope is a frame of its own: the principal a hub or a request assigned is left untouched, so the code that
        // began the scope finds it again once the scope ends.
        var frame = new ScopeFrame(user ?? new ClaimsPrincipal(new ClaimsIdentity()), ScopeFrame.FirstOpen(_scope.Value));

        _scope.Value = frame;

        return new ScopeHandle(frame);
    }

    private sealed class UserHolder
    {
        public ClaimsPrincipal? User { get; set; }
    }

    private sealed class ScopeFrame
    {
        private int _disposed;

        public ScopeFrame(ClaimsPrincipal user, ScopeFrame? previous)
        {
            User = user;
            Previous = previous;
        }

        public ClaimsPrincipal User { get; }

        public ScopeFrame? Previous { get; }

        public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        public bool MarkDisposed() => Interlocked.Exchange(ref _disposed, 1) == 0;

        /// <summary>
        /// Gets the nearest frame, from this one outward, that is still open.
        /// </summary>
        public static ScopeFrame? FirstOpen(ScopeFrame? frame)
        {
            while (frame is not null && frame.IsDisposed)
            {
                frame = frame.Previous;
            }

            return frame;
        }
    }

    private sealed class ScopeHandle : IDisposable
    {
        private readonly ScopeFrame _frame;

        public ScopeHandle(ScopeFrame frame)
        {
            _frame = frame;
        }

        public void Dispose()
        {
            if (!_frame.MarkDisposed())
            {
                return;
            }

            // Only the current scope gives the flow back. A scope disposed while another one, begun inside it, is current
            // is only marked: the current scope keeps the flow, and skips it when it ends. A current scope that was
            // disposed in another flow is skipped too.
            var current = _scope.Value;

            if (current is not null && current.IsDisposed)
            {
                _scope.Value = ScopeFrame.FirstOpen(current);
            }
        }
    }
}
