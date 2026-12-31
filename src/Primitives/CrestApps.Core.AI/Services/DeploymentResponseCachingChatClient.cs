using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Caches the answers of one deployment. An answer is keyed by what decides it: the messages, the options the provider
/// receives and the deployment that answers.
/// </summary>
/// <remarks>
/// The usage tracking values of the options are left out of the key. They do not change the answer, they differ between
/// sessions, and the <see cref="AICompletionContext"/> among them can hold values that cannot be serialized, such as the
/// factory delegates of the scoped tool entries. The request itself keeps them, so usage tracking still reads them.
/// </remarks>
internal sealed class DeploymentResponseCachingChatClient : DistributedCachingChatClient
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DeploymentResponseCachingChatClient"/> class.
    /// </summary>
    /// <param name="innerClient">The inner client.</param>
    /// <param name="storage">The distributed cache that stores the answers.</param>
    /// <param name="deployment">The deployment that answers the requests of the inner client.</param>
    public DeploymentResponseCachingChatClient(
        IChatClient innerClient,
        IDistributedCache storage,
        AIDeployment deployment)
        : base(innerClient, storage)
    {
        // The options name no model, so without these the same request to two deployments would share one answer. The
        // modification time drops the answers of a deployment that was edited since, for example its own endpoint.
        CacheKeyAdditionalValues =
        [
            deployment.ClientName,
            deployment.ConnectionName,
            deployment.Name,
            deployment.ModelName,
            deployment.ModifiedUtc,
        ];
    }

    /// <summary>
    /// Computes the cache key of a request without its usage tracking values.
    /// </summary>
    /// <param name="messages">The messages of the request.</param>
    /// <param name="options">The options of the request.</param>
    /// <param name="additionalValues">Any other values to inform the key.</param>
    /// <returns>The cache key.</returns>
    protected override string GetCacheKey(
        IEnumerable<ChatMessage> messages,
        ChatOptions options,
        params ReadOnlySpan<object> additionalValues)
    {
        return base.GetCacheKey(messages, options.WithoutUsageTracking(), additionalValues);
    }
}
