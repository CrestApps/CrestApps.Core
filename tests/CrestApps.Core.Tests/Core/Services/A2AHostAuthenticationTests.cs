using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class A2AHostAuthenticationTests
{
    /// <summary>
    /// Verifies that the sample hosts' <c>/a2a</c> endpoint authenticates a request with the scheme of the host's mode
    /// only. A policy that named both schemes merged their principals, so a request with the key and a sign-in cookie ran
    /// as the person instead of the key's client.
    /// </summary>
    [Theory]
    [InlineData(A2AHostAuthenticationType.ApiKey, A2AApiKeyAuthenticationDefaults.AuthenticationScheme)]
    [InlineData(A2AHostAuthenticationType.OpenId, CookieAuthenticationDefaults.AuthenticationScheme)]
    [InlineData(A2AHostAuthenticationType.None, CookieAuthenticationDefaults.AuthenticationScheme)]
    public async Task TheA2AEndpoint_AuthenticatesWithTheSchemeOfTheHostsModeOnly(A2AHostAuthenticationType mode, string expected)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.Configure<A2AHostOptions>(options => options.AuthenticationType = mode);
        services.AddAuthentication().AddCookie().AddA2AHostSchemes();

        await using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };

        var schemes = provider.GetRequiredService<IAuthenticationSchemeProvider>();
        var scheme = await schemes.GetSchemeAsync(A2AHostAuthentication.SchemeName);

        Assert.NotNull(scheme);
        Assert.Equal(expected, A2AHostAuthentication.SelectScheme(context));
    }
}
