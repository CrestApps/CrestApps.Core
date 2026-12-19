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
/// scope that is still open, never to one that was disposed.
/// </para>
/// <para>
/// A flow gets the principal it falls back to (the assigned one, or the request's) only once it has ended its scopes
/// itself: disposing a scope in a flow ends, for that flow, the scope and every scope begun inside it. A scope that ends
/// in another flow fails closed for the flows that still hold it: a task started inside a scope that outlives it, or a
/// flow whose scope another flow disposed, runs as a visitor, never as the user, until it ends the scope itself. A
/// scope that encloses it and is still open keeps the flow.
/// </para>
/// </remarks>
public sealed class UserAccessor : IUserAccessor
{
    private static readonly AsyncLocal<UserHolder?> _current = new();
    private static readonly AsyncLocal<ScopeState?> _scope = new();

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
            if (_scope.Value is { } state)
            {
                // A scope disposed in another flow is still this flow's current frame: only one still open counts. When
                // every scope this flow holds ended elsewhere, the flow is a visitor: the scopes may have narrowed the
                // user's rights, so falling back to the user would widen them.
                return ScopeFrame.FirstOpen(state.Top)?.User ?? CreateVisitor();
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
        // A scope begun over scopes that ended elsewhere keeps them below it, so this flow is a visitor again, not the
        // user, once the new scope ends.
        var state = _scope.Value;
        var frame = new ScopeFrame(user ?? CreateVisitor(), state?.Top);

        _scope.Value = new ScopeState(frame, state?.EndedHere ?? []);

        return new ScopeHandle(frame);
    }

    private static ClaimsPrincipal CreateVisitor() => new(new ClaimsIdentity());

    /// <summary>
    /// The scopes of one flow: the current frame, and the frames this flow disposed itself.
    /// </summary>
    /// <remarks>
    /// A flow that starts another one hands it its state; each flow then changes only its own copy.
    /// </remarks>
    private sealed class ScopeState
    {
        public ScopeState(ScopeFrame top, ScopeFrame[] endedHere)
        {
            Top = top;
            EndedHere = endedHere;
        }

        public ScopeFrame Top { get; }

        public ScopeFrame[] EndedHere { get; }

        /// <summary>
        /// Ends a frame for this flow, and returns the state the flow has after it.
        /// </summary>
        public ScopeState? End(ScopeFrame frame)
        {
            var chain = new List<ScopeFrame>();

            for (var current = Top; current is not null; current = current.Previous)
            {
                chain.Add(current);
            }

            if (!chain.Contains(frame))
            {
                // Not one of this flow's scopes.
                return this;
            }

            var endedHere = EndedHere.Contains(frame)
                ? EndedHere
                : [.. EndedHere, frame];

            // Ending a scope ends, for this flow, every scope begun inside it: the frames above the outermost one this flow
            // ended are skipped when they are disposed, wherever they were. Below it, a disposed frame was ended by another
            // flow, so it stays this flow's frame and the flow is a visitor, unless a scope still open encloses it.
            var outermostEnded = -1;

            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (endedHere.Contains(chain[i]))
                {
                    outermostEnded = i;

                    break;
                }
            }

            var top = 0;

            while (top < chain.Count && top <= outermostEnded && chain[top].IsDisposed)
            {
                top++;
            }

            if (top == chain.Count)
            {
                // Every scope of this flow ended here: the flow falls back to its assigned principal or the request's.
                return null;
            }

            var remaining = chain.Skip(top).ToArray();

            return new ScopeState(chain[top], [.. endedHere.Where(remaining.Contains)]);
        }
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

        public void MarkDisposed() => Volatile.Write(ref _disposed, 1);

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
            _frame.MarkDisposed();

            // The scope ends for this flow even when another flow disposed it first, so the flow that began it can still
            // end it. Only the current scope gives the flow back: a scope disposed while another one, begun inside it,
            // is current is only marked, and the current scope skips it when it ends.
            if (_scope.Value is { } state && state.End(_frame) is var next && !ReferenceEquals(next, state))
            {
                _scope.Value = next;
            }
        }
    }
}
