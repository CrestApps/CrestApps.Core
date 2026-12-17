using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;

namespace CrestApps.Core.DataIngestion;

/// <summary>
/// Writes one cleaned HTML document as Markdown. An instance serves a single conversion and is not shared
/// between threads; <see cref="HtmlToMarkdownConverter"/> creates one per call.
/// </summary>
/// <remarks>
/// Content is written as a list of blocks (paragraphs, headings, lists, quotes, code blocks, tables) that
/// are separated by one blank line. Inline content is assembled with sentinel characters for line breaks and
/// emphasis, which are resolved once a whole run of inline content is known, so whitespace collapses across
/// element boundaries the way a browser collapses it.
/// </remarks>
internal sealed partial class HtmlMarkdownRenderer
{
    // Untrusted pages can nest elements without limit. Content deeper than this is written as plain text,
    // so a hostile page cannot exhaust the stack.
    private const int MaxDepth = 200;

    private static readonly FrozenSet<string> _blockElements = FrozenSet.ToFrozenSet(
    [
        "address", "article", "aside", "blockquote", "body", "caption", "center", "dd", "details", "dialog", "dir",
        "div", "dl", "dt", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hgroup", "hr", "html", "legend", "li", "main", "menu", "nav", "ol", "p", "pre", "search", "section",
        "summary", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "ul",
    ]);

    private static readonly string _blockSelector = string.Join(", ", _blockElements);

    private static readonly FrozenSet<string> _linkSchemes = FrozenSet.ToFrozenSet(["http", "https", "mailto", "tel"]);

    private static readonly FrozenSet<string> _imageSchemes = FrozenSet.ToFrozenSet(["http", "https"]);

    // The C0 control characters and the space, which browsers trim from both ends of an address.
    private static readonly char[] _urlTrimCharacters = Enumerable.Range(0, 33).Select(c => (char)c).ToArray();

    private readonly HtmlToMarkdownOptions _options;
    private readonly HashSet<IElement> _blockContainers = [];
    private int _depth;
    private int _strongDepth;
    private int _emphasisDepth;
    private int _strikeDepth;
    private int _linkDepth;

    /// <summary>
    /// Initializes a new instance of the <see cref="HtmlMarkdownRenderer"/> class.
    /// </summary>
    /// <param name="options">The conversion options.</param>
    public HtmlMarkdownRenderer(HtmlToMarkdownOptions options)
    {
        _options = options;
    }

    /// <summary>
    /// Writes the content roots of a cleaned document as Markdown.
    /// </summary>
    /// <param name="document">The cleaned document.</param>
    /// <param name="roots">The elements whose content is written, in document order.</param>
    /// <returns>The Markdown, ending with a single newline, or an empty string.</returns>
    public string Render(IDocument document, IReadOnlyList<IElement> roots)
    {
        IndexBlockContainers(document);

        var blocks = new List<string>();

        foreach (var root in roots)
        {
            RenderBlock(root, blocks);
        }

        return blocks.Count == 0
            ? string.Empty
            : string.Join("\n\n", blocks) + "\n";
    }

