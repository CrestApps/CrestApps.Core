using CrestApps.Core.AI.Orchestration;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Names the way a tool call reached the application, such as a chat, the MCP server or a voice session, for the
/// <see cref="IAIToolAuditSink"/>.
/// </summary>
public static class AIToolCallPath
{
    /// <summary>
    /// A chat with a profile or a chat interaction. The path of a call nothing else names.
    /// </summary>
    public const string Chat = "chat";

    /// <summary>
    /// A client of the application's MCP server.
    /// </summary>
    public const string Mcp = "mcp";

    /// <summary>
    /// A browser agent through WebMCP.
    /// </summary>
    public const string WebMcp = "webmcp";

    /// <summary>
    /// A client of the application's A2A host.
    /// </summary>
    public const string A2A = "a2a";

    /// <summary>
    /// A realtime voice session.
    /// </summary>
    public const string Voice = "voice";

    /// <summary>
    /// The processing that runs after a chat session closes.
    /// </summary>
    public const string PostSession = "post-session";

    /// <summary>
    /// An agent that another model called as a tool.
    /// </summary>
    public const string Agent = "agent";

    /// <summary>
    /// A run of the AG-UI protocol over HTTP.
    /// </summary>
    public const string AGUI = "ag-ui";

    /// <summary>
    /// The key in <see cref="AIInvocationContext.Items"/> under which a long-lived invocation scope, such as a voice
    /// session's, names its path.
    /// </summary>
    public const string ItemKey = "CrestApps.Core.AI.ToolCallPath";

    private static readonly AsyncLocal<string> _current = new();

    /// <summary>
    /// Gets the path of the call that is running: <see cref="Agent"/> inside an agent, else the path the code that
    /// started the work named with <see cref="Begin"/> or in its invocation scope, else <see cref="Chat"/>.
    /// </summary>
    public static string Current
    {
        get
        {
            var invocation = AIInvocationScope.Current;

            if (invocation?.AgentInvocationDepth > 0)
            {
                return Agent;
            }

            return Entry;
        }
    }

    /// <summary>
    /// Gets the path the request came in by, even inside an agent: the path the code that started the work named with
    /// <see cref="Begin"/> or in its invocation scope, else <see cref="Chat"/>. An audit record keeps it beside
    /// <see cref="Current"/>, so a call an agent made still shows whether an MCP client, an A2A client or a chat user
    /// started it.
    /// </summary>
    public static string Entry
    {
        get
        {
            var invocation = AIInvocationScope.Current;

            if (!string.IsNullOrEmpty(_current.Value))
            {
                return _current.Value;
            }

            if (invocation is not null &&
                invocation.Items.TryGetValue(ItemKey, out var value) &&
                value is string path &&
                !string.IsNullOrEmpty(path))
            {
                return path;
            }

            return Chat;
        }
    }

    /// <summary>
    /// Names the path of the work that runs until the returned scope is disposed.
    /// </summary>
    /// <param name="path">The path, such as <see cref="Mcp"/>.</param>
    /// <returns>The scope; dispose it to restore the path that was named before.</returns>
    public static IDisposable Begin(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var previous = _current.Value;

        _current.Value = path;

        return new PathScope(previous);
    }

    private sealed class PathScope : IDisposable
    {
        private readonly string _previous;

        public PathScope(string previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            _current.Value = _previous;
        }
    }
}
