namespace CrestApps.Core.Mvc.Web.Areas.AIChat.Models;

/// <summary>
/// How the admin chat widget is shown on the page.
/// </summary>
public enum AIChatAdminWidgetDisplayMode
{
    /// <summary>
    /// A small window that floats above the page next to its toggle button. It can be dragged and resized.
    /// </summary>
    Floating,

    /// <summary>
    /// A full-height panel docked to the end of the screen, which leaves more room for the conversation. Its
    /// width can be dragged from the edge that faces the page.
    /// </summary>
    Offcanvas,
}