    /// <summary>
    /// Marks the ancestors of every block element once, so telling whether an inline element (a link around a card, a
    /// span around paragraphs) wraps blocks and must be laid out as a block takes constant time.
    /// </summary>
    /// <param name="document">The cleaned document.</param>
    private void IndexBlockContainers(IDocument document)
    {
        foreach (var block in document.QuerySelectorAll(_blockSelector))
        {
            for (var parent = block.ParentElement; parent is not null; parent = parent.ParentElement)
            {
                if (!_blockContainers.Add(parent))
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Tells whether an element is laid out as a block: a block element, or an inline element that wraps blocks.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <returns><see langword="true"/> when the element is laid out as a block.</returns>
    private bool IsBlockLike(IElement element)
    {
        return _blockElements.Contains(element.LocalName) || _blockContainers.Contains(element);
    }

    /// <summary>
    /// Writes an element laid out as a block.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <param name="blocks">The blocks written so far, which receive the element's blocks.</param>
    private void RenderBlock(IElement element, List<string> blocks)
    {
        if (++_depth > MaxDepth)
        {
            AddParagraph(blocks, MarkdownText.EscapeText(element.TextContent));
            _depth--;

            return;
        }

        try
        {
            switch (element.LocalName)
            {
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                    RenderHeading(element, element.LocalName[1] - '0', blocks);
                    break;

                case "ul":
                case "ol":
                case "menu":
                case "dir":
                    RenderList(element, blocks);
                    break;

                case "blockquote":
                    RenderBlockquote(element, blocks);
                    break;

                case "pre":
                    RenderPre(element, blocks);
                    break;

                case "hr":
                    blocks.Add("---");
                    break;

                case "table":
                    RenderTable(element, blocks);
                    break;

                case "dl":
                    RenderDefinitionList(element, blocks);
                    break;

                case "figure":
                    RenderFigure(element, blocks);
                    break;

                case "figcaption":
                    RenderCaption(element, blocks);
                    break;

                case "a" when IsBlockLike(element):
                    RenderBlockLink(element, blocks);
                    break;

                default:
                    if (IsBlockLike(element))
                    {
                        RenderChildren(element, blocks);
                    }
                    else
                    {
                        AddParagraph(blocks, RenderInline(element));
                    }

                    break;
            }
        }
        finally
        {
            _depth--;
        }
    }

    /// <summary>
    /// Lays out the children of a block: runs of inline content become paragraphs, block children become their own
    /// blocks.
    /// </summary>
    /// <param name="parent">The block whose children are written.</param>
    /// <param name="blocks">The blocks written so far.</param>
    /// <param name="skipCaptions">Whether <c>figcaption</c> children are left out, for a figure that writes them
    /// last.</param>
    private void RenderChildren(INode parent, List<string> blocks, bool skipCaptions = false)
    {
        var inline = new StringBuilder();

        foreach (var child in parent.ChildNodes)
        {
            if (child is IText text)
            {
                inline.Append(MarkdownText.EscapeText(text.Data));

                continue;
            }

            if (child is not IElement element)
            {
                continue;
            }

            if (skipCaptions && element.LocalName == "figcaption")
            {
                continue;
            }

            if (IsBlockLike(element))
            {
                AddParagraph(blocks, inline.ToString());
                inline.Clear();
                RenderBlock(element, blocks);
            }
            else
            {
                inline.Append(RenderInline(element));
            }
        }

        AddParagraph(blocks, inline.ToString());
    }

    /// <summary>
    /// Finishes a run of inline content and adds it as a paragraph unless it is empty.
    /// </summary>
    /// <param name="blocks">The blocks written so far.</param>
    /// <param name="inline">The assembled inline content.</param>
    private static void AddParagraph(List<string> blocks, string inline)
    {
        var text = FinishInline(inline, singleLine: false);

        if (text.Length > 0)
        {
            blocks.Add(text);
        }
    }

    /// <summary>
    /// Writes the children of a block into a new list of blocks.
    /// </summary>
    /// <param name="parent">The block whose children are written.</param>
    /// <returns>The blocks.</returns>
    private List<string> RenderChildBlocks(INode parent)
    {
        var blocks = new List<string>();
        RenderChildren(parent, blocks);

        return blocks;
    }

    /// <summary>
    /// Writes a heading as an ATX heading on a single line.
    /// </summary>
    /// <param name="element">The heading element.</param>
    /// <param name="level">The heading level, from 1 to 6.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderHeading(IElement element, int level, List<string> blocks)
    {
        var text = MarkdownText.EscapeHeadingEnd(FinishInline(RenderInlineChildren(element), singleLine: true));

        if (text.Length > 0)
        {
            blocks.Add(new string('#', level) + " " + text);
        }
    }

    /// <summary>
    /// Writes a quote, prefixing every line of its blocks with <c>&gt;</c>.
    /// </summary>
    /// <param name="element">The quote element.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderBlockquote(IElement element, List<string> blocks)
    {
        var inner = RenderChildBlocks(element);

        if (inner.Count == 0)
        {
            return;
        }

        var lines = string.Join("\n\n", inner).Split('\n');

        blocks.Add(string.Join("\n", lines.Select(line => line.Length == 0 ? ">" : "> " + line)));
    }

    /// <summary>
    /// Writes an ordered or unordered list, numbering ordered items from the <c>start</c> and <c>value</c> attributes
    /// and indenting each item's content by the width of its marker.
    /// </summary>
    /// <param name="element">The list element.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderList(IElement element, List<string> blocks)
    {
        var ordered = element.LocalName == "ol";
        var number = ordered
            ? ParseListNumber(element.GetAttribute("start")) ?? 1
            : 0;
        var items = new List<(string Marker, List<string> Blocks)>();

        foreach (var child in element.ChildNodes)
        {
            if (child is IText text)
            {
                // Loose text directly inside a list is invalid, but browsers show it, so it is kept as an item.
                var loose = FinishInline(MarkdownText.EscapeText(text.Data), singleLine: false);

                if (loose.Length > 0)
                {
                    items.Add((NextMarker(ordered, ref number), [loose]));
                }

                continue;
            }

            if (child is not IElement item)
            {
                continue;
            }

            // A list placed directly inside a list (instead of inside an item) belongs to the item before it.
            if (item.LocalName is "ul" or "ol" or "menu" or "dir" && items.Count > 0)
            {
                RenderBlock(item, items[^1].Blocks);

                continue;
            }

            var itemBlocks = new List<string>();

            if (item.LocalName == "li")
            {
                RenderChildren(item, itemBlocks);
            }
            else
            {
                RenderBlock(item, itemBlocks);
            }

            if (itemBlocks.Count == 0)
            {
                continue;
            }

            if (ordered && item.LocalName == "li" && ParseListNumber(item.GetAttribute("value")) is int value)
            {
                number = value;
            }

            items.Add((NextMarker(ordered, ref number), itemBlocks));
        }

        if (items.Count == 0)
        {
            return;
        }

        var list = new StringBuilder();

        foreach (var (marker, itemBlocks) in items)
        {
            if (list.Length > 0)
            {
                list.Append('\n');
            }

            AppendPrefixed(list, JoinItemBlocks(itemBlocks), marker + " ", new string(' ', marker.Length + 1));
        }

        blocks.Add(list.ToString());
    }

    /// <summary>
    /// Gives the marker of the next list item.
    /// </summary>
    /// <param name="ordered">Whether the list is ordered.</param>
    /// <param name="number">The number of the next ordered item, advanced by one.</param>
    /// <returns><c>-</c> for an unordered list, the number and a period for an ordered one.</returns>
    private static string NextMarker(bool ordered, ref int number)
    {
        if (!ordered)
        {
            return "-";
        }

        var marker = number.ToString(CultureInfo.InvariantCulture) + ".";

        if (number < 999_999_999)
        {
            number++;
        }

        return marker;
    }

    /// <summary>
    /// Reads a list number attribute, limited to the nine digits CommonMark allows and to zero or more.
    /// </summary>
    /// <param name="value">The attribute value.</param>
    /// <returns>The number, or <see langword="null"/> when the value is not a number.</returns>
    private static int? ParseListNumber(string value)
    {
        if (!int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        // CommonMark list numbers have at most nine digits and cannot be negative.
        return Math.Clamp(number, 0, 999_999_999);
    }

    /// <summary>
    /// Joins the blocks of a list item: a nested list follows the item's text on the next line, any other block is a
    /// new paragraph.
    /// </summary>
    /// <param name="blocks">The item's blocks.</param>
    /// <returns>The item's content.</returns>
    private static string JoinItemBlocks(List<string> blocks)
    {
        var builder = new StringBuilder();

        for (var i = 0; i < blocks.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(ListBlockRegex().IsMatch(blocks[i]) ? "\n" : "\n\n");
            }

            builder.Append(blocks[i]);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Appends content with a prefix on its first line and an indent on its other non-empty lines.
    /// </summary>
    /// <param name="builder">The builder to append to.</param>
    /// <param name="content">The content.</param>
    /// <param name="firstPrefix">The prefix of the first line, such as a list marker.</param>
    /// <param name="indent">The indent of the other lines.</param>
    private static void AppendPrefixed(StringBuilder builder, string content, string firstPrefix, string indent)
    {
        var lines = content.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                builder.Append('\n');
            }

            if (i == 0)
            {
                builder.Append(firstPrefix);
            }
            else if (lines[i].Length > 0)
            {
                builder.Append(indent);
            }

            builder.Append(lines[i]);
        }
    }

    /// <summary>
    /// Writes preformatted text as a fenced code block, with the language from a <c>language-</c> or <c>lang-</c>
    /// class on the <c>pre</c> or its <c>code</c> child.
    /// </summary>
    /// <param name="element">The <c>pre</c> element.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private static void RenderPre(IElement element, List<string> blocks)
    {
        var language = MarkdownText.GetCodeLanguage(element.GetAttribute("class"));

        if (language is null)
        {
            var code = element.Children.FirstOrDefault(child => child.LocalName == "code");

            language = MarkdownText.GetCodeLanguage(code?.GetAttribute("class"));
        }

        var block = MarkdownText.CodeBlock(ReadPreformattedText(element), language);

        if (block is not null)
        {
            blocks.Add(block);
        }
    }

    /// <summary>
    /// Reads preformatted text with its whitespace and line breaks intact. The walk is iterative, so deeply nested
    /// markup inside a code block cannot exhaust the stack.
    /// </summary>
    /// <param name="element">The <c>pre</c> element.</param>
    /// <returns>The text.</returns>
    private static string ReadPreformattedText(IElement element)
    {
        var builder = new StringBuilder();
        var stack = new Stack<INode>();

        for (var i = element.ChildNodes.Length - 1; i >= 0; i--)
        {
            stack.Push(element.ChildNodes[i]);
        }

        while (stack.Count > 0)
        {
            var node = stack.Pop();

            if (node is IText text)
            {
                builder.Append(text.Data);

                continue;
            }

            if (node is not IElement child)
            {
                continue;
            }

            if (child.LocalName == "br")
            {
                builder.Append('\n');

                continue;
            }

            for (var i = child.ChildNodes.Length - 1; i >= 0; i--)
            {
                stack.Push(child.ChildNodes[i]);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Writes a definition list as groups of bold terms, each followed by its definitions on lines starting with <c>:
    /// </c>.
    /// </summary>
    /// <param name="element">The <c>dl</c> element.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderDefinitionList(IElement element, List<string> blocks)
    {
        var groups = new List<List<string>>();
        List<string> group = null;
        var lastWasDefinition = false;

        foreach (var item in EnumerateDefinitionItems(element))
        {
            if (item.LocalName == "dt")
            {
                _strongDepth++;
                var term = FinishInline(RenderInlineChildren(item), singleLine: true);
                _strongDepth--;

                if (term.Length == 0)
                {
                    continue;
                }

                if (group is null || lastWasDefinition)
                {
                    group = [];
                    groups.Add(group);
                }

                group.Add("**" + term + "**");
                lastWasDefinition = false;

                continue;
            }

            var definition = RenderChildBlocks(item);

            if (definition.Count == 0)
            {
                continue;
            }

            if (group is null)
            {
                group = [];
                groups.Add(group);
            }

            var builder = new StringBuilder();
            AppendPrefixed(builder, string.Join("\n\n", definition), ": ", "  ");
            group.Add(builder.ToString());
            lastWasDefinition = true;
        }

        foreach (var lines in groups)
        {
            blocks.Add(string.Join("\n", lines));
        }
    }

    /// <summary>
    /// Lists the terms and definitions of a definition list, including the ones a <c>div</c> groups, as HTML allows.
    /// </summary>
    /// <param name="list">The <c>dl</c> element.</param>
    /// <returns>The <c>dt</c> and <c>dd</c> elements in document order.</returns>
    private static IEnumerable<IElement> EnumerateDefinitionItems(IElement list)
    {
        foreach (var child in list.Children)
        {
            if (child.LocalName is "dt" or "dd")
            {
                yield return child;
            }
            else if (child.LocalName == "div")
            {
                foreach (var nested in child.Children.Where(nested => nested.LocalName is "dt" or "dd"))
                {
                    yield return nested;
                }
            }
        }
    }

    /// <summary>
    /// Writes a figure's content, then its captions.
    /// </summary>
    /// <param name="element">The <c>figure</c> element.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderFigure(IElement element, List<string> blocks)
    {
        RenderChildren(element, blocks, skipCaptions: true);

        foreach (var caption in element.Children.Where(child => child.LocalName == "figcaption"))
        {
            RenderCaption(caption, blocks);
        }
    }

    /// <summary>
    /// Writes a figure caption as an italic paragraph.
    /// </summary>
    /// <param name="element">The <c>figcaption</c> element.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderCaption(IElement element, List<string> blocks)
    {
        _emphasisDepth++;
        var caption = FinishInline(RenderInlineChildren(element), singleLine: true);
        _emphasisDepth--;

        if (caption.Length > 0)
        {
            blocks.Add("_" + caption + "_");
        }
    }

    /// <summary>
    /// Writes a link around blocks (a card with a heading and a summary). The address goes on its first heading or
    /// single-line paragraph, which is what a reader would click.
    /// </summary>
    /// <param name="element">The <c>a</c> element.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderBlockLink(IElement element, List<string> blocks)
    {
        var inner = RenderChildBlocks(element);
        var url = ResolveUrl(element.GetAttribute("href"), _linkSchemes, isLink: true);

        if (url is not null && inner.Count > 0 && !inner[0].Contains('\n'))
        {
            var destination = "(" + url + MarkdownText.LinkTitle(element.GetAttribute("title")) + ")";
            var heading = HeadingBlockRegex().Match(inner[0]);

            if (heading.Success)
            {
                inner[0] = heading.Groups[1].Value + " [" + heading.Groups[2].Value + "]" + destination;
            }
            else if (!StructuralBlockRegex().IsMatch(inner[0]))
            {
                inner[0] = "[" + inner[0] + "]" + destination;
            }
        }

        blocks.AddRange(inner);
    }

    /// <summary>
    /// Writes a table: its caption, then a pipe table when the table is simple and tables are included, else its rows
    /// as text.
    /// </summary>
    /// <param name="element">The <c>table</c> element.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderTable(IElement element, List<string> blocks)
    {
        if (element is not IHtmlTableElement table || table.Rows.Length == 0)
        {
            RenderChildren(element, blocks);

            return;
        }

        if (table.Caption is not null)
        {
            RenderChildren(table.Caption, blocks);
        }

        if (_options.IncludeTables && IsSimpleTable(table))
        {
            RenderPipeTable(table, blocks);
        }
        else
        {
            RenderTableAsText(table, blocks);
        }
    }

    /// <summary>
    /// Tells whether a table fits a pipe table: no merged cells, no nested table, and at least two columns, since a
    /// one-column table is almost always laid out for looks rather than data.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <returns><see langword="true"/> when the table can be written as a pipe table.</returns>
    private static bool IsSimpleTable(IHtmlTableElement table)
    {
        if (table.QuerySelector("table") is not null)
        {
            return false;
        }

        var columns = 0;

        foreach (var row in table.Rows)
        {
            foreach (var cell in row.Cells)
            {
                if (cell.RowSpan > 1 || cell.ColumnSpan > 1)
                {
                    return false;
                }
            }

            columns = Math.Max(columns, row.Cells.Length);
        }

        // A one-column table is almost always laid out for looks rather than data.
        return columns >= 2;
    }

    /// <summary>
    /// Writes a GitHub Flavored Markdown pipe table, with the first head row (or the first row) as its header.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderPipeTable(IHtmlTableElement table, List<string> blocks)
    {
        var rows = table.Rows.ToList();
        var header = table.Head is { Rows.Length: > 0 } head
            ? head.Rows[0]
            : rows[0];

        rows.Remove(header);

        var columns = Math.Max(header.Cells.Length, rows.Count == 0 ? 0 : rows.Max(row => row.Cells.Length));
        var builder = new StringBuilder();

        AppendTableRow(builder, header, columns);
        builder.Append('\n').Append('|');

        for (var i = 0; i < columns; i++)
        {
            var align = i < header.Cells.Length
                ? GetAlignment(header.Cells[i])
                : null;

            builder.Append(' ').Append(align switch
            {
                "left" => ":---",
                "center" => ":---:",
                "right" => "---:",
                _ => "---",
            }).Append(" |");
        }

        foreach (var row in rows)
        {
            builder.Append('\n');
            AppendTableRow(builder, row, columns);
        }

        blocks.Add(builder.ToString());
    }

    /// <summary>
    /// Appends one pipe table row, padded to the table's column count.
    /// </summary>
    /// <param name="builder">The builder to append to.</param>
    /// <param name="row">The row.</param>
    /// <param name="columns">The table's column count.</param>
    private void AppendTableRow(StringBuilder builder, IHtmlTableRowElement row, int columns)
    {
        builder.Append('|');

        for (var i = 0; i < columns; i++)
        {
            var text = i < row.Cells.Length
                ? RenderCellText(row.Cells[i])
                : string.Empty;

            builder.Append(' ').Append(text).Append(" |");
        }
    }

    /// <summary>
    /// Writes a pipe table cell on one line: its blocks are joined, and pipes are escaped so they stay text.
    /// </summary>
    /// <param name="cell">The cell.</param>
    /// <returns>The cell text.</returns>
    private string RenderCellText(IElement cell)
    {
        var text = MarkdownText.CollapseWhitespace(string.Join(" ", RenderChildBlocks(cell)).Replace('\n', ' ')).Trim();

        return text.Replace("|", "\\|", StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads a header cell's alignment from its <c>align</c> attribute or its inline <c>text-align</c> style.
    /// </summary>
    /// <param name="cell">The header cell.</param>
    /// <returns><c>left</c>, <c>center</c>, <c>right</c>, or <see langword="null"/>.</returns>
    private static string GetAlignment(IElement cell)
    {
        var align = cell.GetAttribute("align")?.Trim().ToLowerInvariant();

        if (align is "left" or "center" or "right")
        {
            return align;
        }

        var match = TextAlignRegex().Match(cell.GetAttribute("style") ?? string.Empty);

        return match.Success
            ? match.Groups[1].Value.ToLowerInvariant()
            : null;
    }

    /// <summary>
    /// Writes a table as text: a row of single-line cells becomes one paragraph with its cells separated by pipes,
    /// any other row writes its cells' blocks.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="blocks">The blocks written so far.</param>
    private void RenderTableAsText(IHtmlTableElement table, List<string> blocks)
    {
        foreach (var row in table.Rows)
        {
            var cells = row.Cells.Select(RenderChildBlocks).Where(cell => cell.Count > 0).ToList();

            if (cells.Count == 0)
            {
                continue;
            }

            if (cells.All(cell => cell.Count == 1 && !cell[0].Contains('\n')))
            {
                blocks.Add(string.Join(" | ", cells.Select(cell => cell[0])));

                continue;
            }

            foreach (var cell in cells)
            {
                blocks.AddRange(cell);
            }
        }
    }

    /// <summary>
    /// Assembles the inline content of an element's children.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <returns>The assembled inline content.</returns>
    private string RenderInlineChildren(IElement element)
    {
        var builder = new StringBuilder();

        foreach (var child in element.ChildNodes)
        {
            if (child is IText text)
            {
                builder.Append(MarkdownText.EscapeText(text.Data));
            }
            else if (child is IElement childElement)
            {
                builder.Append(RenderInline(childElement));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Assembles the inline content of an element. Blocks met where only inline content fits (a list inside a
    /// heading) are flattened to one line.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <returns>The assembled inline content.</returns>
    private string RenderInline(IElement element)
    {
        if (++_depth > MaxDepth)
        {
            _depth--;

            return MarkdownText.EscapeText(element.TextContent);
        }

        try
        {
            // Blocks met where only inline content fits (a list inside a heading) are flattened to one line.
            if (IsBlockLike(element))
            {
                var blocks = new List<string>();
                RenderBlock(element, blocks);

                return " " + string.Join(" ", blocks).Replace('\n', ' ') + " ";
            }

            switch (element.LocalName)
            {
                case "br":
                    return MarkdownText.LineBreak.ToString();

                case "wbr":
                    return string.Empty;

                case "img":
                    return RenderImage(element);

                case "b":
                case "strong":
                    return RenderDelimited(element, ref _strongDepth, "**", "**");

                case "em":
                case "i":
                    return RenderDelimited(element, ref _emphasisDepth, MarkdownText.EmphasisOpen.ToString(), MarkdownText.EmphasisClose.ToString());

                case "del":
                case "s":
                case "strike":
                    return RenderDelimited(element, ref _strikeDepth, "~~", "~~");

                case "code":
                case "kbd":
                case "samp":
                case "tt":
                    return MarkdownText.CodeSpan(element.TextContent);

                case "a":
                    return RenderLink(element);

                case "q":
                    return "\"" + RenderInlineChildren(element) + "\"";

                default:
                    return RenderInlineChildren(element);
            }
        }
        finally
        {
            _depth--;
        }
    }

    /// <summary>
    /// Wraps inline content in delimiters, moving its outer whitespace outside them as Markdown requires, and never
    /// nesting the same delimiter inside itself.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <param name="depth">How many elements of the same kind enclose the element.</param>
    /// <param name="open">The opening delimiter.</param>
    /// <param name="close">The closing delimiter.</param>
    /// <returns>The assembled inline content.</returns>
    private string RenderDelimited(IElement element, ref int depth, string open, string close)
    {
        depth++;
        var content = RenderInlineChildren(element);
        depth--;

        if (depth > 0)
        {
            return content;
        }

        var (lead, core, trail) = SplitEdges(content);

        return core.Length == 0
            ? content
            : lead + open + core + close + trail;
    }

    /// <summary>
    /// Writes an inline link. An anchor with nothing to read (an icon link once its icon is gone) is skipped, and an
    /// anchor without a safe address keeps only its text.
    /// </summary>
    /// <param name="element">The <c>a</c> element.</param>
    /// <returns>The assembled inline content.</returns>
    private string RenderLink(IElement element)
    {
        _linkDepth++;
        var content = RenderInlineChildren(element);
        _linkDepth--;

        var (lead, core, trail) = SplitEdges(content);

        // An anchor with nothing to read (an icon link once its icon is gone) is skipped.
        if (core.Length == 0)
        {
            return content;
        }

        var url = ResolveUrl(element.GetAttribute("href"), _linkSchemes, isLink: true);

        if (url is null)
        {
            return content;
        }

        return lead + "[" + core + "](" + url + MarkdownText.LinkTitle(element.GetAttribute("title")) + ")" + trail;
    }

    /// <summary>
    /// Writes an image with its alternative text and resolved address. An image without a usable address, a tracking
    /// pixel, or any image when images are excluded keeps only its alternative text inside a link and is dropped
    /// elsewhere.
    /// </summary>
    /// <param name="element">The <c>img</c> element.</param>
    /// <returns>The assembled inline content.</returns>
    private string RenderImage(IElement element)
    {
        var alt = MarkdownText.EscapeText(element.GetAttribute("alt")).Trim();

        if (!_options.IncludeImages || IsTrackingPixel(element))
        {
            return _linkDepth > 0
                ? alt
                : string.Empty;
        }

        var url = GetImageSources(element)
            .Select(source => ResolveUrl(source, _imageSchemes, isLink: false))
            .FirstOrDefault(resolved => resolved is not null);

        if (url is null)
        {
            return _linkDepth > 0
                ? alt
                : string.Empty;
        }

        return "![" + alt + "](" + url + MarkdownText.LinkTitle(element.GetAttribute("title")) + ")";
    }

    /// <summary>
    /// Lists the addresses an image may load from, in order. Lazy-loading images keep their real address in a data
    /// attribute or a source set and a placeholder (often a <c>data:</c> address, which is never written) in
    /// <c>src</c>.
    /// </summary>
    /// <param name="element">The <c>img</c> element.</param>
    /// <returns>The candidate addresses, some of them <see langword="null"/>.</returns>
    private static IEnumerable<string> GetImageSources(IElement element)
    {
        yield return element.GetAttribute("src");
        yield return element.GetAttribute("data-src");
        yield return element.GetAttribute("data-lazy-src");
        yield return FirstSourceSetUrl(element.GetAttribute("srcset"));
        yield return FirstSourceSetUrl(element.GetAttribute("data-srcset"));
    }

    /// <summary>
    /// Reads the first address of a <c>srcset</c> attribute.
    /// </summary>
    /// <param name="sourceSet">The attribute value.</param>
    /// <returns>The address, or <see langword="null"/>.</returns>
    private static string FirstSourceSetUrl(string sourceSet)
    {
        if (string.IsNullOrWhiteSpace(sourceSet))
        {
            return null;
        }

        var first = sourceSet.Split(',')[0].Trim();
        var end = first.IndexOfAny([' ', '\t', '\n']);

        return end < 0
            ? first
            : first[..end];
    }

    /// <summary>
    /// Tells whether an image is a tracking pixel, sized zero or one pixel both ways.
    /// </summary>
    /// <param name="element">The <c>img</c> element.</param>
    /// <returns><see langword="true"/> for a tracking pixel.</returns>
    private static bool IsTrackingPixel(IElement element)
    {
        return element.GetAttribute("width")?.Trim() is "0" or "1" &&
            element.GetAttribute("height")?.Trim() is "0" or "1";
    }

    /// <summary>
    /// Resolves a link or image address to the form written in the Markdown, or <see langword="null"/> when
    /// it must not be written: a missing or empty address, a bare <c>#</c>, or a scheme outside the allowed
    /// ones (<c>javascript:</c>, <c>data:</c>, <c>vbscript:</c>, <c>file:</c>...).
    /// </summary>
    /// <param name="raw">The attribute value.</param>
    /// <param name="allowedSchemes">The schemes the address may use.</param>
    /// <param name="isLink"><see langword="true"/> for a link, where a bare <c>#</c> leads nowhere.</param>
    /// <returns>The absolute (or, without a base address, relative) address, or <see langword="null"/>.</returns>
    private string ResolveUrl(string raw, FrozenSet<string> allowedSchemes, bool isLink)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        // Browsers drop tabs and line breaks anywhere in an address and trim control characters and spaces
        // around it, so "java\tscript:" is still a javascript: address.
        var url = new string(raw.Where(c => c is not ('\t' or '\n' or '\r')).ToArray()).Trim(_urlTrimCharacters);

        if (url.Length == 0 || (isLink && url == "#"))
        {
            return null;
        }

        var scheme = SchemeRegex().Match(url);

        if (scheme.Success)
        {
            if (!allowedSchemes.Contains(scheme.Groups[1].Value.ToLowerInvariant()))
            {
                return null;
            }

            if (scheme.Groups[1].Value.ToLowerInvariant() is "http" or "https")
            {
                return Uri.TryCreate(url, UriKind.Absolute, out var absolute)
                    ? MarkdownText.LinkDestination(absolute.AbsoluteUri)
                    : null;
            }

            return MarkdownText.LinkDestination(url);
        }

        if (_options.BaseUri is { IsAbsoluteUri: true } baseUri)
        {
            if (!Uri.TryCreate(baseUri, url, out var resolved) || !allowedSchemes.Contains(resolved.Scheme))
            {
                return null;
            }

            return MarkdownText.LinkDestination(resolved.AbsoluteUri);
        }

        return MarkdownText.LinkDestination(url);
    }

    /// <summary>
    /// Splits inline content into its leading whitespace and line breaks, its core, and its trailing whitespace and
    /// line breaks.
    /// </summary>
    /// <param name="content">The assembled inline content.</param>
    /// <returns>The three parts.</returns>
    private static (string Lead, string Core, string Trail) SplitEdges(string content)
    {
        var start = 0;
        var end = content.Length;

        while (start < end && content[start] is ' ' or MarkdownText.LineBreak)
        {
            start++;
        }

        while (end > start && content[end - 1] is ' ' or MarkdownText.LineBreak)
        {
            end--;
        }

        return (content[..start], content[start..end], content[end..]);
    }

    /// <summary>
    /// Turns assembled inline content into finished Markdown: resolves emphasis delimiters, collapses
    /// whitespace across element boundaries, writes line breaks, trims, and escapes line starts.
    /// </summary>
    /// <param name="inline">The assembled inline content.</param>
    /// <param name="singleLine">
    /// <see langword="true"/> for content that must stay on one line (headings, terms, captions), where a
    /// line break becomes a space and line starts need no escaping.
    /// </param>
    /// <returns>The finished Markdown, trimmed; an empty string when there is nothing to read.</returns>
    private static string FinishInline(string inline, bool singleLine)
    {
        if (inline.Length == 0)
        {
            return inline;
        }

        inline = ResolveEmphasis(inline);

        var builder = new StringBuilder(inline.Length);
        var pendingSpace = false;
        var pendingBreaks = 0;

        foreach (var c in inline)
        {
            if (c is ' ' or '\n')
            {
                pendingSpace = true;

                continue;
            }

            if (c == MarkdownText.LineBreak)
            {
                pendingBreaks++;

                continue;
            }

            if (builder.Length > 0)
            {
                if (pendingBreaks > 0)
                {
                    builder.Append(singleLine
                        ? " "
                        : pendingBreaks == 1
                            ? "  \n"
                            : "\n\n");
                }
                else if (pendingSpace)
                {
                    builder.Append(' ');
                }
            }

            pendingSpace = false;
            pendingBreaks = 0;
            builder.Append(c);
        }

        var text = builder.ToString();

        if (singleLine || text.Length == 0)
        {
            return text;
        }

        return string.Join("\n", text.Split('\n').Select(MarkdownText.EscapeLineStart));
    }

    /// <summary>
    /// Turns emphasis sentinels into delimiters. Emphasis is written with <c>_</c>, which reads best, except where a
    /// letter or digit touches it (where <c>_</c> does not work in CommonMark) or inside emphasis that already uses
    /// <c>_</c>.
    /// </summary>
    /// <param name="inline">The assembled inline content.</param>
    /// <returns>The content with its emphasis delimiters written.</returns>
    private static string ResolveEmphasis(string inline)
    {
        if (inline.IndexOf(MarkdownText.EmphasisOpen) < 0 && inline.IndexOf(MarkdownText.EmphasisClose) < 0)
        {
            return inline;
        }

        var chars = inline.ToCharArray();
        var open = new Stack<int>();
        var pairs = new List<(int Open, int Close, int Parent)>();
        var parents = new Dictionary<int, int>();

        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] == MarkdownText.EmphasisOpen)
            {
                parents[i] = open.Count > 0
                    ? open.Peek()
                    : -1;
                open.Push(i);
            }
            else if (chars[i] == MarkdownText.EmphasisClose)
            {
                if (open.Count == 0)
                {
                    chars[i] = '\0';

                    continue;
                }

                var start = open.Pop();
                pairs.Add((start, i, parents[start]));
            }
        }

        foreach (var unmatched in open)
        {
            chars[unmatched] = '\0';
        }

        var chosen = new Dictionary<int, char>();

        foreach (var (start, end, parent) in pairs.OrderBy(pair => pair.Open))
        {
            var before = start > 0
                ? chars[start - 1]
                : ' ';
            var after = end + 1 < chars.Length
                ? chars[end + 1]
                : ' ';
            var touchesWord = char.IsLetterOrDigit(before) || char.IsLetterOrDigit(after);
            var delimiter = touchesWord || (parent >= 0 && chosen.GetValueOrDefault(parent) == '_')
                ? '*'
                : '_';

            chosen[start] = delimiter;
            chars[start] = delimiter;
            chars[end] = delimiter;
        }

        return new string(chars.Where(c => c != '\0').ToArray());
    }

    [GeneratedRegex(@"^([a-zA-Z][a-zA-Z0-9+.\-]*):")]
    private static partial Regex SchemeRegex();

    [GeneratedRegex(@"^([-*+]|[0-9]{1,9}[.)])(?: |$)")]
    private static partial Regex ListBlockRegex();

    [GeneratedRegex(@"^(#{1,6}) (.+)$")]
    private static partial Regex HeadingBlockRegex();

    [GeneratedRegex(@"^(?:[-*+] |[0-9]{1,9}[.)] |>|\||```|~~~|---$)")]
    private static partial Regex StructuralBlockRegex();

    [GeneratedRegex(@"text-align\s*:\s*(left|center|right)", RegexOptions.IgnoreCase)]
    private static partial Regex TextAlignRegex();
}
