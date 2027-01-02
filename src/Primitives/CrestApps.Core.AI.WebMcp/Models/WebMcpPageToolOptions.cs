namespace CrestApps.Core.AI.WebMcp.Models;

/// <summary>
/// The options of the page tools the AI chat calls in the user's browser tab.
/// </summary>
public sealed class WebMcpPageToolOptions
{
    /// <summary>
    /// Gets or sets how long the chat waits for the browser to answer a page tool call. The default is 60 seconds.
    /// </summary>
    /// <remarks>
    /// Setting a field that searches for its choices takes up to 55 seconds on a slow page. With a shorter timeout, the
    /// agent can be told that the page did not answer while the page still sets the field.
    /// </remarks>
    public TimeSpan ToolCallTimeout { get; set; } = TimeSpan.FromSeconds(60);
}
