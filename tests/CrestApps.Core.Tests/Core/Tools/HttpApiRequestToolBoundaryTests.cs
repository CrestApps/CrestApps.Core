using System.Net;
using System.Text.Json;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.Instances;
using CrestApps.Core.Builders;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Core.Tools;

/// <summary>
/// The requests of an HTTP API tool carry a stored credential, so they go to the address the administrator configured and
/// below it, and nowhere else: not where a redirect points, and not where a path the model gives climbs to.
/// </summary>
public sealed class HttpApiRequestToolBoundaryTests
{
    /// <summary>
    /// Verifies, against servers on the loopback address, that an API that redirects to another server does not get the
    /// credential of the tool sent there, and that the model is told why the call did not succeed.
    /// </summary>
    [Theory]
    [InlineData(HttpApiRequestAuthenticationType.ApiKey, 302)]
    [InlineData(HttpApiRequestAuthenticationType.ApiKey, 307)]
    [InlineData(HttpApiRequestAuthenticationType.Bearer, 302)]
    public async Task ARedirectToAnotherServer_IsNotFollowed(HttpApiRequestAuthenticationType authenticationType, int statusCode)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var other = await LoopbackServer.StartAsync(context => context.Response.WriteAsync("other", cancellationToken), cancellationToken);
        await using var api = await LoopbackServer.StartAsync(context => RedirectAsync(context, statusCode, $"{other.Address}/taken"), cancellationToken);
        await using var services = CreateServices();

        var result = await InvokeAsync(services, new HttpApiRequestToolSettings
        {
            BaseUrl = $"{api.Address}/orders",
            AuthenticationType = authenticationType,
            ApiKey = "secret-key",
            BearerToken = "secret-token",
            DefaultHeaders = new Dictionary<string, string> { ["Cookie"] = "session=secret" },
        });

        Assert.Empty(other.Requests);
        Assert.Single(api.Requests);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal(statusCode, result.GetProperty("statusCode").GetInt32());
        Assert.Contains("redirect", result.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"{statusCode}", result.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that a redirect on the same server is not followed either: it may lead out of the base URL's path.
    /// </summary>
    [Fact]
    public async Task ARedirectOnTheSameServer_IsNotFollowed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var api = await LoopbackServer.StartAsync(context => RedirectAsync(context, 302, "/admin"), cancellationToken);
        await using var services = CreateServices();

        await InvokeAsync(services, new HttpApiRequestToolSettings { BaseUrl = $"{api.Address}/api/orders" });

        Assert.Equal(["GET /api/orders"], api.Requests.Select(request => request.Request));
    }

    /// <summary>
    /// Verifies that a token endpoint that redirects does not get the client secret of the tool sent on.
    /// </summary>
    [Fact]
    public async Task ATokenEndpointThatRedirects_DoesNotGetTheSecretSentToAnotherServer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var other = await LoopbackServer.StartAsync(context => context.Response.WriteAsync("{\"access_token\":\"token\"}", cancellationToken), cancellationToken);
        await using var tokens = await LoopbackServer.StartAsync(context => RedirectAsync(context, 307, $"{other.Address}/token"), cancellationToken);
        await using var api = await LoopbackServer.StartAsync(context => context.Response.WriteAsync("{}", cancellationToken), cancellationToken);
        await using var services = CreateServices();

        await InvokeAsync(services, new HttpApiRequestToolSettings
        {
            BaseUrl = $"{api.Address}/orders",
            AuthenticationType = HttpApiRequestAuthenticationType.OAuth2,
            TokenEndpoint = $"{tokens.Address}/token",
            ClientId = "client",
            ClientSecret = "secret",
        });

