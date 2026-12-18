namespace CrestApps.Core.DataIngestion;

/// <summary>
/// Options for one <see cref="IHtmlToMarkdownConverter.Convert(string, HtmlToMarkdownOptions)"/> call.
/// </summary>
public sealed class HtmlToMarkdownOptions
{
    /// <summary>
    /// Gets or sets the absolute address of the page, used to resolve relative link and image addresses
    /// to absolute ones. When <see langword="null"/>, relative addresses are written as they are.
    /// </summary>
    public Uri BaseUri { get; set; }

    /// <summary>
    /// Gets or sets an optional CSS selector that picks the main content of the page, for example
    /// <c>main, article</c> or <c>.post-body</c>. Every matching element that is not inside another match is
    /// converted, in document order. When <see langword="null"/>, or when the selector matches nothing, the
    /// first <c>main</c> or <c>[role=main]</c> element is used, then the top-level <c>article</c> elements,
    /// then the whole body.
    /// </summary>
    /// <remarks>
    /// An invalid selector makes the conversion throw an <see cref="ArgumentException"/>.
    /// </remarks>
    public string ContentSelector { get; set; }

    /// <summary>
    /// Gets or sets whether images are written as Markdown images. When <see langword="false"/>, an image
    /// is dropped, except inside a link, where its alternative text stays as the link text. Defaults to
    /// <see langword="true"/>.
    /// </summary>
    public bool IncludeImages { get; set; } = true;

    /// <summary>
    /// Gets or sets whether simple tables are written as GitHub Flavored Markdown pipe tables. When
    /// <see langword="false"/>, every table is written as text, one paragraph per row. Tables that merge
    /// cells or nest other tables are always written as text. Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeTables { get; set; } = true;

    /// <summary>
    /// Gets or sets extra CSS selectors of elements to drop before converting, for example <c>nav</c>,
    /// <c>footer</c>, <c>form</c> or <c>.cookie-banner</c>. Scripts, styles, embedded objects, form controls
    /// and hidden elements are always dropped.
    /// </summary>
    /// <remarks>
    /// An invalid selector makes the conversion throw an <see cref="ArgumentException"/>.
    /// </remarks>
    public IList<string> RemoveSelectors { get; set; } = [];
}
