using CrestApps.Core;
using CrestApps.Core.AI;
using CrestApps.Core.AI.A2A;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Azure.AISearch;
using CrestApps.Core.AI.AzureAIInference;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Claude;
using CrestApps.Core.AI.Copilot;
using CrestApps.Core.AI.Documents;
using CrestApps.Core.AI.Documents.Endpoints;
using CrestApps.Core.AI.Documents.OpenXml;
using CrestApps.Core.AI.Documents.Pdf;
using CrestApps.Core.AI.Documents.Tooling;
using CrestApps.Core.AI.Documents.Word;
using CrestApps.Core.AI.Elasticsearch;
using CrestApps.Core.AI.FileSources;
using CrestApps.Core.AI.Ftp;
using CrestApps.Core.AI.Markdown;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Knowledge;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.WebMcp;
using CrestApps.Core.AI.WebMcp.Endpoints;
using CrestApps.Core.AI.Cartesia;
using CrestApps.Core.AI.ElevenLabs;
using CrestApps.Core.AI.Ollama;
using CrestApps.Core.AI.OpenAI;
using CrestApps.Core.AI.OpenAI.Azure;
using CrestApps.Core.AI.PostgreSQL;
using CrestApps.Core.AI.Sftp;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.Instances;
using CrestApps.Core.AI.Tooling.Instances.DataSources;
using CrestApps.Core.AI.Tooling.Instances.Documentation;
using CrestApps.Core.AI.WebCrawlers;
using CrestApps.Core.Azure.AISearch;
using CrestApps.Core.Data.YesSql;
using CrestApps.Core.Elasticsearch;
using CrestApps.Core.Mvc.Web.Areas.AIChat.Endpoints;
using CrestApps.Core.Mvc.Web.Areas.AIChat.Hubs;
using CrestApps.Core.Mvc.Web.Areas.ChatInteractions.Handlers;
using CrestApps.Core.Mvc.Web.Areas.ChatInteractions.Hubs;
using CrestApps.Core.Mvc.Web.Services;
using CrestApps.Core.Mvc.Web.Tools;
using CrestApps.Core.PostgreSQL;
using CrestApps.Core.SignalR;
using CrestApps.Core.Startup.Shared.Areas.AIChat.BackgroundServices;
using CrestApps.Core.Startup.Shared.Areas.AIChat.Services;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;

// =============================================================================
// CrestApps AI Framework - MVC Example Application
// =============================================================================
// This sample keeps the normal ASP.NET Core MVC setup small, moves reusable
// sample-host plumbing behind extensions, and leaves the CrestApps feature
// registrations easy to scan in one place.
//
// Sections:
//   1. Shared sample-host defaults
//   2. ASP.NET Core MVC host setup
//   3. CrestApps framework composition
//   4. MCP and custom tools
//   5. Background tasks and pipeline
// =============================================================================
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = SampleHostContentRootResolver.ResolveContentRoot("CrestApps.Core.Mvc.Web.csproj"),
});

// Shared sample-host defaults: HostOptions, NLog, App_Data, App_Data/appsettings.json,
// and the SiteSettingsStore + option bridges that feed the sample admin UI.
var appDataPath = builder.AddSharedSampleHostDefaults();

// OpenTelemetry traces, metrics and logs, exported when OTEL_EXPORTER_OTLP_ENDPOINT is set; the Aspire AppHost
// sets it for every project it runs.
builder.AddSharedSampleOpenTelemetry();

// =============================================================================
// 2. ASP.NET CORE MVC SETUP
// =============================================================================
// This is the regular MVC host setup. Everything after this block is optional
// CrestApps composition or sample-only infrastructure.
// =============================================================================
builder.Services.AddLocalization();
builder.Services.AddControllersWithViews(options =>
    {
        options.Filters.Add(new AuthorizeFilter(new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build()));
    })
    .AddRazorRuntimeCompilation()
    .AddCrestAppsStoreCommitterFilter();

builder.Services.AddHttpContextAccessor();
builder.Services.AddSharedAIChatProtection();

// Server-relay WebRTC transport for realtime voice (primary when available; the client falls back to WebSocket).
builder.Services.AddWebRtcRealtimeTransport();

// =============================================================================
// 3. CRESTAPPS FRAMEWORK COMPOSITION
// =============================================================================
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.Events.OnRedirectToLogin = context =>
    {
        if (IsA2AProtocolRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;

            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);

        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (IsA2AProtocolRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;

            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);

        return Task.CompletedTask;
    };
});

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Admin", policy => policy.RequireRole("Administrator"));

// Tool instances, MCP and A2A connections and agents saved without their own rule are open to the holders of their
// default permission: in this sample, administrators.
builder.Services.Configure<AIToolPermissionOptions>(options => options.DefaultPolicyName = "Admin");