        Assert.Empty(other.Requests);
        Assert.Single(tokens.Requests);
        Assert.False(Assert.Single(api.Requests).Headers.ContainsKey("Authorization"));
    }

    /// <summary>
    /// Verifies that the cookies an API sets on the call of one tool are not sent with the credential of another one: every
    /// tool shares the client's handler.
    /// </summary>
    [Fact]
    public async Task ACookieSetForOneTool_IsNotSentByAnother()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var api = await LoopbackServer.StartAsync(context =>
        {
            context.Response.Headers.SetCookie = "session=first; path=/";

            return context.Response.WriteAsync("{}", cancellationToken);
        }, cancellationToken);
        await using var services = CreateServices();

        foreach (var key in new[] { "first", "second" })
        {
            await InvokeAsync(services, new HttpApiRequestToolSettings
            {
                BaseUrl = $"{api.Address}/orders",
                AuthenticationType = HttpApiRequestAuthenticationType.ApiKey,
                ApiKey = key,
            });
        }

        Assert.Equal(2, api.Requests.Count);
        Assert.All(api.Requests, request => Assert.False(request.Headers.ContainsKey("Cookie")));
    }

    /// <summary>
    /// Verifies that a path the model gives cannot leave the path of the base URL, in any spelling a server may read as
    /// one that climbs.
    /// </summary>
    [Theory]
    [InlineData("https://api.example.com/api/", "../../admin")]
    [InlineData("https://api.example.com/api", "../admin")]
    [InlineData("https://api.example.com/api", "..")]
    [InlineData("https://api.example.com/api", "../api2/orders")]
    [InlineData("https://api.example.com/api", "../API/orders")]
    [InlineData("https://api.example.com/api", "orders/../../admin")]
    [InlineData("https://api.example.com/api", "%2e%2e/admin")]
    [InlineData("https://api.example.com/api", ".%2E/admin")]
    [InlineData("https://api.example.com/api", "..\\admin")]
    [InlineData("https://api.example.com/api", "..%2fadmin")]
    [InlineData("https://api.example.com/api", "..%5cadmin")]
    [InlineData("https://api.example.com/api", "orders/..%2f..%2fadmin")]
    [InlineData("https://api.example.com/api", "%252e%252e%252fadmin")]
    [InlineData("https://api.example.com/api", "..;/admin")]
    [InlineData("https://api.example.com/api", "..%3bv=1/admin")]
    [InlineData("https://api.example.com/api", ";x/..;/admin")]
    [InlineData("https://api.example.com/api", "%3bx/..%3b/admin")]
    [InlineData("https://api.example.com/api", "orders/..;/..;/admin")]
    [InlineData("https://api.example.com/api/orders.json", "../users.json")]
    [InlineData("https://api.example.com/api?format=full", "../../admin")]
    public async Task APathThatLeavesTheBaseUrl_IsRefused(string baseUrl, string path)
    {
        var handler = new RecordingHandler();
        await using var services = CreateServices(handler);

        var result = await InvokeAsync(services, new HttpApiRequestToolSettings { BaseUrl = baseUrl, AllowModelProvidedPath = true }, ("path", path));

        Assert.Empty(handler.Addresses);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Contains("must stay below", result.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that the paths below the base URL go on working, with and without a trailing slash, and that a base URL
    /// that is a complete endpoint works without a path.
    /// </summary>
    [Theory]
    [InlineData("https://api.example.com/api/", "orders/1", "https://api.example.com/api/orders/1")]
    [InlineData("https://api.example.com/api", "/orders/1", "https://api.example.com/api/orders/1")]
    [InlineData("https://api.example.com/api", "orders/../users", "https://api.example.com/api/users")]
    [InlineData("https://api.example.com/api", "files/a..b/v1..2", "https://api.example.com/api/files/a..b/v1..2")]
    [InlineData("https://api.example.com/api", "files/a%2Fb", "https://api.example.com/api/files/a%2Fb")]
    [InlineData("https://api.example.com/api", "discounts/100%25", "https://api.example.com/api/discounts/100%25")]
    [InlineData("https://api.example.com/api", "orders?next=../../x", "https://api.example.com/api/orders?next=../../x")]
    [InlineData("https://api.example.com/api", "orders?id=1&id=2&flag#top", "https://api.example.com/api/orders?id=1&id=2&flag")]
    [InlineData("https://api.example.com/api?format=full", "orders", "https://api.example.com/api/orders?format=full")]
    [InlineData("https://api.example.com/api?format=full", "orders?page=2", "https://api.example.com/api/orders?format=full&page=2")]
    [InlineData("https://api.example.com/api?format=full", "orders&format=brief", "https://api.example.com/api/orders&format=brief?format=full")]
    [InlineData("https://api.example.com/api", ".", "https://api.example.com/api/")]
    [InlineData("https://api.example.com", "orders", "https://api.example.com/orders")]
    [InlineData("https://api.example.com/", "../orders", "https://api.example.com/orders")]
    [InlineData("https://api.example.com/my%20api/v1", "orders", "https://api.example.com/my%20api/v1/orders")]
    [InlineData("https://api.example.com/api/orders.json", null, "https://api.example.com/api/orders.json")]
    [InlineData("https://api.example.com/api/orders.json?format=full", null, "https://api.example.com/api/orders.json?format=full")]
    public async Task APathBelowTheBaseUrl_IsRequested(string baseUrl, string path, string expected)
    {
        var handler = new RecordingHandler();
        await using var services = CreateServices(handler);

        await InvokeAsync(services, new HttpApiRequestToolSettings { BaseUrl = baseUrl, AllowModelProvidedPath = true }, ("path", path));

        Assert.Equal(expected, Assert.Single(handler.Addresses).AbsoluteUri);
    }

    /// <summary>
    /// Verifies that the path template belongs to the configured address: the administrator's own <c>..</c> works, and the
    /// model's path cannot leave the path the template gives.
    /// </summary>
    [Theory]
    [InlineData("../v2/orders", "7", "https://api.example.com/v2/orders/7")]
    [InlineData("orders", "../users", null)]
    public async Task ThePathTemplate_IsPartOfTheConfiguredAddress(string template, string path, string expected)
    {
        var handler = new RecordingHandler();
        await using var services = CreateServices(handler);

        await InvokeAsync(
            services,
            new HttpApiRequestToolSettings { BaseUrl = "https://api.example.com/v1", PathTemplate = template, AllowModelProvidedPath = true },
            ("path", path));

        Assert.Equal(expected is null ? [] : [expected], handler.Addresses.Select(address => address.AbsoluteUri));
    }

    /// <summary>
    /// Verifies that a parameter bound to the path fills its place only: a dot segment would drop the segment before it.
    /// </summary>
    [Theory]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("../7", false)]
    [InlineData("../../admin", false)]
    [InlineData("..\\7", false)]
    [InlineData("7/../8", false)]
    [InlineData("..;v=1", false)]
    [InlineData("%2e%2e", false)]
    [InlineData("7..", true)]
    [InlineData("7/8", true)]
    [InlineData("100% a..b", true)]
    public async Task AParameterInThePathTemplate_CannotBeADotSegment(string value, bool sent)
    {
        var handler = new RecordingHandler();
        await using var services = CreateServices(handler);
        var instance = new AIToolInstance { ItemId = "tool", Source = HttpApiRequestToolConstants.SourceName };
        instance.Put(new AIToolInstanceParametersMetadata
        {
            Parameters =
            [
                new AIToolInstanceParameter
                {
                    Name = "customer",
                    Binding = "Path:customer",
                    Required = true,
                },
            ],
        });

        await InvokeAsync(
            services,
            new HttpApiRequestToolSettings { BaseUrl = "https://api.example.com/v1", PathTemplate = "customers/{customer}/orders" },
            instance,
            ("customer", value));

        Assert.Equal(
            sent ? [$"/v1/customers/{Uri.EscapeDataString(value)}/orders"] : [],
            handler.Addresses.Select(address => address.AbsolutePath));
    }

    /// <summary>
    /// Verifies that a query in the model's path does not get past a query the administrator closed, by binding a
    /// parameter to it or by not allowing the model's own: a second value may be the one the server reads.
    /// </summary>
    [Theory]
    [InlineData(true, "orders?customer=2", null)]
    [InlineData(true, "orders?CUSTOMER=2", null)]
    [InlineData(true, "orders?page=2", null)]
    [InlineData(true, "orders#?customer=2", "https://api.example.com/v1/orders?customer=1")]
    [InlineData(true, "orders?", "https://api.example.com/v1/orders?customer=1")]
    [InlineData(true, "orders", "https://api.example.com/v1/orders?customer=1")]
    [InlineData(false, "orders?customer=2", null)]
    [InlineData(false, "orders", "https://api.example.com/v1/orders")]
    public async Task AQueryInThePath_IsRefusedWhenTheQueryIsClosed(bool bound, string path, string expected)
    {
        var handler = new RecordingHandler();
        await using var services = CreateServices(handler);
        var instance = new AIToolInstance { ItemId = "tool", Source = HttpApiRequestToolConstants.SourceName };

        if (bound)
        {
            instance.Put(new AIToolInstanceParametersMetadata
            {
                Parameters =
                [
                    new AIToolInstanceParameter
                    {
                        Name = "customer",
                        Fill = AIToolParameterFill.Fixed,
                        DefaultValue = "1",
                        Binding = "Query:customer",
                    },
                ],
            });
        }

        var result = await InvokeAsync(
            services,
            new HttpApiRequestToolSettings
            {
                BaseUrl = "https://api.example.com/v1",
                AllowModelProvidedPath = true,
                AllowModelProvidedQuery = bound,
            },
            instance,
            ("path", path));

        Assert.Equal(expected is null ? [] : [expected], handler.Addresses.Select(address => address.AbsoluteUri));
        Assert.Equal(expected is not null, result.GetProperty("success").GetBoolean());
    }

    /// <summary>
    /// Verifies that the model cannot give a second value to a query parameter that the base URL or the path template
    /// sets, in its path or in its query, and that it is told which one.
    /// </summary>
    [Theory]
    [InlineData("https://api.example.com/v1?tenant=1", null, "orders?tenant=2", null)]
    [InlineData("https://api.example.com/v1?tenant=1", null, "orders?page=2&Tenant=2", null)]
    [InlineData("https://api.example.com/v1?tenant=1", null, "orders?%74enant=2", null)]
    [InlineData("https://api.example.com/v1?tenant=1", null, "orders?page=2;tenant=2", null)]
    [InlineData("https://api.example.com/v1?tenant=1", null, null, "tenant")]
    [InlineData("https://api.example.com/v1?tenant=1", null, null, " TENANT")]
    [InlineData("https://api.example.com/v1", "orders?tenant=1", null, "tenant")]
    [InlineData("https://api.example.com/v1", "orders?tenant=1", "7?tenant=2", null)]
    public async Task AQueryParameterOfTheConfiguredAddress_CannotBeGivenAgain(string baseUrl, string template, string path, string queryName)
    {
        var handler = new RecordingHandler();
        await using var services = CreateServices(handler);

        var result = await InvokeAsync(
            services,
            new HttpApiRequestToolSettings
            {
                BaseUrl = baseUrl,
                PathTemplate = template,
                AllowModelProvidedPath = true,
                AllowModelProvidedQuery = true,
            },
            ("path", path),
            ("query", queryName is null ? null : new Dictionary<string, object> { [queryName] = "2" }));

        Assert.Empty(handler.Addresses);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Contains("tenant", result.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies that the model's own query parameters are added to those of the configured address.
    /// </summary>
    [Fact]
    public async Task TheModelsQuery_IsAddedToTheConfiguredOne()
    {
        var handler = new RecordingHandler();
        await using var services = CreateServices(handler);

        await InvokeAsync(
            services,
            new HttpApiRequestToolSettings
            {
                BaseUrl = "https://api.example.com/v1?tenant=1",
                AllowModelProvidedPath = true,
                AllowModelProvidedQuery = true,
            },
            ("path", "orders?page=2"),
            ("query", new Dictionary<string, object> { ["size"] = 10 }));

        Assert.Equal("https://api.example.com/v1/orders?tenant=1&page=2&size=10", Assert.Single(handler.Addresses).AbsoluteUri);
    }

    private static Task RedirectAsync(HttpContext context, int statusCode, string location)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers.Location = location;

        return Task.CompletedTask;
    }

    private static Task<JsonElement> InvokeAsync(IServiceProvider services, HttpApiRequestToolSettings settings, params (string Name, object Value)[] arguments)
    {
        return InvokeAsync(services, settings, null, arguments);
    }

    private static async Task<JsonElement> InvokeAsync(IServiceProvider services, HttpApiRequestToolSettings settings, AIToolInstance instance, params (string Name, object Value)[] arguments)
    {
        var function = new HttpApiRequestToolFunction("orders", "Reads orders.", settings, instance);
        var functionArguments = new AIFunctionArguments { Services = services };

        foreach (var (name, value) in arguments)
        {
            functionArguments[name] = value;
        }

        var result = await function.InvokeAsync(functionArguments, TestContext.Current.CancellationToken);

        return JsonElement.Parse(result.ToString());
    }

    private static ServiceProvider CreateServices(HttpMessageHandler handler = null)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        new CrestAppsAIToolInstancesBuilder(services).AddHttpApiRequestSource();

        if (handler is not null)
        {
            services.AddHttpClient(HttpApiRequestToolConstants.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        }

        return services.BuildServiceProvider();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Addresses { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Addresses.Add(request.RequestUri);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }
}
