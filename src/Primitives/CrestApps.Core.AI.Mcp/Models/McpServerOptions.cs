namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// Configuration options for the MCP server authentication and authorization.
/// </summary>
public sealed class McpServerOptions
{
    /// <summary>
    /// Gets or sets the authentication type to use for the MCP server.
    /// Default is <see cref="McpServerAuthenticationType.OpenId"/>.
    /// </summary>
    public McpServerAuthenticationType AuthenticationType { get; set; } = McpServerAuthenticationType.OpenId;

    /// <summary>
    /// Gets or sets the API key required for authentication when
    /// <see cref="AuthenticationType"/> is set to <see cref="McpServerAuthenticationType.ApiKey"/>.
    /// </summary>
    public string ApiKey { get; set; }

    /// <summary>
    /// Gets or sets whether to require the <c>AccessMcpServer</c> permission.
    /// When set to <c>false</c>, any authenticated user can access the MCP server.
    /// Default is <c>true</c>.
    /// </summary>
    /// <remarks>
    /// This setting only applies when <see cref="AuthenticationType"/> is
    /// <see cref="McpServerAuthenticationType.OpenId"/>.
    /// </remarks>
    public bool RequireAccessPermission { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether every non-hidden tool and configured tool instance is
    /// exposed to MCP clients. When <c>false</c> (the default), the server exposes nothing unless a tool
    /// or tool instance is explicitly listed in <see cref="Tools"/>. When <c>true</c>, all non-hidden tools
    /// and instances are exposed, except the tools registered as destructive or security tools
    /// (<c>AIToolKind.Destructive</c> and <c>AIToolKind.Security</c>): those are exposed only when
    /// <see cref="Tools"/> names them.
    /// </summary>
    public bool ExposeAllTools { get; set; }

    /// <summary>
    /// Gets or sets the allow-list of tool names exposed to MCP clients. Each entry matches a code-registered
    /// tool name or one of its aliases, a tool instance's function name, or a tool instance's technical name.
    /// The server exposes nothing by default, so a tool or instance is only listed and callable when it appears
    /// here. When <see cref="ExposeAllTools"/> is <c>true</c>, the list still decides which destructive and
    /// security tools are exposed.
    /// </summary>
    public IList<string> Tools { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether every agent profile is exposed to MCP clients as a callable
    /// tool, except the agents built into the application (see <see cref="AgentMetadata.IsSystem"/>), which are
    /// exposed only when this is off and <see cref="Agents"/> names them. When <c>false</c> (the default), no
    /// agent is exposed unless it is named there.
    /// </summary>
    /// <remarks>
    /// Agents are gated separately from <see cref="ExposeAllTools"/> on purpose. An agent runs a whole AI
    /// profile — its system message, its tools, its data sources, and the credentials behind them — so
    /// letting the tool switch turn agents on would silently widen an existing deployment's surface the
    /// moment it upgraded.
    /// </remarks>
    public bool ExposeAllAgents { get; set; }

    /// <summary>
    /// Gets or sets the allow-list of agent profile names exposed to MCP clients when
    /// <see cref="ExposeAllAgents"/> is <c>false</c>. Each entry matches the <c>Name</c> of an AI profile of
    /// type agent.
    /// </summary>
    /// <remarks>
    /// This list is a security boundary: an allow-listed agent is runnable by any client that clears the
    /// server's authentication. It governs only what a client may <em>invoke</em> — the tools an agent uses
    /// internally to do its job are its own configuration and are never filtered by
    /// <see cref="Tools"/>, nor made directly callable by being listed here.
    /// </remarks>
    public IList<string> Agents { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether every prompt is exposed. Off by default: a prompt is exposed only when
    /// it is named in <see cref="Prompts"/> or this is on. A prompt stored in the catalog must also let the client in
    /// (its <see cref="McpCapabilityAccessMetadata"/>).
    /// </summary>
    public bool ExposeAllPrompts { get; set; }

    /// <summary>
    /// Gets or sets the names of the prompts exposed when <see cref="ExposeAllPrompts"/> is off.
    /// </summary>
    public IList<string> Prompts { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether every resource and resource template is exposed. Off by default: a
    /// resource is exposed only when its name, URI or catalog id is named in <see cref="Resources"/> or this is on. A
    /// resource stored in the catalog must also let the client in (its <see cref="McpCapabilityAccessMetadata"/>).
    /// </summary>
    public bool ExposeAllResources { get; set; }

    /// <summary>
    /// Gets or sets the names, URIs or catalog ids of the resources exposed when <see cref="ExposeAllResources"/> is off.
    /// An entry that is the id of a catalog resource exposes that resource only.
    /// </summary>
    public IList<string> Resources { get; set; } = [];

    /// <summary>
    /// Gets or sets the origins (such as <c>https://app.example.com</c>) a browser may call the MCP server from. A request
    /// without an <c>Origin</c> header (a client that is not a browser) is let through; a request from the server's own
    /// origin is let through only under a host in <see cref="AllowedHosts"/> or a loopback name; any other origin is
    /// refused. See <see cref="McpOriginCheck"/>.
    /// </summary>
    public IList<string> AllowedOrigins { get; set; } = [];

    /// <summary>
    /// Gets or sets the host names the MCP server answers to, besides loopback names (patterns such as
    /// <c>*.example.com</c> are allowed). Once any host is listed here or in ASP.NET Core host filtering, a request
    /// under another <c>Host</c> is refused, which stops DNS rebinding. A browser calling the server from its own origin
    /// needs its host listed here (or in host filtering) unless it is a loopback name.
    /// </summary>
    public IList<string> AllowedHosts { get; set; } = [];
}