builder.Services
    .AddMvcSampleHostServices(appDataPath)
    .AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddYesSqlStores()
        .AddMarkdown()
        .AddUsageTracking()
        .AddClaudeOrchestrator()
        .AddCopilotOrchestrator()
        .AddChatInteractions(chatInteractions => chatInteractions
            .AddYesSqlStores()
            .ConfigureChatHubOptions<ChatInteractionHub>()
         )
        .AddDocumentProcessing(documentProcessing => documentProcessing
            .AddYesSqlStores()
            .AddOpenXml()
            .AddPdf()
            .AddWord()
            .AddReferenceDownloads()
        )
        .AddAIMemory(memory => memory
            .AddYesSqlStores()
        )
        .AddPersonas(personas => personas
            .AddYesSqlStores()
        )
        .AddA2AClient(a2a => a2a
            .AddYesSqlStores()
        )
        .AddMcpClient(mcp => mcp
            .AddYesSqlStores()
        )
        .AddToolInstances(toolInstances => toolInstances
            .AddHttpApiRequestSource()
            .AddDocumentationSearchSources()
            .AddDataSourceSearchSource()
            .AddKnowledgeObjectSource()
            .AddYesSqlStores()
        )
        .AddMcpServer(mcpServer => mcpServer
            .AddYesSqlStores()
            .AddFtpResources()
            .AddSftpResources()
            .AddKnowledgeResources()
        )
        // Gives the tools selected in the WebMCP settings to AI agents in the browser, and lets the chat call the
        // page tools of the browser tab a message is sent from, for profiles that allow page tools.
        .AddWebMcp(webMcp => webMcp
            .AddPageTools<AIChatHub>()
        )
        .AddSignalR(addStoreCommitterFilter: true)
        .AddA2AHost()
        .AddOpenAI()
        .AddAzureOpenAI()
        .AddOllama()
        .AddElevenLabs()
        .AddCartesia()
        .AddAzureAIInference()
    )
    .AddIndexingServices(indexing => indexing
        .AddYesSqlStores()
        .AddElasticsearch(builder.Configuration.GetSection("CrestApps:Elasticsearch"), elasticsearch => elasticsearch
            .AddAIDocuments()
            .AddAIDataSources()
            .AddAIMemory()
        )
        .AddAzureAISearch(builder.Configuration.GetSection("CrestApps:AzureAISearch"), azureAISearch => azureAISearch
            .AddAIDocuments()
            .AddAIDataSources()
            .AddAIMemory()
        )
        .AddPostgreSQL(builder.Configuration.GetSection("CrestApps:PostgreSQL"), postgreSQL => postgreSQL
            .AddAIDocuments()
            .AddAIDataSources()
            .AddAIMemory()
        )
     )
 );

// AIChatHub needs the same hub options ChatInteractionHub gets above. HubOptions<THub> is per concrete hub
// type, so a hub that is mapped without this call silently runs on SignalR's defaults -- including one parallel
// invocation per client, which starves the trickled ICE candidates a realtime WebRTC session depends on.
builder.Services.ConfigureCrestAppsChatHubOptions<AIChatHub>();

// Opt into the strategy-based web crawlers feature and its YesSql stores. Web crawlers scrape sites
// (starting with sitemap discovery) into any "Web" AI data source.
builder.Services.AddCoreWebCrawlers();

// Continuous intake. Registering a connector grants nothing on its own: the folders the file-system
// connector may read come from CrestApps:AI:FileSources:FileSystem:AllowedRoots in appsettings.json, which
// this sample points at App_Data/file-sources. Each protocol connector ships in its own package, so a host
// that reads only local folders references neither CrestApps.Core.AI.Ftp (FluentFTP) nor
// CrestApps.Core.AI.Sftp (SSH.NET).
builder.Services
    .AddCoreFileSources(builder.Configuration)
    .AddCoreFileSystemConnector()
    .AddCoreFtpIngestionConnector()
    .AddCoreSftpIngestionConnector();

builder.Services.AddCoreWebCrawlerStoresYesSql();
builder.Services.AddCoreFileSourceStoresYesSql();

builder.Services.Configure<A2AHostOptions>(
     builder.Configuration.GetSection(nameof(A2AHostOptions)));

// =============================================================================
// 4. MCP AND CUSTOM TOOLS
// =============================================================================
// The sample exposes the same CrestApps handlers over MCP and adds two simple
// demo tools to show how host-specific tools plug into the framework.
_ = builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new()
    {
        Name = "CrestApps MVC MCP Server",
        Version = "1.0",
    };
}).WithHttpTransport(options =>
{
    // The SDK defaults to the stateless mode, which does not map GET and DELETE /mcp. Keep sessions for
    // clients that use the initialize handshake so they can open the server-to-client stream and end their
    // session; clients on the 2026-07-28 revision or later are still served statelessly. Set
    // CrestApps:AI:McpServer:SessionMode to Stateless when the host runs on several nodes without session affinity.
    options.SessionMode = builder.Configuration.GetValue(
        "CrestApps:AI:McpServer:SessionMode",
        HttpServerSessionMode.StatefulForInitializeClients);
})
.WithCrestAppsHandlers();

