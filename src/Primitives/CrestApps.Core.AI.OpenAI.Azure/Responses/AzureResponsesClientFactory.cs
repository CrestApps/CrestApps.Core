#pragma warning disable OPENAI001 // The Responses types from the OpenAI SDK are for evaluation purposes only.
using System.ClientModel;
using System.ClientModel.Primitives;
using Azure.Identity;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.OpenAI.Azure.Models;
using CrestApps.Core.AI.OpenAI.Azure.Services;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Azure;
using CrestApps.Core.Azure.Models;
using CrestApps.Core.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenAI;

namespace CrestApps.Core.AI.OpenAI.Azure.Responses;

/// <summary>
/// Builds an <see cref="IChatClient"/> for the Azure OpenAI Responses endpoint (<c>/openai/v1/responses</c>) from a
/// provider connection, resolving the endpoint and authentication (API key or Microsoft Entra ID token).
/// </summary>
/// <remarks>
/// This is a temporary client used because the current <c>Azure.AI.OpenAI</c> package targets an older
/// <c>OpenAI</c> SDK than the one <c>Microsoft.Extensions.AI.OpenAI</c> requires, so
/// <c>AzureOpenAIClient.GetResponsesClient()</c> throws <see cref="MissingMethodException"/> at runtime. Delete the
/// whole <c>Responses</c> folder and route back through the SDK once a compatible <c>Azure.AI.OpenAI</c> ships.
/// </remarks>
internal static class AzureResponsesClientFactory
{
    /// <summary>
    /// The token scope used for Microsoft Entra ID authentication against Azure OpenAI.
    /// </summary>
    private const string CognitiveServicesScope = "https://cognitiveservices.azure.com/.default";

    /// <summary>
    /// Builds a chat client for the Responses endpoint from the connection. The SDK client under it comes from the
    /// container's cache, is built the first time, and sends its requests through the
    /// <see cref="AzureOpenAIConstants.HttpClientName"/> client.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="deploymentName">The deployment name.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="options">The options.</param>
    /// <param name="httpClientFactory">The factory of the client the SDK client sends its requests through.</param>
    /// <param name="clientCache">The cache that holds the SDK clients the container has built.</param>
    public static IChatClient Create(
        AIProviderConnectionEntry connection,
        string deploymentName,
        ILoggerFactory loggerFactory,
        AzureClientOptions options,
        IHttpClientFactory httpClientFactory,
        AIProviderClientCache clientCache)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(clientCache);

        var endpoint = new Uri(connection.GetEndpoint(), "/openai/v1/");
        var authType = connection.GetAzureAuthenticationType();
        var identityId = connection.GetIdentityId();
        var apiKeyHash = authType == AzureAuthenticationType.ApiKey
            ? AIProviderClientCache.HashSecret(connection.GetApiKey())
            : null;
        var enableLogging = options?.EnableLogging ?? false;
        var enableMessageLogging = options?.EnableMessageLogging ?? false;
        var enableMessageContentLogging = options?.EnableMessageContentLogging ?? false;
        var enableDefaultRetryPolicy = options?.EnableDefaultRetryPolicy ?? true;
        var maxRetryAttempts = Math.Max(options?.MaxRetryAttempts ?? 5, 0);
        var retryDelay = options?.RateLimitRetryDelay ?? TimeSpan.FromSeconds(1);
        var backoffType = options?.BackoffType ?? AzureRetryBackoffType.Exponential;
        var useJitter = options?.UseJitter ?? true;
        var maxRetryDelay = options?.MaxRetryDelay ?? TimeSpan.FromSeconds(32);
        var networkTimeout = options?.NetworkTimeout is { } configuredNetworkTimeout && configuredNetworkTimeout > TimeSpan.Zero
            ? configuredNetworkTimeout
            : (TimeSpan?)null;
        var cacheKey = $"{endpoint.AbsoluteUri}|{authType}|{identityId}|{apiKeyHash}|{enableLogging}|{enableMessageLogging}|{enableMessageContentLogging}|{enableDefaultRetryPolicy}|{maxRetryAttempts}|{retryDelay}|{backoffType}|{useJitter}|{maxRetryDelay}|{networkTimeout}";

        var client = clientCache.GetOrAdd(cacheKey, () =>
        {
            var clientOptions = new OpenAIClientOptions
            {
                Endpoint = endpoint,
                Transport = new HttpClientPipelineTransport(httpClientFactory.CreateClient(AzureOpenAIConstants.HttpClientName)),
                ClientLoggingOptions = new ClientLoggingOptions
                {
                    LoggerFactory = loggerFactory,
                    EnableLogging = enableLogging,
                    EnableMessageLogging = enableMessageLogging,
                    EnableMessageContentLogging = enableMessageContentLogging,
                },
            };

            if (networkTimeout is { } timeout)
            {
                clientOptions.NetworkTimeout = timeout;
            }

            if (enableDefaultRetryPolicy)
            {
                clientOptions.RetryPolicy = new CrestAppsAzureOpenAIClientRetryPolicy(
                    maxRetryAttempts,
                    retryDelay,
                    backoffType,
                    useJitter,
                    maxRetryDelay,
                    enableLogging,
                    loggerFactory);
            }

            return authType switch
            {
                AzureAuthenticationType.ApiKey => new OpenAIClient(new ApiKeyCredential(connection.GetApiKey()), clientOptions),
                AzureAuthenticationType.ManagedIdentity => new OpenAIClient(new BearerTokenPolicy(new ManagedIdentityCredential(string.IsNullOrEmpty(identityId) ? ManagedIdentityId.SystemAssigned : ManagedIdentityId.FromUserAssignedClientId(identityId)), CognitiveServicesScope), clientOptions),
                AzureAuthenticationType.Default => new OpenAIClient(new BearerTokenPolicy(new DefaultAzureCredential(), CognitiveServicesScope), clientOptions),
                _ => throw new NotSupportedException("The provided authentication type is not supported."),
            };
        });

        return client.GetResponsesClient().AsIChatClient(deploymentName);
    }
}
