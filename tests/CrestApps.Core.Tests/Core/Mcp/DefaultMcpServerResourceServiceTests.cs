using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;

namespace CrestApps.Core.Tests.Core.Mcp;

public sealed class DefaultMcpServerResourceServiceTests
{
    [Fact]
    public async Task ListAsync_MergesResourcesInPrecedenceOrderAndRemovesDuplicateUris()
    {
        var catalogResources = new[]
        {
            CreateCatalogResource("catalog", "resource://catalog"),
            CreateCatalogResource("duplicate", "resource://duplicate"),
        };
        var providerResources = new[]
        {
            CreateServerResource("duplicate", "resource://duplicate"),
            CreateServerResource("provider", "resource://provider"),
        };
        var sdkResources = new[]
        {
            CreateServerResource("provider-duplicate", "resource://provider"),
            CreateServerResource("sdk", "resource://sdk"),
        };

        var service = CreateService(catalogResources, providerResources, sdkResources);

        var resources = await service.ListAsync();

        Assert.Equal(
            ["resource://catalog", "resource://duplicate", "resource://provider", "resource://sdk"],
            resources.Select(resource => resource.Uri));
    }

    [Fact]
    public async Task ListTemplatesAsync_ReturnsOnlyTemplateResources()
    {
        var catalogResources = new[]
        {
            CreateCatalogResource("concrete", "resource://items/current"),
            CreateCatalogResource("template", "resource://items/{id}"),
        };
        var service = CreateService(catalogResources, [], []);

        var resources = await service.ListAsync();
        var templates = await service.ListTemplatesAsync();

        var resource = Assert.Single(resources);
        Assert.Equal("resource://items/current", resource.Uri);

        var template = Assert.Single(templates);
        Assert.Equal("resource://items/{id}", template.UriTemplate);
        Assert.Equal("template", template.Name);
    }

    [Fact]
    public async Task NothingIsExposed_UntilTheSettingsExposeIt()
    {
        var service = CreateService(
            [CreateCatalogResource("catalog", "resource://catalog"), CreateCatalogResource("template", "resource://items/{id}")],
            [CreateServerResource("provider", "resource://provider")],
            [],
            McpExposureTestServices.Create(_ => { }));

        Assert.Empty(await service.ListAsync());
        Assert.Empty(await service.ListTemplatesAsync());
    }

    [Fact]
    public async Task TheSettings_ExposeResourcesByNameUriOrId()
    {
        var service = CreateService(
            [CreateCatalogResource("by-name", "resource://one"), CreateCatalogResource("by-uri", "resource://two"), CreateCatalogResource("hidden", "resource://three")],
            [CreateServerResource("provider", "resource://provider")],
            [],
            McpExposureTestServices.Create(options => options.Resources = ["BY-NAME", "resource://two", "provider"], signedIn: true));

        Assert.Equal(["resource://one", "resource://two", "resource://provider"], (await service.ListAsync()).Select(resource => resource.Uri));
    }

