using AngleSharp.Dom;

namespace CrestApps.Core.DataIngestion;

/// <summary>
/// The node filters every reader of untrusted HTML in this package applies before it reads any text, so
/// the HTML reader and the Markdown converter agree on what is page content and what is not.
/// </summary>
internal static class HtmlContentFilter
{
    /// <summary>
    /// Elements whose content is never page text: executable, presentational, or embedded payloads. Their
    /// nodes (and everything inside them) are removed before any text is read, so nothing they carry can
    /// leak into the output.
    /// </summary>
    public const string NonContentSelector = "script, style, noscript, template, iframe, object, embed, svg, canvas, head";

    /// <summary>
    /// Removes every element matching <paramref name="selector"/> from <paramref name="root"/>.
    /// </summary>
    /// <param name="root">The document or element to clean.</param>
    /// <param name="selector">The CSS selector of the elements to remove.</param>
    public static void Remove(IParentNode root, string selector)
    {
        foreach (var node in root.QuerySelectorAll(selector).ToArray())
        {
            node.Remove();
        }
    }

    /// <summary>
    /// Removes the non-content elements listed in <see cref="NonContentSelector"/>.
    /// </summary>
    /// <param name="root">The document or element to clean.</param>
    public static void RemoveNonContent(IParentNode root)
    {
        Remove(root, NonContentSelector);
    }

    /// <summary>
    /// Tells whether an element is hidden from readers by its markup: the <c>hidden</c> attribute,
    /// <c>aria-hidden="true"</c>, an inline <c>display: none</c> or <c>visibility: hidden</c> style, or a
    /// <c>dialog</c> that is not open.
    /// </summary>
    /// <param name="element">The element to check.</param>
    /// <returns><see langword="true"/> when the element is hidden.</returns>
    public static bool IsHidden(IElement element)
    {
        if (element.HasAttribute("hidden"))
        {
            return true;
        }

        var ariaHidden = element.GetAttribute("aria-hidden");

        if (ariaHidden is not null && string.Equals(ariaHidden.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (element.LocalName == "dialog" && !element.HasAttribute("open"))
        {
            return true;
        }

        var style = element.GetAttribute("style");

        if (string.IsNullOrEmpty(style))
        {
            return false;
        }

        var compact = string.Concat(style.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();

        return compact.Contains("display:none", StringComparison.Ordinal) ||
            compact.Contains("visibility:hidden", StringComparison.Ordinal);
    }
}
