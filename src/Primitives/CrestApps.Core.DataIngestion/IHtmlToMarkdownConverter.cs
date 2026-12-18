namespace CrestApps.Core.DataIngestion;

/// <summary>
/// Converts HTML into CommonMark and GitHub Flavored Markdown, for example to serve a Markdown copy of a
/// web page, to audit its content, or to hand its text to an AI model.
/// </summary>
/// <remarks>
/// The HTML is treated as untrusted. It is parsed, never executed, and only its readable content is kept:
/// scripts, styles, embedded objects, form controls and hidden elements are dropped, links and images are
/// limited to safe address schemes, and text is escaped so it cannot turn into Markdown or HTML markup.
/// Implementations are thread-safe.
/// </remarks>
public interface IHtmlToMarkdownConverter
{
    /// <summary>
    /// Converts an HTML document or fragment into Markdown.
    /// </summary>
    /// <param name="html">The HTML to convert. <see langword="null"/> or blank input gives an empty string.</param>
    /// <param name="options">The conversion options, or <see langword="null"/> for the defaults.</param>
    /// <returns>
    /// The Markdown, ending with a single newline, or an empty string when the HTML has no readable content.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <see cref="HtmlToMarkdownOptions.ContentSelector"/> or one of
    /// <see cref="HtmlToMarkdownOptions.RemoveSelectors"/> is not a valid CSS selector.
    /// </exception>
    string Convert(string html, HtmlToMarkdownOptions options = null);
}
