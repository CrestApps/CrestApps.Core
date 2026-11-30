using System.ClientModel.Primitives;
using System.Net;
using CrestApps.Core.AI.OpenAI.Azure.Models;
using CrestApps.Core.AI.Resilience;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.OpenAI.Azure.Services;

internal sealed class CrestAppsAzureOpenAIClientRetryPolicy : ClientRetryPolicy
{
    private const int MaxRecordedRetryAttempt = 5;

    private readonly AzureRetryBackoffType _backoffType;
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan? _maxRetryDelay;
    private readonly bool _useJitter;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CrestAppsAzureOpenAIClientRetryPolicy"/> class.
    /// </summary>
    /// <param name="maxRetries">The maximum number of retries to attempt.</param>
    /// <param name="baseDelay">The base retry delay.</param>
    /// <param name="backoffType">The retry backoff strategy.</param>
    /// <param name="useJitter">Whether jitter is enabled.</param>
    /// <param name="maxRetryDelay">The maximum retry delay.</param>
    /// <param name="enableLogging">Whether client-wide logging is enabled.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="timeProvider">The time provider used to read a <c>Retry-After</c> HTTP date. When <see langword="null"/>, <see cref="TimeProvider.System"/> is used.</param>
    public CrestAppsAzureOpenAIClientRetryPolicy(
        int maxRetries,
        TimeSpan baseDelay,
        AzureRetryBackoffType backoffType,
        bool useJitter,
        TimeSpan? maxRetryDelay,
        bool enableLogging,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider = null)
        : base(maxRetries, enableLogging, loggerFactory)
    {
        _baseDelay = baseDelay < TimeSpan.Zero
            ? TimeSpan.Zero
            : baseDelay;
        _backoffType = backoffType;
        _useJitter = useJitter;
        _maxRetryDelay = maxRetryDelay is { } configuredMaxRetryDelay && configuredMaxRetryDelay < TimeSpan.Zero
            ? null
            : maxRetryDelay;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets the next delay before the Azure OpenAI SDK should retry the request.
    /// </summary>
    /// <param name="message">The pipeline message.</param>
    /// <param name="tryCount">The current try count.</param>
    /// <returns>The amount of time to wait before retrying.</returns>
    protected override TimeSpan GetNextDelay(PipelineMessage message, int tryCount)
    {
        // The SDK asks for a delay only when it is about to retry, so this is where each retry is counted.
        AITelemetry.ResilienceRetries.Add(
            1,
            new KeyValuePair<string, object>(AITelemetry.ClientTag, AzureOpenAIConstants.ClientName),
            new KeyValuePair<string, object>(
                AITelemetry.ReasonTag,
                message?.Response?.Status == (int)HttpStatusCode.TooManyRequests
                    ? "rate_limit"
                    : "transient"),
            new KeyValuePair<string, object>(AITelemetry.AttemptTag, Math.Min(tryCount, MaxRecordedRetryAttempt)));

        return ComputeDelay(message?.Response, tryCount);
    }

    /// <summary>
    /// Computes the delay before the next retry. When the response has a <c>retry-after-ms</c>,
    /// <c>x-ms-retry-after-ms</c> or <c>Retry-After</c> header, the policy waits as long as the service asks;
    /// otherwise it uses the configured backoff. The delay is never longer than the maximum retry delay.
    /// </summary>
    /// <param name="response">The response of the failed try, or <see langword="null"/> when no response was received.</param>
    /// <param name="tryCount">The current try count.</param>
    /// <returns>The amount of time to wait before retrying.</returns>
    internal TimeSpan ComputeDelay(PipelineResponse response, int tryCount)
    {
        if (response is not null &&
            AIRetryAfterHelper.TryGetRetryAfter(
                name => response.Headers.TryGetValue(name, out var value)
                    ? value
                    : null,
                _timeProvider,
                out var retryAfter))
        {
            return AIRetryAfterHelper.Cap(retryAfter, _maxRetryDelay);
        }

        var multiplier = _backoffType switch
        {
            AzureRetryBackoffType.Constant => 1D,
            _ => Math.Pow(2, Math.Max(tryCount - 1, 0)),
        };

        var delayMs = _baseDelay.TotalMilliseconds * multiplier;

        if (_useJitter && delayMs > 0)
        {
            delayMs *= 1D + Random.Shared.NextDouble();
        }

        if (_maxRetryDelay is { } maxRetryDelay)
        {
            delayMs = Math.Min(delayMs, maxRetryDelay.TotalMilliseconds);
        }

        if (delayMs <= 0)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromMilliseconds(delayMs);
    }
}
