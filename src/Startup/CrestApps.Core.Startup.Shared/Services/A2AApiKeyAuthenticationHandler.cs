using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Tooling;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Startup.Shared.Services;

public sealed class A2AApiKeyAuthenticationHandler : AuthenticationHandler<A2AApiKeyAuthenticationOptions>
{
    private static readonly string[] _keySchemes = ["Bearer ", "ApiKey "];

    private readonly IOptionsMonitor<A2AHostOptions> _hostOptionsMonitor;

    public A2AApiKeyAuthenticationHandler(
        IOptionsMonitor<A2AApiKeyAuthenticationOptions> options,
        IOptionsMonitor<A2AHostOptions> hostOptionsMonitor,
        ILoggerFactory loggerFactory,
        UrlEncoder encoder)
        : base(options, loggerFactory, encoder)
    {
        _hostOptionsMonitor = hostOptionsMonitor;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var hostOptions = _hostOptionsMonitor.CurrentValue;

        if (hostOptions.AuthenticationType != A2AHostAuthenticationType.ApiKey)
        {
            return AuthenticateResult.NoResult();
        }

        if (string.IsNullOrEmpty(hostOptions.ApiKey))
        {
            return AuthenticateResult.Fail("API key is not configured on the server.");
        }

        if (!Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            return AuthenticateResult.NoResult();
        }

        var authHeaderValue = authHeader.ToString();

        if (string.IsNullOrEmpty(authHeaderValue))
        {
            return AuthenticateResult.NoResult();
        }

        // The key is sent in the Bearer scheme, or in the ApiKey scheme the sample has always accepted. A header without
        // a scheme, or in another one, is not read as a key.
        string apiKey = null;

        foreach (var scheme in _keySchemes)
        {
            if (authHeaderValue.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                apiKey = authHeaderValue[scheme.Length..].Trim();

                break;
            }
        }

        if (string.IsNullOrEmpty(apiKey))
        {
            return AuthenticateResult.NoResult();
        }

        if (!FixedTimeEquals(apiKey, hostOptions.ApiKey))
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        // The key lets the client in; it grants no tools. The client is a visitor unless the application's service
        // identity provider maps the key to a service identity, and it is never a signed-in person. The host's
        // authorization handler reads the accepted key from the request, not from the principal.
        Context.Items[A2AApiKeyAuthenticationDefaults.KeyAcceptedItemKey] = true;

        var principal = await Context.RequestServices.GetKeyClientPrincipalAsync(
            new AIServiceIdentityContext(AIServiceIdentityKind.A2AKey, Context.RequestServices),
            Context.RequestAborted);

        var ticket = new AuthenticationTicket(principal, A2AApiKeyAuthenticationDefaults.AuthenticationScheme);

        return AuthenticateResult.Success(ticket);
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        // Hashing first makes both sides the same length, so the comparison does not reveal the key's length either.
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(a)),
            SHA256.HashData(Encoding.UTF8.GetBytes(b)));
    }
}
