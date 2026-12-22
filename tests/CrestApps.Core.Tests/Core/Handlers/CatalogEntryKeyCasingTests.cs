using System.Text.Json.Nodes;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.Handlers;

/// <summary>
/// Pins that a record built from a payload reads a key sent in any casing as the stored record will: the save checks read
/// the in-memory record, and the store reads its dictionaries back ignoring case, so a key the in-memory record could not
/// see would be saved without being checked.
/// </summary>
public sealed class CatalogEntryKeyCasingTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AProfileKeySentInCamelCase_IsReadByTheChecks_WhenTheProfileDoesNotStoreIt()
    {
        // Arrange
        var handler = CreateProfileHandler();
        var profile = new AIProfile();
        var data = new JsonObject
        {
            [nameof(AIProfile.Properties)] = new JsonObject
            {
                ["aiAgentAccessMetadata"] = new JsonObject { ["Callers"] = "Anyone" },
            },
            [nameof(AIProfile.Settings)] = new JsonObject
            {
                ["casingProbeSettings"] = new JsonObject { ["RoleName"] = "Editors" },
            },
        };

        // Act
        await handler.InitializingAsync(new InitializingContext<AIProfile>(profile, data), CancellationToken);

        // Assert
        Assert.True(profile.TryGet<AIAgentAccessMetadata>(out var access));
        Assert.Equal(AIToolCallers.Anyone, access.Callers);
        Assert.Equal("Editors", profile.GetSettings<CasingProbeSettings>().RoleName);
    }

    [Fact]
    public async Task AProfileKeySentInAnotherCasing_ReplacesTheStoredEntry_InsteadOfLivingBesideIt()
    {
        // Arrange
        var handler = CreateProfileHandler();
        var profile = new AIProfile();
        profile.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Permissions, Permissions = ["ManageOrders"] });
        var data = new JsonObject
        {
            [nameof(AIProfile.Properties)] = new JsonObject
            {
                ["aiagentaccessmetadata"] = new JsonObject { ["Callers"] = "Anyone" },
            },
        };

        // Act
        await handler.UpdatingAsync(new UpdatingContext<AIProfile>(profile, data), CancellationToken);

        // Assert
        Assert.Single(profile.Properties.Keys, key => string.Equals(key, nameof(AIAgentAccessMetadata), StringComparison.OrdinalIgnoreCase));
        Assert.True(profile.TryGet<AIAgentAccessMetadata>(out var access));
        Assert.Equal(AIToolCallers.Anyone, access.Callers);
    }

    [Fact]
    public async Task AToolInstanceKeySentInCamelCase_IsReadByTheChecks()
    {
        // Arrange
        var handler = new AIToolInstanceCatalogHandler(
            Mock.Of<IHttpContextAccessor>(),
            TimeProvider.System,
            Options.Create(new AIOptions()),
            new ServiceCollection().BuildServiceProvider(),
            new PassThroughStringLocalizer<AIToolInstanceCatalogHandler>());
        var instance = new AIToolInstance { Source = "probe" };
        var data = new JsonObject
        {
            [nameof(AIToolInstance.Properties)] = new JsonObject
            {
                ["aiAgentAccessMetadata"] = new JsonObject { ["Callers"] = "Anyone" },
            },
        };

        // Act
        await handler.InitializingAsync(new InitializingContext<AIToolInstance>(instance, data), CancellationToken);

        // Assert
        Assert.True(instance.TryGet<AIAgentAccessMetadata>(out var access));
        Assert.Equal(AIToolCallers.Anyone, access.Callers);
    }

    private static AIProfileHandler CreateProfileHandler()
        => new(
            Mock.Of<IHttpContextAccessor>(),
            TimeProvider.System,
            Mock.Of<IAIProfileStore>(),
            Mock.Of<IAIDeploymentStore>(),
            new PassThroughStringLocalizer<AIProfileHandler>());

    private sealed class CasingProbeSettings
    {
        public string RoleName { get; set; }
    }

    private sealed class PassThroughStringLocalizer<T> : IStringLocalizer<T>
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(name, arguments));

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
