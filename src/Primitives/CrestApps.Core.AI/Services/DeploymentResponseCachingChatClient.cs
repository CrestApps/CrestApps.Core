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
        // properties hold the rest of what an edit can change, for example the deployment's own endpoint. The modification
        // time alone does not cover that: only the deployment manager sets it, and a configured deployment has none. The
        // endpoint the client calls is here too, because most deployments take it from their connection.
        CacheKeyAdditionalValues =
        [
            deployment.ClientName,
            deployment.ConnectionName,
            deployment.Name,
            deployment.ModelName,
            deployment.ModifiedUtc,
            JsonSerializer.Serialize(deployment.Properties, ExtensibleEntityExtensions.JsonSerializerOptions),
            innerClient.GetService<ChatClientMetadata>()?.ProviderUri?.ToString(),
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
    /// Stores an answer until it expires, unless it cannot be given to others. The base class stores every answer, without
    /// an expiration.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The answer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override Task WriteCacheAsync(string key, ChatResponse value, CancellationToken cancellationToken)
    {
        if (!CanBeShared(value))
        {
            return Task.CompletedTask;
        }

        return StoreAsync(key, value, cancellationToken);
    }

    /// <summary>
    /// Stores the updates of a streamed answer until they expire, unless the answer cannot be given to others. The base
    /// class stores every answer, without an expiration.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The updates of the answer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override Task WriteCacheStreamingAsync(
        string key,
        IReadOnlyList<ChatResponseUpdate> value,
        CancellationToken cancellationToken)
    {
        if (!CanBeShared(value.ToChatResponse()))
        {
            return Task.CompletedTask;
        }

        return StoreAsync(key, value, cancellationToken);
    }

    /// <summary>
    /// Determines whether an answer can be given to the next one who asks. A failed one is not worth it, and a provider does
    /// not throw for every failure: it can also return an error or a refusal as content, stop at its content filter, or
    /// return nothing to show. An answer that belongs to a conversation the provider keeps is for its own user only.
    /// </summary>
    /// <param name="response">The answer of the provider.</param>
    /// <returns><see langword="true"/> when the answer can be stored.</returns>
    private static bool CanBeShared(ChatResponse response)
    {
        // Whoever gets the id of a conversation can continue it, and the next one who asks can be another user.
        if (!string.IsNullOrEmpty(response.ConversationId))
        {
            return false;
        }

        if (response.FinishReason == ChatFinishReason.ContentFilter)
        {
            return false;
        }

        var contents = response.Messages.SelectMany(static message => message.Contents).ToList();

        return !contents.Any(static content => content is ErrorContent) && contents.Any(HasAnswer);
    }

    /// <summary>
    /// Determines whether a content is part of an answer. Reasoning alone is not one, for example when the model used up
    /// its output tokens before it answered.
    /// </summary>
    /// <param name="content">The content.</param>
    /// <returns><see langword="true"/> when the content is part of an answer.</returns>
    private static bool HasAnswer(AIContent content)
    {
        return content switch
        {
            TextReasoningContent => false,
            TextContent text => !string.IsNullOrWhiteSpace(text.Text),
            _ => true,
        };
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
