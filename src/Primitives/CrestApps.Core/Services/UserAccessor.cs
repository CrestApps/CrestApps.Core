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
public sealed class UserAccessor : IUserAccessor
{
    private static readonly AsyncLocal<UserHolder> _current = new();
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
    public ClaimsPrincipal? User
    {
        get
        {
            if (_scope.Value is { } frame)
            {
                return frame.User;
            }

            return _current.Value?.User ?? _httpContextAccessor.HttpContext?.User;
        }
        set
        {
            if (_scope.Value is { } frame)
            {
                // Inside a scope, the assignment replaces the scope's principal for the rest of the scope only.
                _scope.Value = new ScopeFrame(value, frame.Previous);

                return;
            }

            var holder = _current.Value;

            if (holder is not null)
            {
                // Detach the principal from the holder so that asynchronous flows which already
                // captured it stop observing the previous value.
                holder.User = null;
            }

            if (value is not null)
            {
                _current.Value = new UserHolder
                {
                    User = value,
                };
            }
        }
    }

    /// <inheritdoc />
    public IDisposable BeginScope(ClaimsPrincipal? user)
    {
        // The scope is a frame of its own: the principal a hub or a request assigned is left untouched, so the code that
        // began the scope finds it again once the scope ends.
        var previous = _scope.Value;

        _scope.Value = new ScopeFrame(user ?? new ClaimsPrincipal(new ClaimsIdentity()), previous);

        return new ScopeHandle(previous);
    }

    private sealed class UserHolder
    {
        public ClaimsPrincipal? User { get; set; }
    }

    private sealed record ScopeFrame(ClaimsPrincipal? User, ScopeFrame? Previous);

    private sealed class ScopeHandle : IDisposable
    {
        private readonly ScopeFrame? _previous;
        private int _disposed;

        public ScopeHandle(ScopeFrame? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _scope.Value = _previous;
            }
        }
    }
}
