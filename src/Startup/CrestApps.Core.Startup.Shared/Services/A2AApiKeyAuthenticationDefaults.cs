namespace CrestApps.Core.Startup.Shared.Services;

public static class A2AApiKeyAuthenticationDefaults
{
    public const string AuthenticationScheme = "A2AApiKey";

    /// <summary>
    /// The key of the <see cref="Microsoft.AspNetCore.Http.HttpContext.Items"/> entry the authentication handler sets
    /// when a request carries the host's key. The host's authorization handler lets such a request in: the principal
    /// of a key client is a visitor's unless the application maps the key to a service identity, so it cannot say
    /// that the key was accepted.
    /// </summary>
    public const string KeyAcceptedItemKey = "CrestApps.A2AApiKeyAccepted";
}
