using System.Globalization;
using System.Text.Json.Nodes;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Infrastructure;
using CrestApps.Core.Security;
using CrestApps.Core.Support;
using Microsoft.AspNetCore.DataProtection;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Creates the connection entry of a deployment that carries its own connection settings.
/// </summary>
public static class AIDeploymentConnectionEntryFactory
{
    private const string ApiKeyName = "ApiKey";

    private const string AuthenticationTypeName = "AuthenticationType";

    private const string ConnectionProtectorName = "AIProviderConnection";

    /// <summary>
    /// Creates the connection entry of a deployment, reading its API keys with Data Protection only, so a host can't supply
    /// them.
    /// </summary>
    /// <param name="deployment">The deployment.</param>
    /// <param name="dataProtectionProvider">The data protection provider.</param>
    [Obsolete("Use CreateAsync, which asks the host's ICredentialReader for the API key. This method doesn't.")]
    public static AIProviderConnectionEntry Create(AIDeployment deployment, IDataProtectionProvider dataProtectionProvider)
    {
        var values = GetValues(deployment);

        foreach (var apiKey in FindApiKeys(values))
        {
            apiKey.Values[apiKey.Key] = dataProtectionProvider.CreateProtector(ConnectionProtectorName).Unprotect(apiKey.StoredValue);
        }

        return CreateEntry(values);
    }

    /// <summary>
    /// Creates the connection entry of a deployment. The credential reader is also asked for the API key of a deployment
    /// that stores none, and is never asked to read the host's own references as credentials. A failure to read a key
    /// fails the deployment, unless none is stored and the deployment signs in another way.
    /// </summary>
    /// <param name="deployment">The deployment.</param>
    /// <param name="credentialReader">The reader of the deployment's API keys.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The connection entry.</returns>
    public static async ValueTask<AIProviderConnectionEntry> CreateAsync(
        AIDeployment deployment,
        ICredentialReader credentialReader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(credentialReader);

        var values = GetValues(deployment);
        var apiKeys = FindApiKeys(values, credentialReader.IsReferenceProperty);

        if (!apiKeys.Any(apiKey => apiKey.Name == ApiKeyName))
        {
            apiKeys.Add(new ApiKeyValue(values, ApiKeyName, ApiKeyName, null));
        }

        foreach (var apiKey in apiKeys)
        {
            string value;

            try
            {
                value = await credentialReader.ReadAsync(
                    new CredentialContext(deployment, apiKey.Name, apiKey.StoredValue, ConnectionProtectorName),
                    cancellationToken);
            }
            catch (Exception) when (apiKey.StoredValue is null && SignsInWithoutApiKey(values) && !cancellationToken.IsCancellationRequested)
            {
                // The host is always asked, because some providers use the key whatever the authentication type says. A
                // deployment that names another way to sign in must not fail on a reference it no longer uses, though.
                continue;
            }

            if (!string.IsNullOrEmpty(value) || apiKey.StoredValue is not null)
            {
                apiKey.Values[apiKey.Key] = value;
            }
        }

        return CreateEntry(values);
    }

    private static bool SignsInWithoutApiKey(Dictionary<string, object> values)
    {
        var authenticationType = values.GetStringValue(AuthenticationTypeName);

        return !string.IsNullOrWhiteSpace(authenticationType) &&
            !string.Equals(authenticationType, ApiKeyName, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, object> GetValues(AIDeployment deployment)
    {
        var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        if (deployment.Properties != null)
        {
            foreach (var property in deployment.Properties)
            {
                values[property.Key] = property.Value is JsonNode jsonNode
                    ? jsonNode.GetRawValue()
                    : property.Value;
            }
        }

        return values;
    }

    private static AIProviderConnectionEntry CreateEntry(Dictionary<string, object> values)
    {
        AIProviderConnectionDeploymentNameNormalizer.Normalize(values);

        return new AIProviderConnectionEntry(values);
    }

    private static List<ApiKeyValue> FindApiKeys(Dictionary<string, object> values, Func<string, bool> isReferenceProperty = null)
    {
        var apiKeys = new List<ApiKeyValue>();

        foreach (var (key, value) in values)
        {
            if (isReferenceProperty?.Invoke(key) != true)
            {
                AddApiKeys(apiKeys, values, key, value, parentPath: null);
            }
        }

        return apiKeys;
    }

    private static void AddApiKeys(List<ApiKeyValue> apiKeys, IDictionary<string, object> owner, string key, object value, string parentPath)
    {
        switch (value)
        {
            case IDictionary<string, object> nestedDictionary:
                var dictionaryPath = $"{parentPath}{key}:";

                foreach (var (nestedKey, nestedValue) in nestedDictionary)
                {
                    AddApiKeys(apiKeys, nestedDictionary, nestedKey, nestedValue, dictionaryPath);
                }

                break;

            case List<object> items:
                var listPath = $"{parentPath}{key}:";

                for (var i = 0; i < items.Count; i++)
                {
                    AddApiKeys(apiKeys, null, i.ToString(CultureInfo.InvariantCulture), items[i], listPath);
                }

                break;

            case string storedValue when owner is not null && string.Equals(key, ApiKeyName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(storedValue):
                apiKeys.Add(new ApiKeyValue(owner, key, $"{parentPath}{ApiKeyName}", storedValue));
                break;
        }
    }

    private readonly record struct ApiKeyValue(IDictionary<string, object> Values, string Key, string Name, string StoredValue);
}
