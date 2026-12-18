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
    /// Gets or sets how many messages the widget loads at a time: the newest ones when it opens, and as many older ones
    /// each time the user scrolls up.
    /// </summary>
    public int MessageCount { get; set; } = AIChatSessionMessagePage.DefaultMessageCount;

    public bool IsEnabled => !string.IsNullOrWhiteSpace(ProfileId);

    /// <summary>
    /// The value the widget script reads from <c>data-coreai-chat-widget-display-mode</c>.
    /// </summary>
    public string GetDisplayModeAttributeValue()
        => DisplayMode == AIChatAdminWidgetDisplayMode.Offcanvas ? "offcanvas" : "floating";

    /// <summary>
    /// The value the chat script reads from <c>data-coreai-chat-message-count</c>. A number that was written to the
    /// settings file by hand and is out of range gives the default.
    /// </summary>
    public int GetMessageCountAttributeValue()
        => IsValidMessageCount(MessageCount) ? MessageCount : AIChatSessionMessagePage.DefaultMessageCount;

    /// <summary>
    /// Checks a number of messages to load at a time.
    /// </summary>
    /// <param name="messageCount">The number of messages.</param>
    /// <returns><see langword="true"/> when the chat can load that many; otherwise, <see langword="false"/>.</returns>
    public static bool IsValidMessageCount(int messageCount)
        => messageCount is >= 1 and <= AIChatSessionMessagePage.MaxMessageCount;
}
