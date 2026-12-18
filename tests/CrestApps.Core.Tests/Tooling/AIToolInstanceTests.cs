using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.Instances;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

public sealed class AIToolInstanceTests
{
    [Fact]
    public void GetFunctionName_UsesTheInstanceName()
    {
        var instance = new AIToolInstance
        {
            ItemId = "abc123",
            Source = "http-api-request",
            Name = "get_weather",
        };

        var name = instance.GetFunctionName();

        Assert.Equal("tool_instance_get_weather", name);
    }

    [Fact]
    public void GetFunctionName_IsPrefixedSoItCannotCollideWithCodeRegisteredTools()
    {
        var instance = new AIToolInstance
        {
            ItemId = "abc123",
            Source = "http-api-request",
            Name = "get-weather",
        };

        var name = instance.GetFunctionName();

        Assert.StartsWith(AIToolInstanceExtensions.FunctionNamePrefix, name);
        Assert.NotEqual("get-weather", name);
    }

    [Fact]
    public void GetFunctionName_SanitizesDisallowedCharacters()
    {
        var instance = new AIToolInstance
        {
            ItemId = "abc123",
            Source = "http-api-request",
            Name = "weird name!",
        };

        var name = instance.GetFunctionName();

        Assert.DoesNotContain(' ', name);
        Assert.DoesNotContain('!', name);
        Assert.StartsWith("tool_instance_weird_name_", name);
    }

    [Fact]
    public void GetFunctionName_ProducesDistinctNamesWhenSanitizationWouldCollide()
    {
        var first = new AIToolInstance { ItemId = "one", Source = "http-api-request", Name = "weather.api" };
        var second = new AIToolInstance { ItemId = "two", Source = "http-api-request", Name = "weather_api" };

        var firstName = first.GetFunctionName();
        var secondName = second.GetFunctionName();

        Assert.NotEqual(firstName, secondName);
        Assert.DoesNotContain('.', firstName);
        Assert.True(firstName.Length <= 64);
        Assert.True(secondName.Length <= 64);
    }

    [Fact]
    public void Clone_CreatesIndependentPropertiesCopy()
    {
        var original = new AIToolInstance { ItemId = "i", Source = "s", Name = "n", Description = "d" };
        original.Put(new HttpApiRequestToolSettings { BaseUrl = "https://api.example.com" });

        var clone = original.Clone();
        clone.Put(new HttpApiRequestTokenState { AccessToken = "tok" });

        Assert.False(original.TryGet<HttpApiRequestTokenState>(out _));
        Assert.True(clone.TryGet<HttpApiRequestTokenState>(out _));
    }

    [Fact]
    public void GetFunctionName_FallsBackToItemIdWhenNameMissing()
    {
        var instance = new AIToolInstance
        {
            ItemId = "abc123",
            Source = "http-api-request",
        };

        var name = instance.GetFunctionName();

        Assert.Equal("tool_instance_abc123", name);
    }

    [Fact]
    public void GetFunctionName_ProducesDistinctNamesForDistinctInstances()
    {
        var first = new AIToolInstance { ItemId = "one", Source = "http-api-request", Name = "weather_a" };
        var second = new AIToolInstance { ItemId = "two", Source = "http-api-request", Name = "weather_b" };

        Assert.NotEqual(first.GetFunctionName(), second.GetFunctionName());
    }

    [Fact]
    public void GetFunctionName_TruncatesToSixtyFourCharacters()
    {
        var instance = new AIToolInstance
        {
            ItemId = "abc123",
            Source = "source",
            Name = new string('a', 100),
        };

        var name = instance.GetFunctionName();

        Assert.True(name.Length <= 64);
    }

    [Fact]
    public void AddAIToolInstanceSource_RegistersKeyedSourceWithMetadata()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAIToolInstanceSource<HttpApiRequestToolInstanceSource>(HttpApiRequestToolConstants.SourceName, options =>
        {
            options.DisplayName = new LocalizedString(HttpApiRequestToolConstants.SourceName, "HTTP API Request");
            options.Description = new LocalizedString(HttpApiRequestToolConstants.SourceName, "Calls an external HTTP API.");
            options.Category = new LocalizedString("Integrations", "Integrations");
        });

        using var provider = services.BuildServiceProvider();

