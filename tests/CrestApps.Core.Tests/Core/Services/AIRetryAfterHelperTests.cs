using System.ClientModel;
using System.Net;
using CrestApps.Core.AI.Resilience;
using CrestApps.Core.Tests.Support;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class AIRetryAfterHelperTests
{
    private static readonly DateTimeOffset _now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("retry-after-ms", "1500", 1500)]
    [InlineData("x-ms-retry-after-ms", "250", 250)]
    [InlineData("Retry-After", "7", 7000)]
    [InlineData("Retry-After", "0", 0)]
    public void TryGetRetryAfter_WhenHeaderIsPresent_ReturnsDelay(string headerName, string value, int expectedMilliseconds)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [headerName] = value };

        var found = AIRetryAfterHelper.TryGetRetryAfter(name => headers.GetValueOrDefault(name), new FixedTimeProvider(_now), out var delay);

        Assert.True(found);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), delay);
    }

    [Fact]
    public void TryGetRetryAfter_WhenMillisecondAndSecondHeadersArePresent_PrefersMilliseconds()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Retry-After"] = "10",
            ["x-ms-retry-after-ms"] = "900",
            ["retry-after-ms"] = "400",
        };

        var found = AIRetryAfterHelper.TryGetRetryAfter(name => headers.GetValueOrDefault(name), new FixedTimeProvider(_now), out var delay);

        Assert.True(found);
        Assert.Equal(TimeSpan.FromMilliseconds(400), delay);
    }

    [Fact]
    public void TryGetRetryAfter_WhenRetryAfterIsHttpDate_ReturnsTimeUntilThatDate()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Retry-After"] = _now.AddSeconds(12).ToString("r"),
        };

        var found = AIRetryAfterHelper.TryGetRetryAfter(name => headers.GetValueOrDefault(name), new FixedTimeProvider(_now), out var delay);

        Assert.True(found);
        Assert.Equal(TimeSpan.FromSeconds(12), delay);
    }

    [Fact]
    public void TryGetRetryAfter_WhenHttpDateIsInThePast_ReturnsZero()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Retry-After"] = _now.AddSeconds(-30).ToString("r"),
        };

        var found = AIRetryAfterHelper.TryGetRetryAfter(name => headers.GetValueOrDefault(name), new FixedTimeProvider(_now), out var delay);

        Assert.True(found);
        Assert.Equal(TimeSpan.Zero, delay);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("-5")]
    public void TryGetRetryAfter_WhenHeaderIsMissingOrInvalid_ReturnsFalse(string value)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Retry-After"] = value,
            ["retry-after-ms"] = value,
        };

        var found = AIRetryAfterHelper.TryGetRetryAfter(name => headers.GetValueOrDefault(name), new FixedTimeProvider(_now), out _);

        Assert.False(found);
    }

    [Fact]
    public void TryGetRetryAfter_WhenClientResultExceptionHasRetryAfter_ReturnsDelay()
    {
        var exception = new ClientResultException(new TestPipelineResponse(429, ("Retry-After", "6")));

        var found = AIRetryAfterHelper.TryGetRetryAfter(exception, new FixedTimeProvider(_now), out var delay);

        Assert.True(found);
        Assert.Equal(TimeSpan.FromSeconds(6), delay);
    }

    [Fact]
    public void TryGetRetryAfter_WhenClientResultExceptionIsInner_ReturnsDelay()
    {
        var inner = new ClientResultException(new TestPipelineResponse(429, ("retry-after-ms", "1200")));
        var exception = new InvalidOperationException("Wrapped.", inner);

        var found = AIRetryAfterHelper.TryGetRetryAfter(exception, new FixedTimeProvider(_now), out var delay);

        Assert.True(found);
        Assert.Equal(TimeSpan.FromMilliseconds(1200), delay);
    }

    [Fact]
    public void TryGetRetryAfter_WhenExceptionHasNoResponseHeaders_ReturnsFalse()
    {
        var exception = new HttpRequestException("Too many requests.", null, HttpStatusCode.TooManyRequests);

        Assert.False(AIRetryAfterHelper.TryGetRetryAfter(exception, new FixedTimeProvider(_now), out _));
        Assert.False(AIRetryAfterHelper.TryGetRetryAfter((Exception)null, new FixedTimeProvider(_now), out _));
    }

    [Theory]
    [InlineData(10, 4, 4)]
    [InlineData(3, 4, 3)]
    [InlineData(-1, 4, 0)]
    public void Cap_LimitsDelayToMaximum(int delaySeconds, int maxSeconds, int expectedSeconds)
    {
        var result = AIRetryAfterHelper.Cap(TimeSpan.FromSeconds(delaySeconds), TimeSpan.FromSeconds(maxSeconds));

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), result);
    }

    [Fact]
    public void Cap_WhenNoMaximum_ReturnsDelay()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), AIRetryAfterHelper.Cap(TimeSpan.FromMinutes(5), null));
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public FixedTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return _utcNow;
        }
    }
}
