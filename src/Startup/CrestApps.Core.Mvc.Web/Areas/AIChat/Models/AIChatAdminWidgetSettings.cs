using System.Text.Json.Serialization;

namespace CrestApps.Core.Mvc.Web.Areas.AIChat.Models;

public sealed class AIChatAdminWidgetSettings
{
    public const string DefaultSecondaryColor = "#6c757d";

    public string ProfileId { get; set; }

    public string PrimaryColor { get; set; } = DefaultSecondaryColor;

    // Stored by name so the saved settings stay readable and survive a reordering of the enum.
    [JsonConverter(typeof(JsonStringEnumConverter<AIChatAdminWidgetDisplayMode>))]
    public AIChatAdminWidgetDisplayMode DisplayMode { get; set; } = AIChatAdminWidgetDisplayMode.Floating;

    public bool IsEnabled => !string.IsNullOrWhiteSpace(ProfileId);

    /// <summary>
    /// The value the widget script reads from <c>data-coreai-chat-widget-display-mode</c>.
    /// </summary>
    public string GetDisplayModeAttributeValue()
        => DisplayMode == AIChatAdminWidgetDisplayMode.Offcanvas ? "offcanvas" : "floating";
}
