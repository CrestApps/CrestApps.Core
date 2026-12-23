using System.Text.Json;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Security;

namespace CrestApps.Core.Tests.Framework.AI.Security;

/// <summary>
/// Verifies that settings stored with <see cref="ExtensibleEntityJsonOptions"/>, whose serializer fills the objects that
/// are already there, read back the lists that were saved and not those on top of the defaults.
/// </summary>
public sealed class StoredRateLimitTiersTests
{
    [Fact]
    public void SavedTiers_AreReadBackAsSaved()
    {
        var saved = new PromptSecurityOptions
        {
            AnonymousMessageRateLimitTiers = [new() { Limit = 7, Window = TimeSpan.FromSeconds(45) }],
            AnonymousSessionStartRateLimitTiers = [new() { Limit = 3, Window = TimeSpan.FromMinutes(2) }],
        };

        // Saved twice: each save used to add the defaults again.
        var read = RoundTrip(RoundTrip(saved));

        var messageTier = Assert.Single(read.AnonymousMessageRateLimitTiers);
        Assert.Equal((7, TimeSpan.FromSeconds(45)), (messageTier.Limit, messageTier.Window));
        var sessionTier = Assert.Single(read.AnonymousSessionStartRateLimitTiers);
        Assert.Equal((3, TimeSpan.FromMinutes(2)), (sessionTier.Limit, sessionTier.Window));
    }

    [Fact]
    public void DefaultTiers_AreNotRepeated()
    {
        var read = RoundTrip(new PromptSecurityOptions());

        Assert.Equal(4, read.AnonymousMessageRateLimitTiers.Count);
        Assert.Equal(4, read.AnonymousSessionStartRateLimitTiers.Count);
    }

    [Fact]
    public void EmptiedTiers_StayEmpty()
    {
        var read = RoundTrip(new PromptSecurityOptions
        {
            AnonymousMessageRateLimitTiers = [],
            AnonymousSessionStartRateLimitTiers = [],
        });

        Assert.Empty(read.AnonymousMessageRateLimitTiers);
        Assert.Empty(read.AnonymousSessionStartRateLimitTiers);
    }

    [Fact]
    public void SettingsSavedWithoutTiers_KeepTheDefaults()
    {
        var read = JsonSerializer.Deserialize<PromptSecurityOptions>("{}", ExtensibleEntityJsonOptions.CreateDefaultSerializerOptions());

        Assert.Equal(4, read.AnonymousMessageRateLimitTiers.Count);
        Assert.Equal(4, read.AnonymousSessionStartRateLimitTiers.Count);
    }

    /// <summary>
    /// Verifies that the scopes of the Copilot settings, the other stored list with defaults, are read back as saved: an
    /// array is never filled.
    /// </summary>
    [Fact]
    public void SavedCopilotScopes_AreReadBackAsSaved()
    {
        Assert.Equal(["repo"], RoundTrip(new CopilotSettings { Scopes = ["repo"] }).Scopes);
        Assert.Empty(RoundTrip(new CopilotSettings { Scopes = [] }).Scopes);
    }

    private static T RoundTrip<T>(T value)
    {
        var options = ExtensibleEntityJsonOptions.CreateDefaultSerializerOptions();

        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, options), options);
    }
}