    /// <summary>
    /// Verifies that an id in the settings exposes the catalog resource that has it, and no other resource whose name or
    /// URI was set to that id, wherever that one is registered.
    /// </summary>
    [Theory]
    [InlineData("name", "chosen-id", "resource://other")]
    [InlineData("name", "CHOSEN-ID", "resource://other")]
    [InlineData("uri", "other", "resource://chosen-id")]
    [InlineData("code", "chosen-id", "resource://other")]
    public async Task AnIdInTheSettings_ExposesOnlyTheResourceThatHasIt(string kind, string name, string uri)
    {
        var chosenId = kind == "uri" ? "resource://chosen-id" : "chosen-id";
        var chosen = CreateCatalogResource(chosenId, "resource://chosen");
        chosen.Resource.Name = "Handbook";
        var other = CreateCatalogResource("other-id", uri);
        other.Resource.Name = name;

        var service = CreateService(
            kind == "code" ? [chosen] : [other, chosen],
            kind == "code" ? [CreateServerResource(name, uri)] : [],
            [],
            McpExposureTestServices.Create(options => options.Resources = [chosenId], signedIn: true));

        Assert.Equal(["resource://chosen"], (await service.ListAsync()).Select(resource => resource.Uri));

        var refused = await Assert.ThrowsAsync<McpException>(async () =>
            await service.ReadAsync(CreateReadRequest(uri), TestContext.Current.CancellationToken));

        Assert.Equal($"Resource '{uri}' not found.", refused.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACatalogResource_IsListedAndReadOnlyForTheCallersItsRuleLetsIn(bool signedIn)
    {
        var resource = CreateCatalogResource("catalog", "resource://catalog/item");
        resource.Put(new McpCapabilityAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        var services = McpExposureTestServices.Create(signedIn: signedIn);
        var service = CreateService([resource], [], [], services);

        Assert.Equal(signedIn, (await service.ListAsync()).Any(listed => listed.Uri == "resource://catalog/item"));

        if (!signedIn)
        {
            var refused = await Assert.ThrowsAsync<McpException>(async () =>
                await service.ReadAsync(CreateReadRequest("resource://catalog/item"), TestContext.Current.CancellationToken));

            Assert.Equal("Resource 'resource://catalog/item' not found.", refused.Message);
        }
    }

    /// <summary>
    /// Verifies that a resource registered in code (by a provider or the MCP C# SDK), which carries no rule of its own, is
    /// listed only for an authenticated client, a person or a service identity (an API-key client mapped to one), and
    /// that a visitor can't read it by its URI either.
    /// </summary>
    [Theory]
    [InlineData("visitor")]
    [InlineData("user")]
    [InlineData("service")]
    public async Task AResourceRegisteredInCode_IsListedAndReadOnlyForAnAuthenticatedClient(string caller)
    {
        var signedIn = caller != "visitor";
        var service = CreateService(
            [],
            [CreateServerResource("provider", "resource://provider")],
            [CreateServerResource("sdk", "resource://sdk")],
            McpExposureTestServices.Create(McpExposureTestServices.Principal(caller)));

        var listed = (await service.ListAsync()).Select(resource => resource.Uri).ToArray();

        Assert.Equal(signedIn ? ["resource://provider", "resource://sdk"] : [], listed);

        if (!signedIn)
        {
            foreach (var uri in new[] { "resource://provider", "resource://sdk" })
            {
                var refused = await Assert.ThrowsAsync<McpException>(async () =>
                    await service.ReadAsync(CreateReadRequest(uri), TestContext.Current.CancellationToken));

                Assert.Equal($"Resource '{uri}' not found.", refused.Message);
            }
        }
    }

    /// <summary>
    /// Verifies that a URI the list gives to a catalog resource is read from that resource, under its rule, as the list
    /// decides: a resource registered in code with the same URI never stands in for it.
    /// </summary>
    [Fact]
    public async Task AUriTheListGivesToACatalogResource_IsReadFromIt_NeverFromACodeResourceWithTheSameUri()
    {
        var restricted = CreateCatalogResource("duplicate", "resource://duplicate");
        restricted.Put(new McpCapabilityAccessMetadata { Callers = AIToolCallers.Permissions, Permissions = ["ManageEverything"] });

        var service = CreateService([restricted], [CreateServerResource("duplicate", "resource://duplicate")], []);

        Assert.Empty(await service.ListAsync());

        var refused = await Assert.ThrowsAsync<McpException>(async () =>
            await service.ReadAsync(CreateReadRequest("resource://duplicate"), TestContext.Current.CancellationToken));

        Assert.Equal("Resource 'resource://duplicate' not found.", refused.Message);
    }

    /// <summary>
    /// Verifies that a catalog resource owns its URI whatever the URI's host is: a URI whose host is not the resource's
    /// item id is still read from it, under its rule, and never from a resource registered in code with the same URI.
    /// </summary>
    /// <param name="uri">The URI of the catalog resource, read back as is.</param>
    [Theory]
    [InlineData("resource://reports.example.com/q1.csv")]
    [InlineData("resource://reports/{name}")]
    public async Task ACatalogResource_OwnsItsUri_WhateverTheHost(string uri)
    {
        // Arrange
        var restricted = CreateCatalogResource("restricted", uri);
        restricted.Put(new McpCapabilityAccessMetadata { Callers = AIToolCallers.Permissions, Permissions = ["ManageEverything"] });
        var read = uri.Replace("{name}", "q1.csv", StringComparison.Ordinal);
        var service = CreateService([restricted], [CreateServerResource("open", read)], []);

        // Act
        var refused = await Assert.ThrowsAsync<McpException>(async () =>
            await service.ReadAsync(CreateReadRequest(read), TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal($"Resource '{read}' not found.", refused.Message);
    }

    [Theory]
    [InlineData(null, "reports/q1.csv", "/reports/q1.csv")]
    [InlineData("/public/", "reports/q1.csv", "/public/reports/q1.csv")]
    [InlineData("public/data", "", "/public/data")]
    [InlineData("/public", "../secret.txt", null)]
    [InlineData("/public", "reports/../../secret.txt", null)]
    [InlineData("/public/../etc", "passwd", null)]
    [InlineData("/public", ".../secret.txt", null)]
    [InlineData("/public", "reports/. ./secret.txt", null)]
    [InlineData("/public", "reports/ /secret.txt", null)]
    [InlineData("/public", "reports/v1.2/q1.csv", "/public/reports/v1.2/q1.csv")]
    public void ARemoteFileResource_ReadsOnlyUnderItsRootFolder(string root, string requested, string expected)
    {
        var allowed = RemoteFileResourceHandlerBase<object>.TryGetRemotePath(root, requested, out var remotePath);

        Assert.Equal(expected is not null, allowed);
        Assert.Equal(expected, remotePath);
    }

    private static RequestContext<ReadResourceRequestParams> CreateReadRequest(string uri)
    {
        return new RequestContext<ReadResourceRequestParams>(
            new Mock<McpServer>().Object,
            new JsonRpcRequest { Method = "resources/read" },
            new ReadResourceRequestParams { Uri = uri });
    }

    private static DefaultMcpServerResourceService CreateService(
        IReadOnlyCollection<McpResource> catalogResources,
        IReadOnlyList<McpServerResource> providerResources,
        IReadOnlyList<McpServerResource> sdkResources,
        IServiceProvider services = null)
    {
        var catalog = new Mock<ISourceCatalog<McpResource>>();
        catalog
            .Setup(instance => instance.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(catalogResources);

        var provider = new Mock<IMcpResourceProvider>();
        provider
            .Setup(instance => instance.GetResourcesAsync())
            .ReturnsAsync(providerResources);

        // Unless a test says otherwise, the client is signed in: resources registered in code are never offered to a visitor.
        return new DefaultMcpServerResourceService(catalog.Object, [provider.Object], sdkResources, services ?? McpExposureTestServices.Create(signedIn: true));
    }

    private static McpResource CreateCatalogResource(string name, string uri)
    {
        var resource = new McpResource
        {
            ItemId = name,
            Source = "test",
            Resource = new Resource
            {
                Name = name,
                Uri = uri,
            },
        };

        // Unless a test says otherwise, anyone may read the resource, so the tests are about the merge and the settings.
        resource.Put(new McpCapabilityAccessMetadata { Callers = AIToolCallers.Anyone });

        return resource;
    }

    private static McpServerResource CreateServerResource(string name, string uri)
    {
        return McpServerResource.Create(
            (Func<string>)(() => string.Empty),
            new McpServerResourceCreateOptions
            {
                Name = name,
                UriTemplate = uri,
            });
    }
}
