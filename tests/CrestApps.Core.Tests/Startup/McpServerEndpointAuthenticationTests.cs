using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;

namespace CrestApps.Core.Tests.Startup;

public sealed class McpServerEndpointAuthenticationTests
{
    private const string Key = "the-mcp-key";

    /// <summary>
    /// Verifies which Authorization headers the API key mode accepts: the key in the Bearer scheme (or the ApiKey
    /// scheme), never a bare key or another key.
    /// </summary>
    /// <param name="authorization">The Authorization header, or <see langword="null"/> for none.</param>
    /// <param name="allowed">Whether the request may go on.</param>
    [Theory]
    [InlineData("Bearer " + Key, true)]
    [InlineData("bearer " + Key, true)]
    [InlineData("ApiKey " + Key, true)]
    [InlineData(Key, false)]
    [InlineData("Bearer wrong-key", false)]
    [InlineData("Bearer " + Key + "x", false)]
    [InlineData("Basic " + Key, false)]
    [InlineData(null, false)]
    public async Task TheApiKey_IsAcceptedOnlyInAnAuthorizationScheme(string authorization, bool allowed)
    {
        using var services = CreateServices();
        var context = CreateContext(services, authorization);

        var result = await McpServerEndpointAuthentication.AuthenticateAsync(context);

        Assert.Equal(allowed, result);
        Assert.Equal(allowed ? 200 : 401, context.Response.StatusCode);
    }

    /// <summary>
    /// Verifies that the authentication runs on every endpoint <c>MapMcp</c> maps, the legacy SSE endpoints included,
    /// not only on a path a middleware compares.
    /// </summary>
    [Fact]
    public async Task EveryMcpEndpoint_RefusesARequestWithoutTheKey()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.Configure<McpServerOptions>(options =>
        {
            options.AuthenticationType = McpServerAuthenticationType.ApiKey;
            options.ApiKey = Key;
        });
#pragma warning disable MCP9004 // The legacy endpoints are mapped only to check that they are covered too.
        builder.Services.AddMcpServer().WithHttpTransport(options =>
        {
            options.SessionMode = HttpServerSessionMode.Stateful;
            options.EnableLegacySse = true;
        });
#pragma warning restore MCP9004

        await using var app = builder.Build();

        app.MapMcp("mcp").RequireMcpServerAuthentication();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToList();

        Assert.Contains(endpoints, endpoint => endpoint.RoutePattern.RawText.EndsWith("sse", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(endpoints, endpoint => endpoint.RoutePattern.RawText.EndsWith("message", StringComparison.OrdinalIgnoreCase));

        foreach (var endpoint in endpoints)
        {
            using var scope = app.Services.CreateScope();
            using var aborted = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = aborted.Token };
            context.Request.Method = HttpMethods.Post;
            context.Request.Headers.Authorization = Key;
            context.SetEndpoint(endpoint);

            await endpoint.RequestDelegate(context);

            Assert.Equal(401, context.Response.StatusCode);
        }
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.Configure<McpServerOptions>(options =>
        {
            options.AuthenticationType = McpServerAuthenticationType.ApiKey;
            options.ApiKey = Key;
        });

        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services, string authorization)
    {
        var context = new DefaultHttpContext { RequestServices = services };

        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }

        return context;
    }
}