builder.Services.AddCoreAITool<CalculatorTool>(CalculatorTool.TheName)
    .WithTitle("Calculator")
    .WithDescription("Performs basic arithmetic: add, subtract, multiply, or divide two numbers.")
    .WithCategory("Utilities")
    .AsRead()
    .AnonymousSafe()
    .Selectable();

builder.Services.AddCoreAITool<SendEmailTool>(SendEmailTool.TheName)
    .WithTitle("Send email")
    .WithDescription("Logs an email request with the supplied recipient, subject, and message.")
    .WithCategory("Communications")
    .AsExternal()
    .RequirePermission(new DenyAnonymousAuthorizationRequirement())
    .Selectable();

builder.Services.AddScoped<IChatInteractionSettingsHandler, AIToolInstanceChatInteractionSettingsHandler>();

// =============================================================================
// 5. BACKGROUND TASKS AND PIPELINE
// =============================================================================
// These hosted services keep sample-only document indexing moving in the background.
// =============================================================================
builder.Services.AddSingleton<SampleAIChatDocumentIndexingQueue>();
builder.Services.AddSingleton<ISampleAIChatDocumentIndexingQueue>(sp => sp.GetRequiredService<SampleAIChatDocumentIndexingQueue>());
builder.Services.AddHostedService<AIChatDocumentIndexingBackgroundService>();

var app = builder.Build();

// Initialize the sample backing store before serving requests.
await app.Services.InitializeYesSqlSchemaAsync();

// Seed the article records shown throughout the sample UI.
await app.Services.SeedArticlesAsync();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error").UseHsts();
}

app.UseHttpsRedirection()
    .UseStaticFiles()
    // UseWebSockets must run before UseRouting so that HTTP/2 WebSocket handshakes (RFC 8441 extended CONNECT)
    // are recognized before endpoint method matching, which would otherwise reject them with 405.
    .UseWebSockets()
    .UseRouting()
    .UseSharedAIChatProtection()
    .UseAuthentication()
    .UseAuthorization();

// Only the MCP endpoint itself: the admin pages that manage MCP connections, prompts and resources also
// start with an /mcp segment, and must keep using the normal sign-in. Routing sends /mcp/ to the endpoint too,
// so trailing slashes are trimmed before comparing.
app.UseWhen(context => string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/mcp", StringComparison.OrdinalIgnoreCase), branch =>
{
    branch.Use(async (context, next) =>
    {
        var settings = context.RequestServices.GetRequiredService<IOptionsMonitor<McpServerOptions>>().CurrentValue;

        if (settings.AuthenticationType == McpServerAuthenticationType.None)
        {
            await next();

            return;
        }

        if (settings.AuthenticationType == McpServerAuthenticationType.ApiKey)
        {
            var authorization = context.Request.Headers.Authorization.ToString();
            var providedKey = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization["Bearer ".Length..] : authorization.StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase) ? authorization["ApiKey ".Length..] : authorization;
            if (!string.IsNullOrEmpty(settings.ApiKey) && string.Equals(providedKey, settings.ApiKey, StringComparison.Ordinal))
            {
                // The key lets the client in; it grants no tools. The client is a visitor unless the application maps
                // the key to a service identity, and it is never a signed-in person.
                context.User = await context.RequestServices.GetKeyClientPrincipalAsync(
                    new AIServiceIdentityContext(AIServiceIdentityKind.McpKey, context.RequestServices),
                    context.RequestAborted);

                await next();

                return;
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;

            return;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            await context.ChallengeAsync();

            return;
        }

        if (settings.RequireAccessPermission && !context.User.IsInRole("Administrator"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;

            return;
        }

        await next();
    });
});

app.MapHub<AIChatHub>("/hubs/ai-chat");
app.MapHub<ChatInteractionHub>("/hubs/chat-interaction");

// AG-UI: any AG-UI client can chat with the AI profiles through the same pipeline as the chat hub (and its
// authorization), as Server-Sent Events.
app.MapAGUIChat<AIChatHub>();
app.MapMcp("mcp").RequireMcpOriginCheck();
app.MapWebMcpTools();
app.MapA2AHost();
app.AddChatApiEndpoints();
app.AddDownloadAIDocumentEndpoint();
app.AddDownloadKnowledgeFigureEndpoint();
app.AddDownloadAIDocumentFigureEndpoint();
app.AddUploadChatInteractionDocumentEndpoint();
app.AddRemoveChatInteractionDocumentEndpoint();
app.AddUploadChatSessionDocumentEndpoint();
app.AddRemoveChatSessionDocumentEndpoint();

app.MapControllerRoute(name: "areas", pattern: "{area:exists}/{controller=Home}/{action=Index}/{id?}");
app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");

await app.RunAsync();

static bool IsA2AProtocolRequest(HttpRequest request)
{
    return request.Path.StartsWithSegments("/a2a");
}
