using System.Net;
using System.Text;
using CrestApps.Core.AI.A2A;
using CrestApps.Core.AI.A2A.Handlers;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.A2AClient;

/// <summary>
/// Verifies that the agent card of an A2A connection is never read from a cache made for another host, and that the
/// answers of a remote host are read with a size limit.
/// </summary>
public sealed class A2AConnectionCacheTests
{
    [Fact]
    public async Task SavingOrDeletingAConnection_ForgetsItsCachedAgentCard()
    {
        // Arrange
        var cache = new Mock<IA2AAgentCardCacheService>();
        var handler = new A2AConnectionAccessCatalogHandler(new PassThroughLocalizer(), cache.Object);
        var connection = new A2AConnection { ItemId = "agent-1", Endpoint = "https://agents.example.com" };

        // Act
        await handler.UpdatedAsync(new UpdatedContext<A2AConnection>(connection), TestContext.Current.CancellationToken);
        await handler.DeletedAsync(new DeletedContext<A2AConnection>(connection), TestContext.Current.CancellationToken);

        // Assert
        cache.Verify(instance => instance.Invalidate("agent-1"), Times.Exactly(2));
    }

    [Fact]
    public async Task ACardCachedForAnotherHost_IsFetchedAgain()
    {
        // Arrange
        var handler = new CardHandler();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(instance => instance.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = new DefaultA2AAgentCardCacheService(
            new MemoryCache(Options.Create(new MemoryCacheOptions())),
            factory.Object,
            new HttpContextAccessor(),
            NullLogger<DefaultA2AAgentCardCacheService>.Instance);
        var connection = new A2AConnection { ItemId = "agent-1", Endpoint = "https://old.example.com" };

        // Act
        await service.GetAgentCardAsync("agent-1", connection, TestContext.Current.CancellationToken);
        await service.GetAgentCardAsync("agent-1", connection, TestContext.Current.CancellationToken);
        connection.Endpoint = "https://new.example.com";
        await service.GetAgentCardAsync("agent-1", connection, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["old.example.com", "new.example.com"], handler.Hosts);
    }

    [Fact]
    public void TheAnswersOfARemoteHost_AreReadWithASizeLimit()
    {
        // Arrange
        using var services = new ServiceCollection().AddLogging().AddCoreAIA2AClient().BuildServiceProvider();

        // Act
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(A2AConstants.HttpClientName);

        // Assert
        Assert.Equal(A2AConstants.MaxResponseContentBytes, client.MaxResponseContentBufferSize);
    }

    private sealed class PassThroughLocalizer : IStringLocalizer<A2AConnectionAccessCatalogHandler>
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, name);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private sealed class CardHandler : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri.Host);

            var card = $$"""
                {"name":"Agent","description":"An agent.","url":"https://{{request.RequestUri.Host}}/","version":"1.0","protocolVersion":"0.3.0",
                 "capabilities":{},"defaultInputModes":["text"],"defaultOutputModes":["text"],"skills":[]}
                """;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(card, Encoding.UTF8, "application/json"),
            });
        }
    }
}
