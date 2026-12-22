using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.Instances;
using CrestApps.Core.Builders;
using CrestApps.Core.Models;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Tool instances carry who may call them, their kind, their approval and where they are exposed, held to what their
/// source requires.
/// </summary>
public sealed class AIToolInstanceAccessTests
{
    private const string WebsiteSource = "website-test";

    [Theory]
    [InlineData("GET", AIToolKind.External)]
    [InlineData("POST", AIToolKind.External)]
    [InlineData("DELETE", AIToolKind.Destructive)]
    public void AnInstanceWithoutRules_NeedsItsDefaultPermission_AndIsOfItsSourcesMinimumKind(string method, AIToolKind kind)
    {
        var options = CreateOptions();
        var instance = CreateHttpInstance("weather", method);

        var access = options.GetEffectiveAccess(instance);

        Assert.Equal(AIToolCallers.Default, access.Callers);
        Assert.False(access.Rule.IsAnonymousSafe);
        Assert.Equal(AIToolAccessResourceType.ToolInstance, access.Rule.DefaultPermissionResource.Type);
        Assert.Equal("weather", access.Rule.DefaultPermissionResource.Name);
        Assert.Equal(kind, access.Kind);
        Assert.True(access.RequiresApproval);
    }

    [Fact]
    public void AnInstanceOfASourceThatDeclaresNothing_WritesData_AndCannotBeOpenToAnyone()
    {
        var instance = new AIToolInstance { ItemId = "w1", Name = "workflow", Source = "unknown" };
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone });

        var access = CreateOptions().GetEffectiveAccess(instance);

        Assert.Equal(AIToolKind.Write, access.Kind);
        Assert.Equal(AIToolCallers.Default, access.Callers);
        Assert.False(access.Rule.IsAnonymousSafe);
    }

    [Fact]
    public void TheChosenKind_CanRaiseTheSourcesMinimum_ButNeverLowerIt()
    {
        var options = CreateOptions();
        var http = CreateHttpInstance("weather", "DELETE");
        http.Put(new AIToolInstanceAccessMetadata { Kind = AIToolKind.Read });

        var website = CreateWebsiteInstance("docs");
        website.Put(new AIToolInstanceAccessMetadata { Kind = AIToolKind.Write, RequiresApproval = true });

        Assert.Equal(AIToolKind.Destructive, options.GetEffectiveAccess(http).Kind);

        var websiteAccess = options.GetEffectiveAccess(website);

        Assert.Equal(AIToolKind.Write, websiteAccess.Kind);
        Assert.True(websiteAccess.RequiresApproval);
    }

    [Fact]
    public void Anyone_IsHonoredOnlyWhereTheSourceAndTheKindAllowIt()
    {
        var options = CreateOptions();

        var website = CreateWebsiteInstance("docs");
        website.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone });

        var destructiveWebsite = CreateWebsiteInstance("docs2");
        destructiveWebsite.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone, Kind = AIToolKind.Destructive });

        var http = CreateHttpInstance("weather", "GET");
        http.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Anyone });

        Assert.True(options.GetEffectiveAccess(website).Rule.IsAnonymousSafe);
        Assert.False(options.GetEffectiveAccess(destructiveWebsite).Rule.IsAnonymousSafe);
        Assert.False(options.GetEffectiveAccess(http).Rule.IsAnonymousSafe);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("Admin", false, true)]
    public async Task TheDefaultPermission_IsTheHostsPolicy_AndNobodyWithoutOne(string defaultPolicy, bool visitorCalls, bool adminCalls)
    {
        var instance = CreateHttpInstance("weather", "GET");
        var subject = CreateOptions().CreateToolInstanceSubject(instance);

        Assert.Equal(visitorCalls, await CanCallAsync(subject, null, defaultPolicy));
        Assert.Equal(adminCalls, await CanCallAsync(subject, CreateUser("Administrator"), defaultPolicy));
        Assert.False(await CanCallAsync(subject, CreateUser("Editor"), defaultPolicy));
    }

    [Fact]
    public async Task PermissionNames_LetInTheHoldersOfAnyOfThem_AndAnUnknownNameLetsNobodyIn()
    {
        var known = CreateWebsiteInstance("docs");
        known.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Permissions, Permissions = ["Unknown", "Editors"] });

        var unknown = CreateWebsiteInstance("docs2");
        unknown.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Permissions, Permissions = ["Unknown"] });

        var options = CreateOptions();

        Assert.True(await CanCallAsync(options.CreateToolInstanceSubject(known), CreateUser("Editor"), null));
        Assert.False(await CanCallAsync(options.CreateToolInstanceSubject(known), CreateUser("Administrator"), null));
        Assert.False(await CanCallAsync(options.CreateToolInstanceSubject(unknown), CreateUser("Editor"), null));
    }

    [Fact]
    public async Task TheRegistry_GivesInstanceEntriesTheirKindApprovalAndRule()
    {
        var instances = new[] { CreateHttpInstance("weather", "DELETE") };
        using var provider = BuildRegistryProvider(instances);
        var registryProvider = new ToolInstanceRegistryProvider(provider, provider.GetRequiredService<ILogger<ToolInstanceRegistryProvider>>());

        var entries = await registryProvider.GetToolsAsync(new AICompletionContext { ToolInstanceNames = ["weather"] }, TestContext.Current.CancellationToken);

        var entry = Assert.Single(entries);

        Assert.Equal(AIToolKind.Destructive, entry.Kind);
        Assert.True(entry.RequiresApproval);
        Assert.Equal(AIToolKind.Destructive, entry.AccessSubject.Kind);
        Assert.NotNull(entry.AccessSubject.Rule.DefaultPermissionResource);
    }

    [Fact]
    public async Task TheRegistry_GivesAnInstanceThatAlwaysAsksAnApprovalFloor_SoAnAutoApprovingPolicyStillAsks()
    {
        var asking = CreateHttpInstance("weather", "GET");
        asking.Put(new AIToolInstanceAccessMetadata { RequiresApproval = true });

        var byKind = CreateHttpInstance("purge", "DELETE");

        using var provider = BuildRegistryProvider([asking, byKind]);
        var registryProvider = new ToolInstanceRegistryProvider(provider, provider.GetRequiredService<ILogger<ToolInstanceRegistryProvider>>());

        var settings = new AIToolApprovalSettings();

        foreach (var kind in Enum.GetValues<AIToolKind>())
        {
            settings.Kinds[kind.ToString()] = new ToolApprovalRule { Mode = ToolApprovalMode.Never };
        }

        var policy = ToolApprovalPolicy.FromSettings(settings);

        var entries = await registryProvider.GetToolsAsync(new AICompletionContext { ToolInstanceNames = ["weather", "purge"] }, TestContext.Current.CancellationToken);

        var floored = entries.Single(entry => entry.Id == "tool-instance:weather");
        var kindOnly = entries.Single(entry => entry.Id == "tool-instance:purge");

        Assert.True(floored.RequiresApproval);
        Assert.Equal(ToolApprovalMode.EveryCall, floored.ApprovalFloor);
        Assert.False(policy.RunsWithoutAsking(floored));

        // Destructive asks by its kind only, which the policy may lower.
        Assert.True(kindOnly.RequiresApproval);
        Assert.Null(kindOnly.ApprovalFloor);
        Assert.True(policy.RunsWithoutAsking(kindOnly));
    }

    [Theory]
    [InlineData(HttpApiRequestToolConstants.SourceName, AIToolCallers.Anyone, AIToolKind.Unspecified, false)]
    [InlineData(WebsiteSource, AIToolCallers.Anyone, AIToolKind.Unspecified, true)]
    [InlineData(WebsiteSource, AIToolCallers.Anyone, AIToolKind.Security, false)]
    [InlineData(WebsiteSource, AIToolCallers.Permissions, AIToolKind.Unspecified, false)]
    [InlineData(WebsiteSource, AIToolCallers.SignedInUsers, AIToolKind.Unspecified, true)]
    public async Task EverySavePath_IsHeldToTheSourcesRules(string source, AIToolCallers callers, AIToolKind kind, bool valid)
    {
        var instance = source == WebsiteSource ? CreateWebsiteInstance("docs") : CreateHttpInstance("weather", "GET");
        instance.Put(new AIToolInstanceAccessMetadata { Callers = callers, Kind = kind });

        var handler = new AIToolInstanceCatalogHandler(
            Mock.Of<IHttpContextAccessor>(),
            TimeProvider.System,
            Options.Create(CreateOptions()),
            new ServiceCollection().BuildServiceProvider(),
            new PassThroughLocalizer());

        var context = new ValidatingContext<AIToolInstance>(instance);
        await handler.ValidatingAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(valid, context.Result.Succeeded);
    }

    [Fact]
    public async Task AnOfferedInstance_IsCheckedAgainstTheRuleItHasNow_AndDoesNotRunOnceRemoved()
    {
        var instance = CreateHttpInstance("weather", "GET");
        instance.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        var instances = new List<AIToolInstance> { instance };
        using var provider = BuildRegistryProvider(instances);
        var registryProvider = new ToolInstanceRegistryProvider(provider, provider.GetRequiredService<ILogger<ToolInstanceRegistryProvider>>());

        var entry = Assert.Single(await registryProvider.GetToolsAsync(new AICompletionContext { ToolInstanceNames = ["weather"] }, TestContext.Current.CancellationToken));
        var tool = await entry.CreateAsync(provider);
        var current = Assert.IsAssignableFrom<ICurrentAccessSubject>(tool.GetService<ICurrentAccessSubject>());

        Assert.True(await CanCallAsync(await current.GetCurrentSubjectAsync(provider, TestContext.Current.CancellationToken), CreateUser("Editor"), null));

        // An administrator changes the rule, and then removes the tool, while a voice session still offers it.
        var changed = CreateHttpInstance("weather", "GET");
        changed.Put(new AIToolInstanceAccessMetadata { Callers = AIToolCallers.Permissions, Permissions = ["Admin"] });
        instances[0] = changed;

        var subject = await current.GetCurrentSubjectAsync(provider, TestContext.Current.CancellationToken);

        Assert.False(await CanCallAsync(subject, CreateUser("Editor"), null));
        Assert.True(await CanCallAsync(subject, CreateUser("Administrator"), null));

        instances.Clear();

        Assert.Null(await current.GetCurrentSubjectAsync(provider, TestContext.Current.CancellationToken));

        var result = await ((AIFunction)tool).InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Contains("was not run", result.ToString(), StringComparison.Ordinal);
    }

    private static async Task<bool> CanCallAsync(AIToolAccessSubject subject, ClaimsPrincipal user, string defaultPolicy)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(options =>
        {
            options.AddPolicy("Admin", policy => policy.RequireRole("Administrator"));
            options.AddPolicy("Editors", policy => policy.RequireRole("Editor"));
        });
        services.Configure<AIToolPermissionOptions>(options => options.DefaultPolicyName = defaultPolicy);
        services.AddScoped<IAIToolPermissionResolver, DefaultAIToolPermissionResolver>();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var gate = scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>();
        var caller = AIToolCaller.FromPrincipal(user);
        var offered = await gate.CanOfferAsync(subject, caller, TestContext.Current.CancellationToken);
        var decision = await gate.CanCallAsync(subject, caller, new AIFunctionArguments { Services = scope.ServiceProvider }, TestContext.Current.CancellationToken);

        // Offer and call always agree.
        Assert.Equal(offered, decision.IsAllowed);

        return decision.IsAllowed;
    }

    private static AIOptions CreateOptions()
    {
        var services = new ServiceCollection();
        var builder = new CrestAppsAIToolInstancesBuilder(services);

        builder.AddHttpApiRequestSource();
        services.Configure<AIOptions>(options => options.AddToolInstanceSource(WebsiteSource, entry => entry.Access = new AIToolInstanceSourceAccess
        {
            MinimumKind = AIToolKind.Read,
            AllowsAnyone = true,
        }));

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<AIOptions>>().Value;
    }

    private static ServiceProvider BuildRegistryProvider(IReadOnlyCollection<AIToolInstance> instances)
    {
        var catalog = new Mock<INamedCatalog<AIToolInstance>>();
        catalog
            .Setup(c => c.FindByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, CancellationToken _) => instances.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(catalog.Object);
        new CrestAppsAIToolInstancesBuilder(services).AddHttpApiRequestSource();

        return services.BuildServiceProvider();
    }

    private static AIToolInstance CreateHttpInstance(string name, string method)
    {
        var instance = new AIToolInstance
        {
            ItemId = name + "-id",
            Name = name,
            Description = "Calls an API.",
            Source = HttpApiRequestToolConstants.SourceName,
        };

        instance.Put(new HttpApiRequestToolSettings { BaseUrl = "https://api.example.com", HttpMethod = method });

        return instance;
    }

    private static AIToolInstance CreateWebsiteInstance(string name)
    {
        return new AIToolInstance
        {
            ItemId = name + "-id",
            Name = name,
            Description = "Searches the docs.",
            Source = WebsiteSource,
        };
    }

    private static ClaimsPrincipal CreateUser(string role)
    {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, role), new Claim(ClaimTypes.Role, role)], "test"));
    }

    private sealed class PassThroughLocalizer : IStringLocalizer<AIToolInstanceCatalogHandler>
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(name, arguments));

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