        var source = provider.GetKeyedService<IAIToolInstanceSource>(HttpApiRequestToolConstants.SourceName);

        Assert.NotNull(source);
        Assert.IsType<HttpApiRequestToolInstanceSource>(source);

        var options = provider.GetRequiredService<IOptions<AIOptions>>().Value;

        Assert.True(options.ToolInstanceSources.TryGetValue(HttpApiRequestToolConstants.SourceName, out var entry));
        Assert.Equal("Integrations", entry.Category.Value);
        Assert.Equal("HTTP API Request", entry.DisplayName.Value);
    }

    [Fact]
    public async Task GetToolsAsync_SurfacesDistinctInstancesOfSameSource()
    {
        var instances = new List<AIToolInstance>
        {
            CreateWeatherInstance("weather-a", "weather_a", "Gets weather from provider A."),
            CreateWeatherInstance("weather-b", "weather_b", "Gets weather from provider B."),
        };

        var provider = BuildProvider(instances);
        var registryProvider = new ToolInstanceRegistryProvider(
            provider,
            provider.GetRequiredService<ILogger<ToolInstanceRegistryProvider>>());

        var context = new AICompletionContext
        {
            ToolInstanceNames = ["weather_a", "weather_b"],
        };

        var entries = await registryProvider.GetToolsAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(2, entries.Count);
        Assert.Equal(2, entries.Select(e => e.Name).Distinct().Count());
        Assert.Equal(2, entries.Select(e => e.Description).Distinct().Count());
        Assert.Contains(entries, e => e.Description == "Gets weather from provider A.");
        Assert.Contains(entries, e => e.Description == "Gets weather from provider B.");

        foreach (var entry in entries)
        {
            var tool = await entry.CreateAsync(provider);
            var function = Assert.IsAssignableFrom<AIFunction>(tool);
            Assert.Equal(entry.Name, function.Name);
            Assert.Equal(entry.Description, function.Description);
        }
    }

    [Fact]
    public async Task GetToolsAsync_ReturnsEmptyWhenNoInstanceNames()
    {
        var provider = BuildProvider([]);
        var registryProvider = new ToolInstanceRegistryProvider(
            provider,
            provider.GetRequiredService<ILogger<ToolInstanceRegistryProvider>>());

        var entries = await registryProvider.GetToolsAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Empty(entries);
    }

    [Fact]
    public async Task GetToolsAsync_SkipsInstancesWithUnknownSource()
    {
        var instances = new List<AIToolInstance>
        {
            new()
            {
                ItemId = "orphan",
                Source = "not-registered",
                Name = "orphan",
                Description = "References a missing source.",
            },
        };

        var provider = BuildProvider(instances);
        var registryProvider = new ToolInstanceRegistryProvider(
            provider,
            provider.GetRequiredService<ILogger<ToolInstanceRegistryProvider>>());

        var context = new AICompletionContext
        {
            ToolInstanceNames = ["orphan"],
        };

        var entries = await registryProvider.GetToolsAsync(context, TestContext.Current.CancellationToken);

        Assert.Empty(entries);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_BuildsRequestFromSettingsAndModelArguments()
    {
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK, "{\"ok\":true}");
        var provider = BuildHttpProvider(handler);

        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com/v1",
            HttpMethod = "POST",
            AuthenticationType = HttpApiRequestAuthenticationType.Bearer,
            BearerToken = "secret-token",
            DefaultHeaders = new Dictionary<string, string> { ["Accept"] = "application/json" },
            AllowModelProvidedPath = true,
            AllowModelProvidedQuery = true,
            AllowModelProvidedBody = true,
        };

        var function = new HttpApiRequestToolFunction("weather", "Gets the weather.", settings);

        var arguments = new AIFunctionArguments
        {
            ["path"] = "forecast",
            ["query"] = new Dictionary<string, object> { ["city"] = "Seattle" },
            ["body"] = new Dictionary<string, object> { ["days"] = "3" },
            Services = provider,
        };

        var result = await function.InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Post, handler.LastRequest.Method);
        Assert.Equal("https://api.example.com/v1/forecast?city=Seattle", handler.LastRequest.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        Assert.Equal("secret-token", handler.LastRequest.Headers.Authorization.Parameter);
        Assert.Contains(handler.LastRequest.Headers, h => h.Key == "Accept");
        Assert.Equal("{\"days\":\"3\"}", handler.LastRequestBody);

        using var document = JsonDocument.Parse(result!.ToString()!);
        Assert.True(document.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(200, document.RootElement.GetProperty("statusCode").GetInt32());
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OmitsPathWhenModelProvidedPathDisabled()
    {
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK, "{}");
        var provider = BuildHttpProvider(handler);

        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com/fixed",
            HttpMethod = "GET",
            AuthenticationType = HttpApiRequestAuthenticationType.None,
            AllowModelProvidedPath = false,
            AllowModelProvidedQuery = false,
            AllowModelProvidedBody = false,
        };

        var function = new HttpApiRequestToolFunction("fixed", "Fixed endpoint.", settings);

        var arguments = new AIFunctionArguments
        {
            ["path"] = "should-be-ignored",
            Services = provider,
        };

        await function.InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal("https://api.example.com/fixed", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_KeepsModelProvidedPathOnConfiguredHost()
    {
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK, "{}");
        var provider = BuildHttpProvider(handler);

        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com/v1",
            HttpMethod = "GET",
            AuthenticationType = HttpApiRequestAuthenticationType.None,
            AllowModelProvidedPath = true,
        };

        var function = new HttpApiRequestToolFunction("weather", "Gets the weather.", settings);

        var arguments = new AIFunctionArguments
        {
            ["path"] = "https://evil.example.net/steal",
            Services = provider,
        };

        await function.InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.NotNull(handler.LastRequest);
        Assert.Equal("api.example.com", handler.LastRequest!.RequestUri!.Host);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_AcquiresCachesAndReusesToken()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok1\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time);

        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com",
            HttpMethod = "GET",
            AuthenticationType = HttpApiRequestAuthenticationType.OAuth2,
            TokenEndpoint = tokenEndpoint,
            ClientId = "client",
            ClientSecret = "secret",
            Scope = "api.read",
            AllowModelProvidedPath = false,
            AllowModelProvidedQuery = false,
            AllowModelProvidedBody = false,
        };

        var instance = new AIToolInstance
        {
            ItemId = "oauth-1",
            Source = HttpApiRequestToolConstants.SourceName,
            Name = "oauth_tool",
        };
        instance.Put(settings);

        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.TokenRequestCount);
        Assert.Single(handler.ApiRequests);
        Assert.Equal("Bearer", handler.ApiRequests[0].Headers.Authorization!.Scheme);
        Assert.Equal("tok1", handler.ApiRequests[0].Headers.Authorization.Parameter);
        Assert.Contains("grant_type=client_credentials", handler.TokenRequestBodies[0]);
        Assert.True(instance.TryGet<HttpApiRequestTokenState>(out var cachedState));
        Assert.Equal("tok1", cachedState.AccessToken);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.TokenRequestCount);
        Assert.Equal(2, handler.ApiRequests.Count);
        Assert.Equal("tok1", handler.ApiRequests[1].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_ProtectsCachedTokenWhenDataProtectionAvailable()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok-secret\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time, withDataProtection: true);

        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com",
            HttpMethod = "GET",
            AuthenticationType = HttpApiRequestAuthenticationType.OAuth2,
            TokenEndpoint = tokenEndpoint,
            ClientId = "client",
            ClientSecret = "secret",
            AllowModelProvidedPath = false,
            AllowModelProvidedQuery = false,
            AllowModelProvidedBody = false,
        };

        var instance = new AIToolInstance
        {
            ItemId = "oauth-dp",
            Source = HttpApiRequestToolConstants.SourceName,
            Name = "oauth_dp",
        };
        instance.Put(settings);

        var function = new HttpApiRequestToolFunction("oauth_dp", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.True(instance.TryGet<HttpApiRequestTokenState>(out var state));
        Assert.NotEqual("tok-secret", state.AccessToken);

        var unprotected = provider
            .GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(HttpApiRequestToolConstants.DataProtectionPurpose)
            .Unprotect(state.AccessToken);

        Assert.Equal("tok-secret", unprotected);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_UsesRefreshTokenWhenAccessTokenExpired()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok2\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time);

        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com",
            HttpMethod = "GET",
            AuthenticationType = HttpApiRequestAuthenticationType.OAuth2,
            TokenEndpoint = tokenEndpoint,
            ClientId = "client",
            ClientSecret = "secret",
            AllowModelProvidedPath = false,
            AllowModelProvidedQuery = false,
            AllowModelProvidedBody = false,
        };

        var instance = new AIToolInstance
        {
            ItemId = "oauth-2",
            Source = HttpApiRequestToolConstants.SourceName,
            Name = "oauth_tool",
        };
        instance.Put(settings);
        instance.Put(new HttpApiRequestTokenState
        {
            AccessToken = "old-token",
            RefreshToken = "refresh-1",
            TokenType = "Bearer",
            ExpiresAtUtc = time.GetUtcNow().AddMinutes(-5),
            BaseUrl = settings.BaseUrl,
            TokenEndpoint = tokenEndpoint,
        });

        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.TokenRequestCount);
        Assert.Contains("grant_type=refresh_token", handler.TokenRequestBodies[0]);
        Assert.Contains("refresh_token=refresh-1", handler.TokenRequestBodies[0]);
        Assert.Equal("tok2", handler.ApiRequests[0].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_UsesPasswordGrantWhenUsernameConfigured()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok3\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time);

        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com",
            HttpMethod = "GET",
            AuthenticationType = HttpApiRequestAuthenticationType.OAuth2,
            TokenEndpoint = tokenEndpoint,
            ClientId = "client",
            ClientSecret = "secret",
            Username = "resource-owner",
            Password = "owner-secret",
            AllowModelProvidedPath = false,
            AllowModelProvidedQuery = false,
            AllowModelProvidedBody = false,
        };

        var instance = new AIToolInstance
        {
            ItemId = "oauth-3",
            Source = HttpApiRequestToolConstants.SourceName,
            Name = "oauth_tool",
        };
        instance.Put(settings);

        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.TokenRequestCount);
        Assert.Contains("grant_type=password", handler.TokenRequestBodies[0]);
        Assert.Contains("username=resource-owner", handler.TokenRequestBodies[0]);
        Assert.Contains("password=owner-secret", handler.TokenRequestBodies[0]);
        Assert.Equal("tok3", handler.ApiRequests[0].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_RecordsTheAddressesTheTokenWasIssuedFor()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok1\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time);
        var settings = CreateOAuthSettings("https://api.example.com", tokenEndpoint);
        var instance = CreateOAuthInstance("oauth-addr", settings);

        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.True(instance.TryGet<HttpApiRequestTokenState>(out var state));
        Assert.Equal("https://api.example.com", state.BaseUrl);
        Assert.Equal(tokenEndpoint, state.TokenEndpoint);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_IgnoresCachedTokenIssuedForAnotherBaseUrl()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"new-token\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time);
        var settings = CreateOAuthSettings("https://other-api.example.net", tokenEndpoint);
        var instance = CreateOAuthInstance("oauth-moved", settings);
        instance.Put(new HttpApiRequestTokenState
        {
            AccessToken = "old-host-token",
            RefreshToken = "old-refresh",
            ExpiresAtUtc = time.GetUtcNow().AddHours(1),
            BaseUrl = "https://api.example.com",
            TokenEndpoint = tokenEndpoint,
        });

        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.TokenRequestCount);
        Assert.DoesNotContain("refresh_token", handler.TokenRequestBodies[0]);
        Assert.Contains("grant_type=client_credentials", handler.TokenRequestBodies[0]);
        Assert.Single(handler.ApiRequests);
        Assert.Equal("other-api.example.net", handler.ApiRequests[0].RequestUri!.Host);
        Assert.Equal("new-token", handler.ApiRequests[0].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_DoesNotPostRefreshTokenToAnotherTokenEndpoint()
    {
        const string oldTokenEndpoint = "https://login.example.com/token";
        const string newTokenEndpoint = "https://login.example.net/token";
        var handler = new OAuthRoutingHandler(newTokenEndpoint, "{\"access_token\":\"new-token\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time);
        var settings = CreateOAuthSettings("https://api.example.com", newTokenEndpoint);
        var instance = CreateOAuthInstance("oauth-endpoint", settings);
        instance.Put(new HttpApiRequestTokenState
        {
            AccessToken = "expired-token",
            RefreshToken = "old-refresh",
            ExpiresAtUtc = time.GetUtcNow().AddMinutes(-5),
            BaseUrl = "https://api.example.com",
            TokenEndpoint = oldTokenEndpoint,
        });

        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.TokenRequestCount);
        Assert.DoesNotContain("old-refresh", handler.TokenRequestBodies[0]);
        Assert.Contains("grant_type=client_credentials", handler.TokenRequestBodies[0]);
        Assert.Equal("new-token", handler.ApiRequests[0].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_IgnoresCachedTokenWithoutRecordedAddresses()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"new-token\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time);
        var settings = CreateOAuthSettings("https://api.example.com", tokenEndpoint);
        var instance = CreateOAuthInstance("oauth-legacy", settings);
        instance.Put(new HttpApiRequestTokenState
        {
            AccessToken = "legacy-token",
            RefreshToken = "legacy-refresh",
            ExpiresAtUtc = time.GetUtcNow().AddHours(1),
        });

        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.TokenRequestCount);
        Assert.DoesNotContain("legacy-refresh", handler.TokenRequestBodies[0]);
        Assert.Equal("new-token", handler.ApiRequests[0].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_DoesNotSendExpiredTokenWhenTokenRequestFails()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"error\":\"invalid_grant\"}")
        {
            TokenStatusCode = HttpStatusCode.BadRequest,
        };
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = BuildOAuthProvider(handler, time);
        var settings = CreateOAuthSettings("https://api.example.com", tokenEndpoint);
        var instance = CreateOAuthInstance("oauth-expired", settings);
        instance.Put(new HttpApiRequestTokenState
        {
            AccessToken = "expired-token",
            RefreshToken = "refresh-1",
            ExpiresAtUtc = time.GetUtcNow().AddMinutes(-5),
            BaseUrl = settings.BaseUrl,
            TokenEndpoint = tokenEndpoint,
        });

        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Single(handler.ApiRequests);
        Assert.Null(handler.ApiRequests[0].Headers.Authorization);
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_PersistsTokenStateOntoTheStoredInstance()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok1\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var settings = CreateOAuthSettings("https://api.example.com", tokenEndpoint);
        var instance = CreateOAuthInstance("oauth-persist", settings);

        // The stored copy differs only in a setting the token does not depend on.
        var stored = instance.Clone();
        stored.Description = "Edited while the call ran.";

        AIToolInstance updated = null;
        var catalog = new Mock<ICatalog<AIToolInstance>>();
        catalog
            .Setup(c => c.FindByIdAsync("oauth-persist", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        catalog
            .Setup(c => c.UpdateAsync(It.IsAny<AIToolInstance>(), It.IsAny<CancellationToken>()))
            .Callback((AIToolInstance entry, CancellationToken _) => updated = entry)
            .Returns(ValueTask.CompletedTask);

        var provider = BuildOAuthProvider(handler, time, catalog: catalog.Object);
        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        Assert.Same(stored, updated);
        Assert.Equal("Edited while the call ran.", updated.Description);
        Assert.True(updated.TryGet<HttpApiRequestTokenState>(out var state));
        Assert.Equal("tok1", state.AccessToken);
        Assert.Equal(tokenEndpoint, state.TokenEndpoint);
    }

    [Theory]
    [InlineData("BaseUrl")]
    [InlineData("TokenEndpoint")]
    [InlineData("AuthenticationType")]
    [InlineData("ClientId")]
    [InlineData("Deleted")]
    public async Task HttpApiRequestToolFunction_OAuth2_DoesNotPersistTokenStateWhenSettingsChangedDuringTheCall(string change)
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok1\",\"expires_in\":3600}");
        var time = new FixedTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var settings = CreateOAuthSettings("https://api.example.com", tokenEndpoint);
        var instance = CreateOAuthInstance("oauth-race", settings);

        AIToolInstance stored = null;

        if (change != "Deleted")
        {
            var edited = CreateOAuthSettings("https://api.example.com", tokenEndpoint);

            switch (change)
            {
                case "BaseUrl":
                    edited.BaseUrl = "https://other-api.example.net";
                    break;
                case "TokenEndpoint":
                    edited.TokenEndpoint = "https://login.example.net/token";
                    break;
                case "AuthenticationType":
                    edited.AuthenticationType = HttpApiRequestAuthenticationType.Bearer;
                    break;
                case "ClientId":
                    edited.ClientId = "other-client";
                    break;
            }

            stored = instance.Clone();
            stored.Put(edited);
        }

        var catalog = new Mock<ICatalog<AIToolInstance>>();
        catalog
            .Setup(c => c.FindByIdAsync("oauth-race", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

        var provider = BuildOAuthProvider(handler, time, catalog: catalog.Object);
        var function = new HttpApiRequestToolFunction("oauth_tool", "Calls an OAuth2 API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);

        // The call itself still used the token it obtained for the settings it started with.
        Assert.Equal("tok1", handler.ApiRequests[0].Headers.Authorization!.Parameter);
        catalog.Verify(c => c.UpdateAsync(It.IsAny<AIToolInstance>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(instance.TryGet<HttpApiRequestTokenState>(out _));

        if (stored is not null)
        {
            Assert.False(stored.TryGet<HttpApiRequestTokenState>(out _));
        }
    }

    [Theory]
    [InlineData(HttpApiRequestAuthenticationType.ApiKey, nameof(HttpApiRequestToolSettings.ApiKey))]
    [InlineData(HttpApiRequestAuthenticationType.Bearer, nameof(HttpApiRequestToolSettings.BearerToken))]
    [InlineData(HttpApiRequestAuthenticationType.Basic, nameof(HttpApiRequestToolSettings.Password))]
    public async Task HttpApiRequestToolFunction_AsksTheHostForACredentialThatIsNotStored(HttpApiRequestAuthenticationType authenticationType, string credentialName)
    {
        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com",
            AuthenticationType = authenticationType,
            Username = "user",
        };
        var instance = CreateOAuthInstance("host-credential", settings);
        var credentialReader = new RecordingCredentialReader(_ => "from-host");
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK, "{}");

        await InvokeAsync(settings, instance, handler, credentialReader);

        var sent = authenticationType switch
        {
            HttpApiRequestAuthenticationType.ApiKey => Assert.Single(handler.LastRequest.Headers.GetValues("X-Api-Key")),
            HttpApiRequestAuthenticationType.Bearer => handler.LastRequest.Headers.Authorization!.Parameter,
            _ => Encoding.UTF8.GetString(Convert.FromBase64String(handler.LastRequest.Headers.Authorization!.Parameter!)).Split(':')[1],
        };

        Assert.Equal("from-host", sent);

        var context = Assert.Single(credentialReader.Contexts);
        Assert.Same(instance, context.Owner);
        Assert.Equal(credentialName, context.Name);
        Assert.Equal(HttpApiRequestToolConstants.DataProtectionPurpose, context.DataProtectionPurpose);
    }

    [Theory]
    [InlineData(typeof(CryptographicException))]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task HttpApiRequestToolFunction_SendsNoCredentialWhenTheHostCannotSupplyIt(Type failureType)
    {
        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com",
            AuthenticationType = HttpApiRequestAuthenticationType.ApiKey,
            ApiKey = "stored-ciphertext",
        };
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.Unauthorized, "{}");

        await InvokeAsync(settings, CreateOAuthInstance("host-down", settings), handler, new RecordingCredentialReader(_ => throw (Exception)Activator.CreateInstance(failureType)));

        // The API is still called, and answers for itself.
        Assert.NotNull(handler.LastRequest);
        Assert.False(handler.LastRequest.Headers.Contains("X-Api-Key"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HttpApiRequestToolFunction_WithTheDefaultReader_SendsTheStoredCredential(bool isProtected)
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var settings = new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com",
            AuthenticationType = HttpApiRequestAuthenticationType.ApiKey,
            ApiKey = isProtected
                ? dataProtectionProvider.CreateProtector(HttpApiRequestToolConstants.DataProtectionPurpose).Protect("stored-key")
                : "stored-key",
        };
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK, "{}");

        await InvokeAsync(settings, CreateOAuthInstance("stored-credential", settings), handler, new DataProtectionCredentialReader(dataProtectionProvider));

        Assert.Equal("stored-key", Assert.Single(handler.LastRequest.Headers.GetValues("X-Api-Key")));
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_RequestsANewTokenOnceTheHostDroppedTheCachedOne()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok1\",\"expires_in\":3600}", "{\"access_token\":\"tok2\",\"expires_in\":3600}");
        var settings = CreateOAuthSettings("https://api.example.com", tokenEndpoint);
        settings.ClientSecret = null;
        var instance = CreateOAuthInstance("oauth-host", settings);
        var secret = "first-secret";
        var credentialReader = new RecordingCredentialReader(context => context.Name == nameof(HttpApiRequestToolSettings.ClientSecret) ? secret : null);

        await InvokeAsync(settings, instance, handler, credentialReader);

        // The settings don't change when the host uses another secret, so the host drops the token itself.
        secret = "second-secret";
        instance.Remove<HttpApiRequestTokenState>();

        await InvokeAsync(settings, instance, handler, credentialReader);

        Assert.Equal(["tok1", "tok2"], handler.ApiRequests.Select(request => request.Headers.Authorization!.Parameter));
        Assert.Contains("client_secret=first-secret", handler.TokenRequestBodies[0]);
        Assert.Contains("client_secret=second-secret", handler.TokenRequestBodies[1]);
    }

    [Theory]
    [InlineData("secret-1", true)]
    [InlineData("secret-2", false)]
    public async Task HttpApiRequestToolFunction_OAuth2_OnlyPersistsATokenIssuedForTheSecretTheInstanceUsesNow(string currentReference, bool expectPersisted)
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok1\",\"expires_in\":3600}");
        var settings = CreateOAuthSettings("https://api.example.com", tokenEndpoint);
        settings.ClientSecret = null;
        var instance = CreateOAuthInstance("oauth-host-race", settings);
        instance.Put("Reference", "secret-1");

        // Someone picked the secret again while the token was requested; the settings themselves are the same.
        var stored = instance.Clone();
        stored.Put("Reference", currentReference);

        var catalog = new Mock<ICatalog<AIToolInstance>>();
        catalog
            .Setup(c => c.FindByIdAsync("oauth-host-race", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

        var credentialReader = new RecordingCredentialReader(context =>
            context.Name == nameof(HttpApiRequestToolSettings.ClientSecret) ? context.Owner.Get<string>("Reference") : null);

        await InvokeAsync(settings, instance, handler, credentialReader, catalog.Object);

        Assert.Contains("client_secret=secret-1", handler.TokenRequestBodies[0]);
        Assert.Equal(expectPersisted, stored.TryGet<HttpApiRequestTokenState>(out _));
        catalog.Verify(c => c.UpdateAsync(It.IsAny<AIToolInstance>(), It.IsAny<CancellationToken>()), expectPersisted ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task HttpApiRequestToolFunction_OAuth2_DoesNotPersistATokenItCannotCheck()
    {
        const string tokenEndpoint = "https://login.example.com/token";
        var handler = new OAuthRoutingHandler(tokenEndpoint, "{\"access_token\":\"tok1\",\"expires_in\":3600}");
        var settings = CreateOAuthSettings("https://api.example.com", tokenEndpoint);
        var instance = CreateOAuthInstance("oauth-host-down", settings);
        var stored = instance.Clone();
        var catalog = new Mock<ICatalog<AIToolInstance>>();
        catalog
            .Setup(c => c.FindByIdAsync("oauth-host-down", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

        // The store answers while the token is requested, and is down when the two instances are compared.
        var reads = 0;
        var credentialReader = new RecordingCredentialReader(_ => ++reads == 1 ? "secret" : throw new HttpRequestException("The secret store is down."));

        await InvokeAsync(settings, instance, handler, credentialReader, catalog.Object);

        Assert.Equal("tok1", handler.ApiRequests[0].Headers.Authorization!.Parameter);
        Assert.False(stored.TryGet<HttpApiRequestTokenState>(out _));
        catalog.Verify(c => c.UpdateAsync(It.IsAny<AIToolInstance>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task InvokeAsync(
        HttpApiRequestToolSettings settings,
        AIToolInstance instance,
        HttpMessageHandler handler,
        ICredentialReader credentialReader,
        ICatalog<AIToolInstance> catalog = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler));
        services.AddSingleton(credentialReader);

        if (catalog is not null)
        {
            services.AddSingleton(catalog);
        }

        using var provider = services.BuildServiceProvider();
        var function = new HttpApiRequestToolFunction("http_tool", "Calls an API.", settings, instance);

        await function.InvokeAsync(new AIFunctionArguments { Services = provider }, TestContext.Current.CancellationToken);
    }

    private static HttpApiRequestToolSettings CreateOAuthSettings(string baseUrl, string tokenEndpoint)
    {
        return new HttpApiRequestToolSettings
        {
            BaseUrl = baseUrl,
            HttpMethod = "GET",
            AuthenticationType = HttpApiRequestAuthenticationType.OAuth2,
            TokenEndpoint = tokenEndpoint,
            ClientId = "client",
            ClientSecret = "secret",
            AllowModelProvidedPath = false,
            AllowModelProvidedQuery = false,
            AllowModelProvidedBody = false,
        };
    }

    private static AIToolInstance CreateOAuthInstance(string itemId, HttpApiRequestToolSettings settings)
    {
        var instance = new AIToolInstance
        {
            ItemId = itemId,
            Source = HttpApiRequestToolConstants.SourceName,
            Name = "oauth_tool",
        };

        instance.Put(settings);

        return instance;
    }

    private static AIToolInstance CreateWeatherInstance(string itemId, string name, string description)
    {
        var instance = new AIToolInstance
        {
            ItemId = itemId,
            Source = HttpApiRequestToolConstants.SourceName,
            Name = name,
            Description = description,
        };

        instance.Put(new HttpApiRequestToolSettings
        {
            BaseUrl = "https://api.example.com",
            HttpMethod = "GET",
            AuthenticationType = HttpApiRequestAuthenticationType.None,
        });

        return instance;
    }

    private static ServiceProvider BuildProvider(IReadOnlyCollection<AIToolInstance> instances)
    {
        var catalog = new Mock<INamedCatalog<AIToolInstance>>();
        catalog
            .Setup(c => c.FindByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, CancellationToken _) =>
                instances.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(catalog.Object);
        services.AddKeyedSingleton<IAIToolInstanceSource, HttpApiRequestToolInstanceSource>(HttpApiRequestToolConstants.SourceName);

        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildHttpProvider(CapturingHttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler));

        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildOAuthProvider(
        HttpMessageHandler handler,
        TimeProvider timeProvider,
        bool withDataProtection = false,
        ICatalog<AIToolInstance> catalog = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler));
        services.AddSingleton(timeProvider);

        if (withDataProtection)
        {
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        }

        if (catalog is not null)
        {
            services.AddSingleton(catalog);
        }

        return services.BuildServiceProvider();
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name)
        {
            return new HttpClient(_handler, disposeHandler: false);
        }
    }

    private sealed class CapturingHttpMessageHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _responseBody;

        public CapturingHttpMessageHandler(HttpStatusCode statusCode, string responseBody)
        {
            _statusCode = statusCode;
            _responseBody = responseBody;
        }

        public HttpRequestMessage LastRequest { get; private set; }

        public string LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;

            if (request.Content is not null)
            {
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_responseBody),
            };
        }
    }

    private sealed class OAuthRoutingHandler : HttpMessageHandler
    {
        private readonly string _tokenEndpoint;
        private readonly Queue<string> _tokenResponses;

        public OAuthRoutingHandler(string tokenEndpoint, params string[] tokenResponses)
        {
            _tokenEndpoint = tokenEndpoint;
            _tokenResponses = new Queue<string>(tokenResponses);
        }

        public int TokenRequestCount { get; private set; }

        public HttpStatusCode TokenStatusCode { get; init; } = HttpStatusCode.OK;

        public List<string> TokenRequestBodies { get; } = [];

        public List<HttpRequestMessage> ApiRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (string.Equals(request.RequestUri!.ToString(), _tokenEndpoint, StringComparison.Ordinal))
            {
                TokenRequestCount++;

                if (request.Content is not null)
                {
                    TokenRequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
                }

                var body = _tokenResponses.Count > 1
                    ? _tokenResponses.Dequeue()
                    : _tokenResponses.Peek();

                return new HttpResponseMessage(TokenStatusCode)
                {
                    Content = new StringContent(body),
                };
            }

            ApiRequests.Add(request);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
            };
        }
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now)
        {
            _now = now;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return _now;
        }
    }
}
