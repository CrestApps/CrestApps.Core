using System.Text.Json;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Caches the answers of one deployment for a fixed time. An answer is keyed by what decides it: the messages, the
/// options the provider receives and the deployment that answers.
/// </summary>
/// <remarks>
/// The usage tracking values of the options are left out of the key. They do not change the answer, they differ between
/// sessions, and the <see cref="AICompletionContext"/> among them can hold values that cannot be serialized, such as the
/// factory delegates of the scoped tool entries. The request itself keeps them, so usage tracking still reads them.
/// </remarks>
internal sealed class DeploymentResponseCachingChatClient : DistributedCachingChatClient
{
    private readonly IDistributedCache _storage;
    private readonly TimeSpan _expiration;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeploymentResponseCachingChatClient"/> class.
    /// </summary>
    /// <param name="innerClient">The inner client.</param>
    /// <param name="storage">The distributed cache that stores the answers.</param>
    /// <param name="deployment">The deployment that answers the requests of the inner client.</param>
    /// <param name="expiration">How long an answer is used, counted from when it is stored.</param>
    public DeploymentResponseCachingChatClient(
        IChatClient innerClient,
        IDistributedCache storage,
        AIDeployment deployment,
        TimeSpan expiration)
        : base(innerClient, storage)
    {
        _storage = storage;
        _expiration = expiration;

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

    /// <summary>
    /// Stores an answer until it expires. The base class stores it without an expiration.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The answer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override Task WriteCacheAsync(string key, ChatResponse value, CancellationToken cancellationToken)
    {
        return StoreAsync(key, value, cancellationToken);
    }

    /// <summary>
    /// Stores the updates of a streamed answer until they expire. The base class stores them without an expiration.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The updates of the answer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override Task WriteCacheStreamingAsync(
        string key,
        IReadOnlyList<ChatResponseUpdate> value,
        CancellationToken cancellationToken)
    {
        return StoreAsync(key, value, cancellationToken);
    }

    /// <summary>
    /// Serializes a value and stores it with the expiration.
    /// </summary>
    /// <typeparam name="T">The type the base class reads the value back as.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The value to store.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private Task StoreAsync<T>(string key, T value, CancellationToken cancellationToken)
    {
        // The same serializer options the base class reads the value back with.
        var json = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions);

        var entryOptions = new DistributedCacheEntryOptions
        {
            // Not a sliding expiration: a wrong or outdated answer that is asked for often would never expire.
            AbsoluteExpirationRelativeToNow = _expiration,
        };

        return _storage.SetAsync(key, json, entryOptions, cancellationToken);
    }
}
