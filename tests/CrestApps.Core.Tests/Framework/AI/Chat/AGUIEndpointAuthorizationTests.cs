using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Chat.Hubs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.Framework.AI.Chat;

/// <summary>
/// The AG-UI endpoint runs a chat hub without going through the hub's own endpoint, so it must ask for the same
/// authorization as that endpoint does.
/// </summary>
public sealed class AGUIEndpointAuthorizationTests
{
    [Fact]
    public async Task TheEndpoint_AsksForTheAuthorizationOfTheHub_AndNeverTakesOverItsAnonymousAccess()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();

        app.MapAGUIChat<ProtectedHub>("protected");
        app.MapAGUIChat<AnonymousHub>("anonymous");

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToDictionary(endpoint => endpoint.RoutePattern.RawText.Trim('/'));

        Assert.Equal("Staff", Assert.Single(endpoints["protected"].Metadata.GetOrderedMetadata<IAuthorizeData>()).Policy);
        Assert.Null(endpoints["anonymous"].Metadata.GetMetadata<IAllowAnonymous>());
    }

    [Authorize(Policy = "Staff")]
    private sealed class ProtectedHub : AIChatHubCore<IAIChatHubClient>
    {
        public ProtectedHub(IServiceProvider services)
            : base(services, TimeProvider.System, NullLogger.Instance)
        {
        }
    }

    [AllowAnonymous]
    private sealed class AnonymousHub : AIChatHubCore<IAIChatHubClient>
    {
        public AnonymousHub(IServiceProvider services)
            : base(services, TimeProvider.System, NullLogger.Instance)
        {
        }
    }
}
