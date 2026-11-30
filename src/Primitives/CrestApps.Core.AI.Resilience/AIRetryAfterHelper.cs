using System.Globalization;
using System.Reflection;

namespace CrestApps.Core.AI.Resilience;

/// <summary>
/// Reads the retry delay that an AI provider asks for in its <c>retry-after-ms</c>,
/// <c>x-ms-retry-after-ms</c> or <c>Retry-After</c> response header.
/// </summary>
public static class AIRetryAfterHelper
{
    /// <summary>
    /// The header that gives the retry delay in milliseconds.
    /// </summary>
    public const string RetryAfterMsHeaderName = "retry-after-ms";

    /// <summary>
    /// The Azure header that gives the retry delay in milliseconds.
    /// </summary>
    public const string XMsRetryAfterMsHeaderName = "x-ms-retry-after-ms";

    /// <summary>
    /// The standard HTTP header that gives the retry delay in seconds or as an HTTP date.
    /// </summary>
    public const string RetryAfterHeaderName = "Retry-After";

    private const string ClientResultExceptionName = "ClientResultException";

    /// <summary>
    /// Reads the retry delay from response headers. The millisecond headers are read first, then
    /// <c>Retry-After</c> as a number of seconds or as an HTTP date.
    /// </summary>
    /// <param name="getHeaderValue">A delegate that returns the value of a response header, or <see langword="null"/> when the header is not present.</param>
    /// <param name="timeProvider">The time provider used to convert an HTTP date to a delay. When <see langword="null"/>, <see cref="TimeProvider.System"/> is used.</param>
    /// <param name="delay">The delay the provider asks for. A delay in the past is returned as <see cref="TimeSpan.Zero"/>.</param>
    /// <returns><see langword="true"/> when a valid retry delay header is present; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetRetryAfter(Func<string, string> getHeaderValue, TimeProvider timeProvider, out TimeSpan delay)
    {
        ArgumentNullException.ThrowIfNull(getHeaderValue);

        delay = TimeSpan.Zero;

        if (TryParseMilliseconds(getHeaderValue(RetryAfterMsHeaderName), out delay) ||
            TryParseMilliseconds(getHeaderValue(XMsRetryAfterMsHeaderName), out delay))
        {
            return true;
        }

        var retryAfter = getHeaderValue(RetryAfterHeaderName)?.Trim();

        if (string.IsNullOrEmpty(retryAfter))
        {
            return false;
        }

        if (double.TryParse(retryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            seconds >= 0 &&
            !double.IsInfinity(seconds))
        {
            delay = TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.MaxValue.TotalSeconds - 1));

            return true;
        }

        if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var retryAt))
        {
            var remaining = retryAt - (timeProvider ?? TimeProvider.System).GetUtcNow();
            delay = remaining > TimeSpan.Zero
                ? remaining
                : TimeSpan.Zero;

            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the retry delay from the response of a provider exception in the exception chain. It reads the raw response
    /// of a <c>System.ClientModel.ClientResultException</c>, which the OpenAI and Azure OpenAI SDKs throw.
    /// </summary>
    /// <param name="exception">The exception to inspect.</param>
    /// <param name="timeProvider">The time provider used to convert an HTTP date to a delay. When <see langword="null"/>, <see cref="TimeProvider.System"/> is used.</param>
    /// <param name="delay">The delay the provider asks for.</param>
    /// <returns><see langword="true"/> when an exception in the chain carries a valid retry delay header; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetRetryAfter(Exception exception, TimeProvider timeProvider, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;

        if (exception is null)
        {
            return false;
        }

        foreach (var current in AIProviderErrorHelper.EnumerateExceptions(exception))
        {
            var getHeaderValue = GetClientResultHeaderReader(current);

            if (getHeaderValue is not null && TryGetRetryAfter(getHeaderValue, timeProvider, out delay))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Limits a retry delay to the maximum delay.
    /// </summary>
    /// <param name="delay">The retry delay.</param>
    /// <param name="maxDelay">The maximum delay, or <see langword="null"/> for no limit.</param>
    /// <returns>The delay, no longer than <paramref name="maxDelay"/> and never negative.</returns>
    public static TimeSpan Cap(TimeSpan delay, TimeSpan? maxDelay)
    {
        if (delay < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        if (maxDelay is { } max && max >= TimeSpan.Zero && delay > max)
        {
            return max;
        }

        return delay;
    }

    private static bool TryParseMilliseconds(string value, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;

        if (string.IsNullOrWhiteSpace(value) ||
            !double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds) ||
            milliseconds < 0 ||
            double.IsInfinity(milliseconds))
        {
            return false;
        }

        delay = TimeSpan.FromMilliseconds(Math.Min(milliseconds, TimeSpan.MaxValue.TotalMilliseconds - 1));

        return true;
    }

    // ClientResultException lives in System.ClientModel, which this package does not reference, so its
    // raw response headers are read by reflection: GetRawResponse().Headers.TryGetValue(name, out value).
    private static Func<string, string> GetClientResultHeaderReader(Exception exception)
    {
        // Match the exception type or any of its base types, so a type derived from ClientResultException is read too.
        var type = exception.GetType();

        while (type is not null && !string.Equals(type.Name, ClientResultExceptionName, StringComparison.Ordinal))
        {
            type = type.BaseType;
        }

        if (type is null)
        {
            return null;
        }

        try
        {
            var response = type.GetMethod("GetRawResponse", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)?.Invoke(exception, null);
            var headers = response?.GetType().GetProperty("Headers", BindingFlags.Public | BindingFlags.Instance)?.GetValue(response);
            var tryGetValue = headers?.GetType().GetMethod(
                "TryGetValue",
                BindingFlags.Public | BindingFlags.Instance,
                [typeof(string), typeof(string).MakeByRefType()]);

            if (tryGetValue is null)
            {
                return null;
            }

            return name =>
            {
                var arguments = new object[] { name, null };

                try
                {
                    return tryGetValue.Invoke(headers, arguments) is true
                        ? arguments[1] as string
                        : null;
                }
                catch (Exception)
                {
                    return null;
                }
            };
        }
        catch (Exception)
        {
            return null;
        }
    }
}
