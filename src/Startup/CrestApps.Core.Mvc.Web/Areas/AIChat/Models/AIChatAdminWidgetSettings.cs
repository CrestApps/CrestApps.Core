using System.Text.Json.Serialization;
using CrestApps.Core.AI.Chat.Models;

namespace CrestApps.Core.Mvc.Web.Areas.AIChat.Models;

public sealed class AIChatAdminWidgetSettings
{
    public const string DefaultSecondaryColor = "#6c757d";

    public string ProfileId { get; set; }

    public string PrimaryColor { get; set; } = DefaultSecondaryColor;

    // Stored by name so the saved settings stay readable and survive a reordering of the enum.
    [JsonConverter(typeof(JsonStringEnumConverter<AIChatAdminWidgetDisplayMode>))]
    public AIChatAdminWidgetDisplayMode DisplayMode { get; set; } = AIChatAdminWidgetDisplayMode.Floating;

    /// <summary>
    /// Gets or sets how many of the newest messages the widget loads at first. Older ones load as the user scrolls up.
    /// </summary>
    public int InitialMessageCount { get; set; } = AIChatSessionMessagePage.DefaultMessageCount;

    /// <summary>
    /// Gets or sets how many older messages the widget loads each time the user scrolls up.
    /// </summary>
    public int EarlierMessageCount { get; set; } = AIChatSessionMessagePage.DefaultEarlierMessageCount;

    public bool IsEnabled => !string.IsNullOrWhiteSpace(ProfileId);

    /// <summary>
    /// The value the widget script reads from <c>data-coreai-chat-widget-display-mode</c>.
    /// </summary>
    public string GetDisplayModeAttributeValue()
        => DisplayMode == AIChatAdminWidgetDisplayMode.Offcanvas ? "offcanvas" : "floating";

    /// <summary>
    /// The value the chat script reads from <c>data-coreai-chat-initial-message-count</c>. A number that was written to
    /// the settings file by hand and is out of range gives the default.
    /// </summary>
    public int GetInitialMessageCountAttributeValue()
        => IsValidMessageCount(InitialMessageCount) ? InitialMessageCount : AIChatSessionMessagePage.DefaultMessageCount;

    /// <summary>
    /// The value the chat script reads from <c>data-coreai-chat-earlier-message-count</c>. A number that was written to
    /// the settings file by hand and is out of range gives the default.
    /// </summary>
    public int GetEarlierMessageCountAttributeValue()
        => IsValidMessageCount(EarlierMessageCount) ? EarlierMessageCount : AIChatSessionMessagePage.DefaultEarlierMessageCount;

    /// <summary>
    /// Checks a number of messages to load, at first or as the user scrolls up.
    /// </summary>
    /// <param name="messageCount">The number of messages.</param>
    /// <returns><see langword="true"/> when the chat can load that many; otherwise, <see langword="false"/>.</returns>
    public static bool IsValidMessageCount(int messageCount)
        => messageCount is >= 1 and <= AIChatSessionMessagePage.MaxMessageCount;
}
