using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace CrestApps.Core.DataIngestion;

/// <summary>
/// The default <see cref="IHtmlToMarkdownConverter"/>. It parses the HTML with a standards-compliant HTML5
/// parser (AngleSharp), which never runs scripts, drops everything that is not readable content, and writes
/// the rest as CommonMark with the GitHub Flavored Markdown table and strikethrough extensions.
/// </summary>
/// <remarks>
/// The converter keeps no state between calls, so one instance can be shared: use <see cref="Default"/>,
/// create one with <c>new()</c>, or register it with
/// <see cref="ServiceCollectionExtensions.AddCoreHtmlToMarkdownConverter"/>.
/// </remarks>
public sealed class HtmlToMarkdownConverter : IHtmlToMarkdownConverter
{
    // Elements that are never readable content, on top of the shared non-content elements: form controls
    // and media players, whose children are fallback text for browsers that cannot play them.
    private const string AlwaysRemovedSelector =
        HtmlContentFilter.NonContentSelector + ", input, button, select, textarea, datalist, output, audio, video, source, track, map";

    private const string MainContentSelector = "main, [role=main]";

    /// <summary>
    /// Gets a shared converter instance for callers that do not use dependency injection.
    /// </summary>
    public static HtmlToMarkdownConverter Default { get; } = new();

    /// <inheritdoc/>
    public string Convert(string html, HtmlToMarkdownOptions options = null)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        options ??= new HtmlToMarkdownOptions();

        var parser = new HtmlParser();
        using var document = parser.ParseDocument(html);

        HtmlContentFilter.Remove(document, AlwaysRemovedSelector);

        if (options.RemoveSelectors is not null)
        {
            foreach (var selector in options.RemoveSelectors)
            {
                if (string.IsNullOrWhiteSpace(selector))
                {
                    continue;
                }

                HtmlContentFilter.Remove(document, ValidateSelector(document, selector, nameof(HtmlToMarkdownOptions.RemoveSelectors)));
            }
        }

        // Pages that reveal themselves with a script hide the html or body element until it runs; the
        // content is still the page, so only elements inside the body are checked.
        foreach (var element in document.All.ToArray())
        {
            if (element.LocalName is not ("html" or "body") && HtmlContentFilter.IsHidden(element))
            {
                element.Remove();
            }
        }

        var roots = SelectContentRoots(document, options.ContentSelector);

        if (roots.Count == 0)
        {
            return string.Empty;
        }

        return new HtmlMarkdownRenderer(options).Render(document, roots);
    }

    /// <summary>
    /// Picks the elements whose content is converted: the top-level matches of the content selector, else the
    /// first <c>main</c> or <c>[role=main]</c> element, else the top-level <c>article</c> elements, else the body.
    /// </summary>
    /// <param name="document">The cleaned document.</param>
    /// <param name="contentSelector">The optional content selector.</param>
    /// <returns>The content roots in document order.</returns>
    private static List<IElement> SelectContentRoots(IDocument document, string contentSelector)
    {
        if (!string.IsNullOrWhiteSpace(contentSelector))
        {
            var selector = ValidateSelector(document, contentSelector, nameof(HtmlToMarkdownOptions.ContentSelector));
            var matches = TopLevel(document.QuerySelectorAll(selector));

            if (matches.Count > 0)
            {
                return matches;
            }
        }

        var main = document.QuerySelector(MainContentSelector);

        if (main is not null)
        {
            return [main];
        }

        var articles = TopLevel(document.QuerySelectorAll("article"));

        if (articles.Count > 0)
        {
            return articles;
        }

        var root = document.Body ?? document.DocumentElement;

        return root is null
            ? []
            : [root];
    }

    /// <summary>
    /// Keeps the matches that are not inside another match, so nested matches are not written twice.
    /// </summary>
    /// <param name="matches">The matches in document order.</param>
    /// <returns>The top-level matches.</returns>
    private static List<IElement> TopLevel(IEnumerable<IElement> matches)
    {
        var result = new List<IElement>();

        foreach (var match in matches)
        {
            if (!result.Any(kept => kept.Contains(match)))
            {
                result.Add(match);
            }
        }

        return result;
    }

    /// <summary>
    /// Checks that a selector from the options is valid CSS.
    /// </summary>
    /// <param name="document">The document to query.</param>
    /// <param name="selector">The selector.</param>
    /// <param name="optionName">The option the selector comes from, reported in the exception.</param>
    /// <returns>The selector.</returns>
    /// <exception cref="ArgumentException">The selector is not valid.</exception>
    private static string ValidateSelector(IDocument document, string selector, string optionName)
    {
        try
        {
            document.QuerySelector(selector);
        }
        catch (DomException exception)
        {
            throw new ArgumentException($"'{selector}' is not a valid CSS selector.", optionName, exception);
        }

        return selector;
    }
}
