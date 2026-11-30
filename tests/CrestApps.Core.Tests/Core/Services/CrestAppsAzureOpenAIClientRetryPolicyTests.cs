using CrestApps.Core.AI.OpenAI.Azure.Models;
using CrestApps.Core.AI.OpenAI.Azure.Services;
using CrestApps.Core.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class CrestAppsAzureOpenAIClientRetryPolicyTests
{
    [Theory]
    [InlineData("retry-after-ms", "1500", 1500)]
    [InlineData("x-ms-retry-after-ms", "2500", 2500)]
    [InlineData("Retry-After", "6", 6000)]
    public void ComputeDelay_WhenResponseHasRetryAfterHeader_UsesServerDelay(string headerName, string value, int expectedMilliseconds)
    {
        var policy = CreatePolicy(maxRetryDelay: TimeSpan.FromSeconds(32));

        var delay = policy.ComputeDelay(new TestPipelineResponse(429, (headerName, value)), tryCount: 1);

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), delay);
    }

    [Fact]
    public void ComputeDelay_WhenRetryAfterIsLongerThanMaximum_CapsToMaximum()
    {
        var policy = CreatePolicy(maxRetryDelay: TimeSpan.FromSeconds(10));

        var delay = policy.ComputeDelay(new TestPipelineResponse(429, ("Retry-After", "60")), tryCount: 1);

        Assert.Equal(TimeSpan.FromSeconds(10), delay);
    }

    [Fact]
    public void ComputeDelay_WhenRetryAfterIsShorterThanBackoff_DoesNotWaitForBackoff()
    {
        var policy = CreatePolicy(baseDelay: TimeSpan.FromSeconds(8), maxRetryDelay: TimeSpan.FromSeconds(32));

        var delay = policy.ComputeDelay(new TestPipelineResponse(429, ("retry-after-ms", "100")), tryCount: 3);

        Assert.Equal(TimeSpan.FromMilliseconds(100), delay);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    public void ComputeDelay_WhenNoRetryAfterHeader_UsesExponentialBackoff(int tryCount, int expectedSeconds)
    {
        var policy = CreatePolicy(maxRetryDelay: TimeSpan.FromSeconds(32));

        var delay = policy.ComputeDelay(new TestPipelineResponse(500), tryCount);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    [Fact]
    public void ComputeDelay_WhenNoResponse_UsesBackoffCappedByMaximum()
    {
        var policy = CreatePolicy(maxRetryDelay: TimeSpan.FromSeconds(3));

        var delay = policy.ComputeDelay(null, tryCount: 5);

        Assert.Equal(TimeSpan.FromSeconds(3), delay);
    }

    [Fact]
    public void AzureClientOptions_NetworkTimeout_DefaultsToSdkDefault()
    {
        Assert.Null(new AzureClientOptions().NetworkTimeout);
    }

    private static CrestAppsAzureOpenAIClientRetryPolicy CreatePolicy(TimeSpan? baseDelay = null, TimeSpan? maxRetryDelay = null)
    {
        return new CrestAppsAzureOpenAIClientRetryPolicy(
            maxRetries: 3,
            baseDelay ?? TimeSpan.FromSeconds(1),
            AzureRetryBackoffType.Exponential,
            useJitter: false,
            maxRetryDelay,
            enableLogging: false,
            NullLoggerFactory.Instance);
    }
}
