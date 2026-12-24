using CrestApps.Core.AI;
using CrestApps.Core.AI.A2A;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CrestApps.Core.Tests.Core.A2AClient;

/// <summary>
/// The HTTP client of A2A connections carries each connection's credentials, so it never takes them to another server.
/// </summary>
public sealed class A2AHttpClientTests
{
    /// <summary>
    /// Verifies, against servers on the loopback address, that a remote agent that redirects to another server does not
    /// get the message and the connection's credential sent there.
    /// </summary>
    [Fact]
    public async Task AnAgentThatRedirects_DoesNotGetTheMessageSentToAnotherServer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var other = await LoopbackServer.StartAsync(context => context.Response.WriteAsync("{}", cancellationToken), cancellationToken);
        await using var agent = await LoopbackServer.StartAsync(context => RedirectAsync(context, $"{other.Address}/a2a"), cancellationToken);
        await using var services = CreateServices($"{agent.Address}/a2a");
        await using var scope = services.CreateAsyncScope();

        var tool = new A2AAgentProxyTool("agent", "Description", $"{agent.Address}/a2a", "connection");
        var result = await tool.InvokeAsync(
            new AIFunctionArguments { Services = scope.ServiceProvider, ["message"] = "Hello." },
            cancellationToken);

        Assert.Empty(other.Requests);
        Assert.Equal("secret", Assert.Single(agent.Requests).Headers["X-Api-Key"]);
        Assert.Equal("An error occurred while communicating with remote agent 'agent'.", result);
    }

    /// <summary>
    /// Verifies that the default handler, which every connection shares, neither follows redirects nor keeps cookies.
    /// </summary>
    [Fact]
    public async Task TheDefaultHandler_NeitherFollowsRedirectsNorKeepsCookies()
    {
        await using var services = CreateServices("https://agent.example.test/a2a");
        var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(A2AConstants.HttpClientName);

        while (handler is DelegatingHandler delegatingHandler)
        {
            handler = delegatingHandler.InnerHandler;
        }

        var socketsHandler = Assert.IsType<SocketsHttpHandler>(handler);

        Assert.False(socketsHandler.AllowAutoRedirect);
        Assert.False(socketsHandler.UseCookies);
    }

    private static Task RedirectAsync(HttpContext context, string location)
    {
        context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
        context.Response.Headers.Location = location;

        return Task.CompletedTask;
    }

    private static ServiceProvider CreateServices(string endpoint)
    {
        var connection = new A2AConnection { ItemId = "connection", Endpoint = endpoint };
        connection.Put(new A2AConnectionMetadata
        {
            AuthenticationType = ClientAuthenticationType.CustomHeaders,
            AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = "secret" },
        });

        var catalog = new Mock<ICatalog<A2AConnection>>();
        catalog.Setup(instance => instance.FindByIdAsync("connection", It.IsAny<CancellationToken>())).ReturnsAsync(connection);

        return new ServiceCollection()
            .AddLogging()
            .AddCoreCredentialReader()
            .AddCoreAIOAuth2TokenService()
            .AddScoped<IConnectionAuthHeaderBuilder, DefaultConnectionAuthHeaderBuilder>()
            .AddCoreAIA2AClient()
            .AddSingleton(catalog.Object)
            .BuildServiceProvider();
    }
}
