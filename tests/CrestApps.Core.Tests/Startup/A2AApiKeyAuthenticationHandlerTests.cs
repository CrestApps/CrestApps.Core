using System.Security.Claims;
using System.Text.Encodings.Web;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Tests.Startup;

public sealed class A2AApiKeyAuthenticationHandlerTests
{
    private const string Key = "the-host-key";

    [Fact]
    public async Task AClientWithTheKey_IsAVisitor_WhenTheApplicationMapsNoServiceIdentity()
    {
        var (result, httpContext) = await AuthenticateAsync(provider: null);

        Assert.True(result.Succeeded);

        var caller = AIToolCaller.FromPrincipal(result.Principal);

        // A key shared by every client grants nothing by itself: no check that needs a signed-in person or an
        // authenticated principal passes for it.
        Assert.Equal(AIToolCallerTrust.Visitor, caller.Trust);
        Assert.DoesNotContain(result.Principal.Identities, identity => identity.IsAuthenticated);

        // The host still knows the key was accepted.
        Assert.True(httpContext.Items.ContainsKey(A2AApiKeyAuthenticationDefaults.KeyAcceptedItemKey));
    }

    [Fact]
    public async Task TheHostAuthorizationHandler_LetsInARequestWithTheKey_AndNotOneWithout()
    {
        var (result, httpContext) = await AuthenticateAsync(provider: null);
        var handler = new A2AHostAuthorizationHandler(new StaticMonitor<A2AHostOptions>(new A2AHostOptions
        {
            AuthenticationType = A2AHostAuthenticationType.ApiKey,
            ApiKey = Key,
        }));

        var accepted = new Microsoft.AspNetCore.Authorization.AuthorizationHandlerContext([new A2AHostAuthorizationRequirement()], result.Principal, httpContext);
        await handler.HandleAsync(accepted);

        var withoutKey = new Microsoft.AspNetCore.Authorization.AuthorizationHandlerContext([new A2AHostAuthorizationRequirement()], AIToolCaller.CreateVisitorPrincipal(), new DefaultHttpContext());
        await handler.HandleAsync(withoutKey);

        Assert.True(accepted.HasSucceeded);
        Assert.False(withoutKey.HasSucceeded);
    }

    [Fact]
    public async Task TheServiceIdentityProvider_GivesTheKeyClientItsGrants()
    {
        var provider = new FixedProvider(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Editor")], "custom")));

        var (result, _) = await AuthenticateAsync(provider);

        Assert.True(result.Succeeded);
        Assert.Equal(AIServiceIdentityKind.A2AKey, provider.Kind);
        Assert.Equal(AIToolCallerTrust.Service, AIToolCaller.FromPrincipal(result.Principal).Trust);
        Assert.True(result.Principal.IsInRole("Editor"));
    }

    /// <summary>
    /// Verifies that the key is read only from the Bearer or ApiKey scheme: a header that sends the key without a scheme,
    /// or in another scheme, does not authenticate the request.
    /// </summary>
    /// <param name="authorization">The Authorization header.</param>
    /// <param name="succeeds">Whether the request is authenticated.</param>
    [Theory]
    [InlineData(Key, false)]
    [InlineData("Basic " + Key, false)]
    [InlineData("Token " + Key, false)]
    [InlineData("Bearer " + Key, true)]
    [InlineData("bearer " + Key, true)]
    [InlineData("ApiKey " + Key, true)]
    [InlineData("Bearer wrong-key", false)]
    public async Task TheKey_IsReadOnlyFromTheBearerOrApiKeyScheme(string authorization, bool succeeds)
    {
        var (result, httpContext) = await AuthenticateAsync(provider: null, authorization);

        Assert.Equal(succeeds, result.Succeeded);
        Assert.Equal(succeeds, httpContext.Items.ContainsKey(A2AApiKeyAuthenticationDefaults.KeyAcceptedItemKey));
    }

    private static async Task<(AuthenticateResult Result, HttpContext HttpContext)> AuthenticateAsync(IAIServiceIdentityProvider provider, string authorization = "Bearer " + Key)
    {
        var services = new ServiceCollection();

        if (provider is not null)
        {
            services.AddSingleton(provider);
        }

        var serviceProvider = services.BuildServiceProvider();

        var hostOptions = new A2AHostOptions
        {
            AuthenticationType = A2AHostAuthenticationType.ApiKey,
            ApiKey = Key,
        };

        var handler = new A2AApiKeyAuthenticationHandler(
            new StaticMonitor<A2AApiKeyAuthenticationOptions>(new A2AApiKeyAuthenticationOptions()),
            new StaticMonitor<A2AHostOptions>(hostOptions),
            NullLoggerFactory.Instance,
            UrlEncoder.Default);

        var httpContext = new DefaultHttpContext { RequestServices = serviceProvider };

        httpContext.Request.Headers.Authorization = authorization;

        await handler.InitializeAsync(
            new AuthenticationScheme(A2AApiKeyAuthenticationDefaults.AuthenticationScheme, null, typeof(A2AApiKeyAuthenticationHandler)),
            httpContext);

        return (await handler.AuthenticateAsync(), httpContext);
    }

    private sealed class FixedProvider : IAIServiceIdentityProvider
    {
        private readonly ClaimsPrincipal _principal;

        public FixedProvider(ClaimsPrincipal principal)
        {
            _principal = principal;
        }

        public AIServiceIdentityKind? Kind { get; private set; }

        public ValueTask<ClaimsPrincipal> GetPrincipalAsync(AIServiceIdentityContext context, CancellationToken cancellationToken = default)
        {
            Kind = context.Kind;

            return ValueTask.FromResult(_principal);
        }
    }

    private sealed class StaticMonitor<T> : IOptionsMonitor<T>
    {
        public StaticMonitor(T value)
        {
            CurrentValue = value;
        }

        public T CurrentValue { get; }

        public T Get(string name) => CurrentValue;

        public IDisposable OnChange(Action<T, string> listener) => null;
    }
}
