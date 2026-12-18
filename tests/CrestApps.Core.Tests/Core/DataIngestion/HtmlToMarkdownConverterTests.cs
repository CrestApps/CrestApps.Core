using CrestApps.Core.DataIngestion;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Core.DataIngestion;

public sealed class HtmlToMarkdownConverterTests
{
    private static readonly Uri _baseUri = new("https://example.com/docs/page");

    private static string Convert(string html, HtmlToMarkdownOptions options = null)
    {
        return HtmlToMarkdownConverter.Default.Convert(html, options);
    }

    private static string ConvertWithBase(string html)
    {
        return Convert(html, new HtmlToMarkdownOptions { BaseUri = _baseUri });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t ")]
    [InlineData("<html><head><title>Only a title</title></head><body> </body></html>")]
    [InlineData("<script>alert(1)</script>")]
    public void Convert_NoReadableContent_ReturnsEmptyString(string html)
    {
        Assert.Equal(string.Empty, Convert(html));
    }

    [Fact]
    public void Convert_Headings_WriteAtxHeadings()
    {
        var markdown = Convert("<h1>One</h1><h2>Two</h2><h3>Three</h3><h4>Four</h4><h5>Five</h5><h6>Six</h6>");

        Assert.Equal("# One\n\n## Two\n\n### Three\n\n#### Four\n\n##### Five\n\n###### Six\n", markdown);
    }

    [Fact]
    public void Convert_HeadingWithLineBreakAndEmptyHeading_StaysOnOneLineAndSkipsEmpty()
    {
        var markdown = Convert("<h2>First<br>second</h2><h3>  </h3><p>Body</p>");

        Assert.Equal("## First second\n\nBody\n", markdown);
    }

    [Fact]
    public void Convert_HeadingEndingInHashes_EscapesClosingSequence()
    {
        Assert.Equal("## Learn C#\n", Convert("<h2>Learn C#</h2>"));
        Assert.Equal("## Using \\#\n", Convert("<h2>Using #</h2>"));
        Assert.Equal("# \\###\n", Convert("<h1>###</h1>"));
    }

    [Fact]
    public void Convert_Paragraphs_AreSeparatedByOneBlankLineAndEndWithOneNewline()
    {
        var markdown = Convert("<p>First</p>\n\n\n<p>  Second\n   paragraph  </p><p></p><div>Third</div>");

        Assert.Equal("First\n\nSecond paragraph\n\nThird\n", markdown);
    }

    [Fact]
    public void Convert_Whitespace_CollapsesAcrossElementsLikeABrowser()
    {
        var markdown = Convert("<p>a\t\t<span> b </span>  c&nbsp;&nbsp;d\n</p>");

        Assert.Equal("a b c d\n", markdown);
    }

    [Fact]
    public void Convert_StrongAndEmphasis_UseMarkdownDelimiters()
    {
        var markdown = Convert("<p><strong>Bold</strong>, <b>also bold</b>, <em>italic</em> and <i>also italic</i>.</p>");

        Assert.Equal("**Bold**, **also bold**, _italic_ and _also italic_.\n", markdown);
    }

    [Fact]
    public void Convert_DelimitedContent_MovesOuterWhitespaceOutside()
    {
        var markdown = Convert("<p>Some<b> spaced </b>text and <em> </em>gap</p>");

        Assert.Equal("Some **spaced** text and gap\n", markdown);
    }

    [Fact]
    public void Convert_EmphasisInsideAWord_UsesAsterisks()
    {
        var markdown = Convert("<p>un<em>believ</em>able and <i>it</i>alic</p>");

        Assert.Equal("un*believ*able and *it*alic\n", markdown);
    }

    [Fact]
    public void Convert_NestedSameEmphasis_IsNotDoubled()
    {
        var markdown = Convert("<p><b>outer <strong>inner</strong></b> and <em>a <i>b</i></em></p>");

        Assert.Equal("**outer inner** and _a b_\n", markdown);
    }

    [Fact]
    public void Convert_EmphasisInsideStrong_Nests()
    {
        Assert.Equal("**bold _and italic_**\n", Convert("<p><strong>bold <em>and italic</em></strong></p>"));
    }

    [Fact]
    public void Convert_Strikethrough_UsesTildes()
    {
        Assert.Equal("~~gone~~ and ~~old~~\n", Convert("<p><del>gone</del> and <s>old</s></p>"));
    }

    [Fact]
    public void Convert_InlineCode_UsesBackticksLongerThanItsContent()
    {
        var markdown = Convert("<p>Run <code>npm  install</code>, type <kbd>Ctrl</kbd>, see <code>a`b</code> and <code>`tick</code>.</p>");

        Assert.Equal("Run `npm install`, type `Ctrl`, see ``a`b`` and `` `tick ``.\n", markdown);
    }

    [Fact]
    public void Convert_InlineCode_DoesNotEscapeItsContent()
    {
        Assert.Equal("`a_b *c* [d] <e>`\n", Convert("<p><code>a_b *c* [d] &lt;e&gt;</code></p>"));
    }

    [Fact]
    public void Convert_PreWithLanguage_WritesFencedCodeBlock()
    {
        var markdown = Convert("<pre><code class=\"hljs language-csharp\">var x = 1;\n\nif (x &lt; 2)\n{\n    x++;\n}\n</code></pre>");

        Assert.Equal("```csharp\nvar x = 1;\n\nif (x < 2)\n{\n    x++;\n}\n```\n", markdown);
    }

    [Fact]
    public void Convert_PreWithLangClassOnPre_UsesIt()
    {
        Assert.Equal("```js\nlet a;\n```\n", Convert("<pre class=\"lang-js\">let a;</pre>"));
    }

    [Fact]
    public void Convert_PreContainingFence_UsesLongerFence()
    {
        var markdown = Convert("<pre>```\ncode\n```</pre>");

        Assert.Equal("````\n```\ncode\n```\n````\n", markdown);
    }

    [Fact]
    public void Convert_PreWithMarkupAndLineBreaks_KeepsTextAndBreaks()
    {
        var markdown = Convert("<pre><span class=\"k\">int</span> a;<br><b>int</b> b;</pre>");

        Assert.Equal("```\nint a;\nint b;\n```\n", markdown);
    }

    [Fact]
    public void Convert_PreLanguage_IsSanitized()
    {
        var markdown = Convert("<pre><code class=\"language-c#`evil\">x</code></pre>");

        Assert.Equal("```c#evil\nx\n```\n", markdown);
    }

    [Fact]
    public void Convert_UnorderedList_WritesDashItems()
    {
        Assert.Equal("- One\n- Two\n- Three\n", Convert("<ul><li>One</li><li>Two</li> <li>Three</li><li> </li></ul>"));
    }

    [Fact]
    public void Convert_NestedLists_IndentByTheMarkerWidth()
    {
        var markdown = Convert("<ul><li>One<ul><li>One A<ol><li>Deep</li></ol></li></ul></li><li>Two</li></ul>");

        Assert.Equal("- One\n  - One A\n    1. Deep\n- Two\n", markdown);
    }

    [Fact]
    public void Convert_OrderedListWithStart_NumbersFromStart()
    {
        var markdown = Convert("<ol start=\"9\"><li>Nine</li><li>Ten<ul><li>Child</li></ul></li></ol>");

        Assert.Equal("9. Nine\n10. Ten\n    - Child\n", markdown);
    }

    [Fact]
    public void Convert_OrderedListItemValue_RestartsNumbering()
    {
        Assert.Equal("1. a\n5. b\n6. c\n", Convert("<ol><li>a</li><li value=\"5\">b</li><li>c</li></ol>"));
    }

    [Fact]
    public void Convert_OrderedListWithInvalidStart_Clamps()
    {
        Assert.Equal("0. a\n", Convert("<ol start=\"-4\"><li>a</li></ol>"));
        Assert.Equal("1. a\n", Convert("<ol start=\"abc\"><li>a</li></ol>"));
    }

    [Fact]
    public void Convert_ListItemWithParagraphs_KeepsThemInTheItem()
    {
        var markdown = Convert("<ul><li><p>First</p><p>Second</p></li><li>Next</li></ul>");

        Assert.Equal("- First\n\n  Second\n- Next\n", markdown);
    }

    [Fact]
    public void Convert_ListDirectlyInsideList_NestsUnderPreviousItem()
    {
        var markdown = Convert("<ul><li>Parent</li><ul><li>Child</li></ul><li>Sibling</li></ul>");

        Assert.Equal("- Parent\n  - Child\n- Sibling\n", markdown);
    }

    [Fact]
    public void Convert_CodeBlockInListItem_IsIndented()
    {
        var markdown = Convert("<ol><li>Run:<pre>dotnet build\n\ndotnet test</pre></li></ol>");

        Assert.Equal("1. Run:\n\n   ```\n   dotnet build\n\n   dotnet test\n   ```\n", markdown);
    }

    [Fact]
    public void Convert_Blockquote_PrefixesEveryLine()
    {
        var markdown = Convert("<blockquote><p>First</p><p>Second<br>line</p></blockquote>");

        Assert.Equal("> First\n>\n> Second  \n> line\n", markdown);
    }

    [Fact]
    public void Convert_NestedBlockquote_DoublesThePrefix()
    {
        var markdown = Convert("<blockquote>Outer<blockquote>Inner</blockquote></blockquote>");

        Assert.Equal("> Outer\n>\n> > Inner\n", markdown);
    }

    [Fact]
    public void Convert_ListInsideBlockquote_IsQuoted()
    {
        Assert.Equal("> - a\n> - b\n", Convert("<blockquote><ul><li>a</li><li>b</li></ul></blockquote>"));
    }

    [Fact]
    public void Convert_LineBreak_WritesHardBreak()
    {
        Assert.Equal("one  \ntwo  \nthree\n", Convert("<p>one<br>two <br/> three<br></p>"));
    }

    [Fact]
    public void Convert_DoubleLineBreak_StartsNewParagraph()
    {
        Assert.Equal("one\n\ntwo\n", Convert("<p>one<br><br>two</p>"));
    }

    [Fact]
    public void Convert_HorizontalRule_WritesThematicBreak()
    {
        Assert.Equal("Above\n\n---\n\nBelow\n", Convert("<p>Above</p><hr><p>Below</p>"));
    }

    [Fact]
    public void Convert_Link_ResolvesRelativeAddressAgainstBaseUri()
    {
        var markdown = ConvertWithBase("<p><a href=\"../guide/start\">Start</a>, <a href=\"/about\">About</a>, <a href=\"img.png\">Same folder</a></p>");

        Assert.Equal("[Start](https://example.com/guide/start), [About](https://example.com/about), [Same folder](https://example.com/docs/img.png)\n", markdown);
    }

    [Fact]
    public void Convert_LinkWithoutBaseUri_KeepsRelativeAddress()
    {
        Assert.Equal("[About](/about)\n", Convert("<p><a href=\"/about\">About</a></p>"));
    }

    [Fact]
    public void Convert_LinkTitle_IsQuotedAndEscaped()
    {
        var markdown = Convert("<a href=\"https://example.com/\" title='Say \"hi\" \\ now'>Home</a>");

        Assert.Equal("[Home](https://example.com/ \"Say \\\"hi\\\" \\\\ now\")\n", markdown);
    }

    [Fact]
    public void Convert_LinkAddressWithSpacesAndParentheses_IsEncoded()
    {
        var markdown = Convert("<a href=\"https://example.com/a b/(c)\">x</a> <a href=\"/a b/(c)\">y</a>");

        Assert.Equal("[x](https://example.com/a%20b/%28c%29) [y](/a%20b/%28c%29)\n", markdown);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JavaScript:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData(" \u0001javascript:alert(1)")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==")]
    [InlineData("file:///etc/passwd")]
    [InlineData("#")]
    [InlineData("")]
    public void Convert_UnsafeOrEmptyLink_KeepsOnlyTheText(string href)
    {
        var markdown = ConvertWithBase($"<p>Click <a href=\"{href}\">here</a> now</p>");

        Assert.Equal("Click here now\n", markdown);
    }

    [Fact]
    public void Convert_AnchorWithoutHref_KeepsTheText()
    {
        Assert.Equal("Named anchor\n", Convert("<p><a name=\"top\">Named anchor</a></p>"));
    }

    [Fact]
    public void Convert_EmptyAnchors_AreSkipped()
    {
        var markdown = ConvertWithBase("<p>Before <a href=\"/x\"></a><a href=\"/y\"> </a><a href=\"/z\"><svg><path d=\"M0\"/></svg></a>after</p>");

        Assert.Equal("Before after\n", markdown);
    }

    [Fact]
    public void Convert_SafeSchemes_AreKept()
    {
        var markdown = Convert("<a href=\"mailto:team@example.com\">Mail</a> <a href=\"tel:+15551234567\">Call</a> <a href=\"HTTPS://Example.com/Path\">Web</a>");

        Assert.Equal("[Mail](mailto:team@example.com) [Call](tel:+15551234567) [Web](https://example.com/Path)\n", markdown);
    }

    [Fact]
    public void Convert_FragmentLink_ResolvesToThePage()
    {
        Assert.Equal("[Jump](https://example.com/docs/page#install)\n", ConvertWithBase("<a href=\"#install\">Jump</a>"));
    }

    [Fact]
    public void Convert_LinkTextWithFormatting_KeepsIt()
    {
        var markdown = Convert("<p>See <a href=\"https://example.com/\"> the <b>docs</b> </a>.</p>");

        Assert.Equal("See [the **docs**](https://example.com/) .\n", markdown);
    }

    [Fact]
    public void Convert_Image_WritesResolvedImage()
    {
        var markdown = ConvertWithBase("<p><img src=\"/img/logo.png\" alt=\"The [best] logo\" title=\"Logo\"></p>");

        Assert.Equal("![The \\[best\\] logo](https://example.com/img/logo.png \"Logo\")\n", markdown);
    }

    [Fact]
    public void Convert_ImageWithoutAlt_WritesEmptyAlt()
    {
        Assert.Equal("![](https://example.com/a.png)\n", Convert("<img src=\"https://example.com/a.png\">"));
    }

    [Theory]
    [InlineData("<img src=\"data:image/png;base64,AAAA\" alt=\"inline\">")]
    [InlineData("<img src=\"javascript:alert(1)\" alt=\"script\">")]
    [InlineData("<img alt=\"no source\">")]
    [InlineData("<img src=\"https://example.com/pixel.gif\" width=\"1\" height=\"1\" alt=\"pixel\">")]
    public void Convert_UnusableImage_IsDropped(string html)
    {
        Assert.Equal("Text\n", Convert("<p>" + html + "Text</p>"));
    }

    [Fact]
    public void Convert_LazyImage_UsesItsRealSource()
    {
        var markdown = ConvertWithBase("<img src=\"data:image/gif;base64,R0lGOD\" data-src=\"/real.jpg\" alt=\"Lazy\"><img srcset=\"/small.jpg 480w, /large.jpg 800w\" alt=\"Set\">");

        Assert.Equal("![Lazy](https://example.com/real.jpg)![Set](https://example.com/small.jpg)\n", markdown);
    }

    [Fact]
    public void Convert_ImageInsideLink_NestsImageInLink()
    {
        var markdown = ConvertWithBase("<a href=\"/home\"><img src=\"/logo.png\" alt=\"Home\"></a>");

        Assert.Equal("[![Home](https://example.com/logo.png)](https://example.com/home)\n", markdown);
    }

    [Fact]
    public void Convert_ImagesExcluded_DropsImagesButKeepsAltTextInLinks()
    {
        var options = new HtmlToMarkdownOptions
        {
            BaseUri = _baseUri,
            IncludeImages = false,
        };

        var markdown = Convert("<p>Intro <img src=\"/a.png\" alt=\"Decoration\"></p><p><a href=\"/home\"><img src=\"/logo.png\" alt=\"Home\"></a></p>", options);

        Assert.Equal("Intro\n\n[Home](https://example.com/home)\n", markdown);
    }

    [Fact]
    public void Convert_TableWithHead_WritesPipeTable()
    {
        var markdown = Convert("<table><thead><tr><th>Name</th><th>Age</th></tr></thead><tbody><tr><td>Ann</td><td>31</td></tr><tr><td>Bob</td><td>42</td></tr></tbody></table>");

        Assert.Equal("| Name | Age |\n| --- | --- |\n| Ann | 31 |\n| Bob | 42 |\n", markdown);
    }

    [Fact]
    public void Convert_TableWithoutHead_UsesFirstRowAsHeader()
    {
        var markdown = Convert("<table><tr><td>A</td><td>B</td></tr><tr><td>1</td><td>2</td></tr></table>");

        Assert.Equal("| A | B |\n| --- | --- |\n| 1 | 2 |\n", markdown);
    }

    [Fact]
    public void Convert_TableCells_EscapePipesAndCollapseLines()
    {
        var markdown = Convert("<table><tr><th>Expr</th><th>Notes</th></tr><tr><td><code>a|b</code></td><td><p>Line one</p><p>Line<br>two</p></td></tr><tr><td></td><td>x | y</td></tr></table>");

        Assert.Equal("| Expr | Notes |\n| --- | --- |\n| `a\\|b` | Line one Line two |\n|  | x \\| y |\n", markdown);
    }

    [Fact]
    public void Convert_TableAlignment_IsWritten()
    {
        var markdown = Convert("<table><tr><th align=\"left\">L</th><th style=\"text-align: center\">C</th><th align=\"right\">R</th><th>N</th></tr><tr><td>1</td><td>2</td><td>3</td><td>4</td></tr></table>");

        Assert.Equal("| L | C | R | N |\n| :--- | :---: | ---: | --- |\n| 1 | 2 | 3 | 4 |\n", markdown);
    }

    [Fact]
    public void Convert_RaggedTable_PadsMissingCells()
    {
        var markdown = Convert("<table><tr><th>A</th><th>B</th><th>C</th></tr><tr><td>1</td></tr></table>");

        Assert.Equal("| A | B | C |\n| --- | --- | --- |\n| 1 |  |  |\n", markdown);
    }

    [Fact]
    public void Convert_TableCaption_PrecedesTheTable()
    {
        var markdown = Convert("<table><caption>Prices</caption><tr><th>Item</th><th>Cost</th></tr><tr><td>Tea</td><td>2</td></tr></table>");

        Assert.Equal("Prices\n\n| Item | Cost |\n| --- | --- |\n| Tea | 2 |\n", markdown);
    }

    [Theory]
    [InlineData("<table><tr><td colspan=\"2\">Merged</td></tr><tr><td>a</td><td>b</td></tr></table>")]
    [InlineData("<table><tr><td rowspan=\"2\">Merged</td><td>a</td></tr><tr><td>b</td></tr></table>")]
    public void Convert_TableWithMergedCells_FallsBackToText(string html)
    {
        var markdown = Convert(html);

        Assert.DoesNotContain("---", markdown);
        Assert.Contains("Merged", markdown);
        Assert.Contains("a", markdown);
        Assert.Contains("b", markdown);
    }

    [Fact]
    public void Convert_TableWithMergedCells_WritesOneParagraphPerRow()
    {
        var markdown = Convert("<table><tr><td colspan=\"2\">Merged</td></tr><tr><td>a</td><td>b</td></tr></table>");

        Assert.Equal("Merged\n\na | b\n", markdown);
    }

    [Fact]
    public void Convert_NestedTable_FallsBackToTextForTheOuterTable()
    {
        var markdown = Convert("<table><tr><td><p>Layout</p><table><tr><th>X</th><th>Y</th></tr><tr><td>1</td><td>2</td></tr></table></td><td>Side</td></tr></table>");

        Assert.Equal("Layout\n\n| X | Y |\n| --- | --- |\n| 1 | 2 |\n\nSide\n", markdown);
    }

    [Fact]
    public void Convert_SingleColumnTable_IsWrittenAsText()
    {
        Assert.Equal("One\n\nTwo\n", Convert("<table><tr><td>One</td></tr><tr><td>Two</td></tr></table>"));
    }

    [Fact]
    public void Convert_TablesExcluded_WritesTablesAsText()
    {
        var markdown = Convert("<table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>2</td></tr></table>", new HtmlToMarkdownOptions { IncludeTables = false });

        Assert.Equal("A | B\n\n1 | 2\n", markdown);
    }

    [Fact]
    public void Convert_DefinitionList_WritesBoldTermsAndDefinitions()
    {
        var markdown = Convert("<dl><dt>API</dt><dd>Application programming interface</dd><dd>A contract</dd><dt>SDK</dt><dt>Kit</dt><dd>Software development kit</dd></dl>");

        Assert.Equal("**API**\n: Application programming interface\n: A contract\n\n**SDK**\n**Kit**\n: Software development kit\n", markdown);
    }

    [Fact]
    public void Convert_DefinitionListWithDivGroups_ReadsTheGroups()
    {
        var markdown = Convert("<dl><div><dt>Term</dt><dd>Meaning</dd></div><div><dt><b>Bold</b> term</dt><dd>Other</dd></div></dl>");

        Assert.Equal("**Term**\n: Meaning\n\n**Bold term**\n: Other\n", markdown);
    }

    [Fact]
    public void Convert_Figure_WritesImageThenItalicCaption()
    {
        var markdown = ConvertWithBase("<figure><figcaption>A <em>calm</em> lake</figcaption><img src=\"lake.jpg\" alt=\"Lake\"></figure>");

        Assert.Equal("![Lake](https://example.com/docs/lake.jpg)\n\n_A calm lake_\n", markdown);
    }

    [Fact]
    public void Convert_LinkAroundBlocks_LinksTheHeading()
    {
        var markdown = ConvertWithBase("<a href=\"/posts/1\"><div class=\"card\"><h3>Post title</h3><p>Summary</p></div></a>");

        Assert.Equal("### [Post title](https://example.com/posts/1)\n\nSummary\n", markdown);
    }

    [Fact]
    public void Convert_LinkAroundParagraphs_LinksTheFirstParagraph()
    {
        var markdown = ConvertWithBase("<a href=\"/more\"><div>Read more</div><div>Second</div></a>");

        Assert.Equal("[Read more](https://example.com/more)\n\nSecond\n", markdown);
    }

    [Fact]
    public void Convert_SpanAroundBlocks_IsLaidOutAsBlocks()
    {
        Assert.Equal("One\n\nTwo\n", Convert("<span><p>One</p><p>Two</p></span>"));
    }

    [Fact]
    public void Convert_MarkdownCharactersInText_AreEscaped()
    {
        var markdown = Convert("<p>Use *stars*, _underscores_, `ticks`, [brackets], a \\ backslash and snake_case_name.</p>");

        Assert.Equal("Use \\*stars\\*, \\_underscores\\_, \\`ticks\\`, \\[brackets\\], a \\\\ backslash and snake_case_name.\n", markdown);
    }

    [Theory]
    [InlineData("# Not a heading", "\\# Not a heading")]
    [InlineData("#hashtag", "#hashtag")]
    [InlineData("> Not a quote", "\\> Not a quote")]
    [InlineData("- Not a list", "\\- Not a list")]
    [InlineData("+ Not a list", "\\+ Not a list")]
    [InlineData("-5 degrees", "-5 degrees")]
    [InlineData("1. Not a list", "1\\. Not a list")]
    [InlineData("2024) Not a list", "2024\\) Not a list")]
    [InlineData("1.5 million", "1.5 million")]
    [InlineData("---", "\\---")]
    [InlineData("===", "\\===")]
    [InlineData("~~~ not a fence", "\\~~~ not a fence")]
    public void Convert_TextAtLineStart_IsEscapedOnlyWhereItWouldChangeMeaning(string text, string expected)
    {
        Assert.Equal(expected + "\n", Convert("<p>" + text + "</p>"));
    }

    [Fact]
    public void Convert_TextAfterLineBreak_IsEscapedAtTheNewLineStart()
    {
        Assert.Equal("Title  \n\\=====  \n\\- item\n", Convert("<p>Title<br>=====<br>- item</p>"));
    }

    [Fact]
    public void Convert_LineStartEscaping_AppliesInsideListItems()
    {
        Assert.Equal("- 1\\. Not nested\n", Convert("<ul><li>1. Not nested</li></ul>"));
    }

    [Fact]
    public void Convert_AmpersandThatLooksLikeAnEntity_IsEscaped()
    {
        Assert.Equal("Tom & Jerry write \\&copy; and \\&#169;\n", Convert("<p>Tom &amp; Jerry write &amp;copy; and &amp;#169;</p>"));
    }

    [Fact]
    public void Convert_EscapedHtmlInText_CannotBecomeMarkup()
    {
        var markdown = Convert("<p>&lt;script&gt;alert(1)&lt;/script&gt; and &lt;img src=x onerror=alert(1)&gt;</p>");

        Assert.Equal("\\<script>alert(1)\\</script> and \\<img src=x onerror=alert(1)>\n", markdown);
    }

    [Fact]
    public void Convert_NonContentElements_AreRemovedWithTheirContent()
    {
        var markdown = Convert(
            "<html><head><title>T</title><style>body{color:red}</style></head><body>" +
            "<script>steal()</script><noscript>Enable JS</noscript><template><p>tpl</p></template>" +
            "<iframe src=\"https://evil.example\">frame</iframe><object>obj</object><embed src=\"x\">" +
            "<svg><text>svg text</text></svg><canvas>canvas</canvas>" +
            "<video src=\"v.mp4\">Your browser cannot play video</video><audio>audio</audio>" +
            "<p>Visible</p></body></html>");

        Assert.Equal("Visible\n", markdown);
    }

    [Fact]
    public void Convert_UnclosedScript_IsRemovedEntirely()
    {
        Assert.Equal("Real content\n", Convert("<p>Real content</p><script>stealCookies()<style>.x{color:red}"));
    }

    [Fact]
    public void Convert_FormControls_AreRemovedButLabelsStay()
    {
        var markdown = Convert("<form><label>Email</label> <input type=\"email\" value=\"secret\"> <textarea>draft</textarea> <select><option>One</option></select> <button>Send</button></form>");

        Assert.Equal("Email\n", markdown);
    }

    [Fact]
    public void Convert_HiddenElements_AreRemoved()
    {
        var markdown = Convert(
            "<p>Shown</p><p hidden>Hidden attribute</p><div aria-hidden=\"TRUE\">Aria hidden</div>" +
            "<div style=\"display : none\">Display none</div><span style=\"visibility:hidden\">Invisible</span>" +
            "<dialog>Closed dialog</dialog><dialog open>Open dialog</dialog><div aria-hidden=\"false\">Not hidden</div>");

        Assert.Equal("Shown\n\nOpen dialog\n\nNot hidden\n", markdown);
    }

    [Fact]
    public void Convert_BodyHiddenUntilScriptsRun_IsStillConverted()
    {
        Assert.Equal("Content\n", Convert("<html style=\"display:none\"><body hidden style=\"visibility: hidden\"><p>Content</p></body></html>"));
    }

    [Fact]
    public void Convert_RemoveSelectors_DropMatchingElements()
    {
        var options = new HtmlToMarkdownOptions
        {
            RemoveSelectors = ["nav", "footer", ".cookie-banner", " "],
        };

        var markdown = Convert("<body><nav>Menu</nav><div class=\"cookie-banner\">Cookies</div><p>Content</p><footer>Footer</footer></body>", options);

        Assert.Equal("Content\n", markdown);
    }

    [Fact]
    public void Convert_InvalidRemoveSelector_Throws()
    {
        var options = new HtmlToMarkdownOptions
        {
            RemoveSelectors = ["div[["],
        };

        var exception = Assert.Throws<ArgumentException>(() => Convert("<p>x</p>", options));

        Assert.Equal(nameof(HtmlToMarkdownOptions.RemoveSelectors), exception.ParamName);
    }

    [Fact]
    public void Convert_InvalidContentSelector_Throws()
    {
        var exception = Assert.Throws<ArgumentException>(() => Convert("<p>x</p>", new HtmlToMarkdownOptions { ContentSelector = ">>>" }));

        Assert.Equal(nameof(HtmlToMarkdownOptions.ContentSelector), exception.ParamName);
    }

    [Fact]
    public void Convert_PageWithMain_ConvertsOnlyTheMainContent()
    {
        Assert.Equal("Main text\n", Convert("<body><header>Site</header><main><p>Main text</p></main><aside>Ads</aside></body>"));
    }

    [Fact]
    public void Convert_PageWithRoleMain_ConvertsOnlyThatElement()
    {
        Assert.Equal("Main text\n", Convert("<body><div>Chrome</div><div role=\"main\"><p>Main text</p></div></body>"));
    }

    [Fact]
    public void Convert_PageWithArticles_ConvertsTopLevelArticles()
    {
        var markdown = Convert("<body><div>Chrome</div><article><h2>One</h2><article>Nested comment</article></article><article><h2>Two</h2></article></body>");

        Assert.Equal("## One\n\nNested comment\n\n## Two\n", markdown);
    }

    [Fact]
    public void Convert_PageWithoutLandmarks_ConvertsTheBody()
    {
        Assert.Equal("Header\n\nBody text\n", Convert("<body><div>Header</div><p>Body text</p></body>"));
    }

    [Fact]
    public void Convert_ContentSelector_PicksTheMatchingElements()
    {
        var options = new HtmlToMarkdownOptions
        {
            ContentSelector = ".post",
        };

        var markdown = Convert("<main><div class=\"post\">First<div class=\"post\">Inner</div></div><p>Other</p><div class=\"post\">Second</div></main>", options);

        Assert.Equal("First\n\nInner\n\nSecond\n", markdown);
    }

    [Fact]
    public void Convert_ContentSelectorWithoutMatch_FallsBackToTheDefault()
    {
        var markdown = Convert("<body><nav>Nav</nav><main>Main</main></body>", new HtmlToMarkdownOptions { ContentSelector = ".missing" });

        Assert.Equal("Main\n", markdown);
    }

    [Fact]
    public void Convert_ContentSelectorOnAList_KeepsTheList()
    {
        var markdown = Convert("<body><ul id=\"steps\"><li>a</li><li>b</li></ul><p>x</p></body>", new HtmlToMarkdownOptions { ContentSelector = "#steps" });

        Assert.Equal("- a\n- b\n", markdown);
    }

    [Fact]
    public void Convert_EventHandlerAttributes_AreNeverWritten()
    {
        var markdown = Convert("<p onclick=\"alert(1)\" style=\"color:red\">Text <a href=\"https://example.com/\" onmouseover=\"alert(2)\">link</a></p>");

        Assert.Equal("Text [link](https://example.com/)\n", markdown);
        Assert.DoesNotContain("alert", markdown);
    }

    [Fact]
    public void Convert_SentinelCharactersInInput_AreStripped()
    {
        var markdown = Convert("<p>a\uE000b\uE001c\uE002d <code>e\uE001f</code></p>");

        Assert.Equal("abcd `ef`\n", markdown);
    }

    [Fact]
    public void Convert_DeeplyNestedMarkup_DoesNotOverflowTheStack()
    {
        var html = string.Concat(Enumerable.Repeat("<div><span>", 3000)) + "deep" + string.Concat(Enumerable.Repeat("</span></div>", 3000));

        Assert.Equal("deep\n", Convert(html));
    }

    [Fact]
    public void Convert_DeeplyNestedLists_DoNotOverflowTheStack()
    {
        var html = string.Concat(Enumerable.Repeat("<ul><li>x", 2000)) + string.Concat(Enumerable.Repeat("</li></ul>", 2000));

        var markdown = Convert(html);

        Assert.StartsWith("- x\n  - x\n", markdown);
        Assert.EndsWith("\n", markdown);
    }

    [Fact]
    public void Convert_RunInParallel_GivesTheSameResult()
    {
        const string html = "<main><h1>Title</h1><p>Some <em>text</em> with <a href=\"/a\">a link</a>.</p><ul><li>a</li><li>b</li></ul></main>";
        var expected = ConvertWithBase(html);
        var results = new string[64];

        Parallel.For(0, results.Length, i => results[i] = ConvertWithBase(html));

        Assert.All(results, result => Assert.Equal(expected, result));
    }

    [Fact]
    public void Convert_DefaultInstanceAndNewInstance_Agree()
    {
        const string html = "<p>Hello <b>world</b></p>";

        Assert.Equal(HtmlToMarkdownConverter.Default.Convert(html), new HtmlToMarkdownConverter().Convert(html));
    }

    [Fact]
    public void AddCoreHtmlToMarkdownConverter_RegistersSingletonConverter()
    {
        var services = new ServiceCollection();

        services.AddCoreHtmlToMarkdownConverter();
        services.AddCoreHtmlToMarkdownConverter();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IHtmlToMarkdownConverter));

        using var provider = services.BuildServiceProvider();
        var converter = provider.GetRequiredService<IHtmlToMarkdownConverter>();

        Assert.IsType<HtmlToMarkdownConverter>(converter);
        Assert.Same(converter, provider.GetRequiredService<IHtmlToMarkdownConverter>());
    }

    [Fact]
    public void AddCoreHtmlToMarkdownConverter_KeepsAnEarlierRegistration()
    {
        var services = new ServiceCollection();
        var custom = new FakeConverter();

        services.AddSingleton<IHtmlToMarkdownConverter>(custom);
        services.AddCoreHtmlToMarkdownConverter();

        using var provider = services.BuildServiceProvider();

        Assert.Same(custom, provider.GetRequiredService<IHtmlToMarkdownConverter>());
    }

    [Fact]
    public void Convert_EndToEndPage_WritesReadableMarkdown()
    {
        const string html = """
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <title>Getting started | Example Docs</title>
              <link rel="stylesheet" href="/site.css">
              <script src="/analytics.js"></script>
              <script>window.track('view');</script>
            </head>
            <body>
              <a class="skip-link" href="#content" aria-hidden="true">Skip to content</a>
              <header>
                <nav>
                  <ul><li><a href="/">Home</a></li><li><a href="/docs">Docs</a></li></ul>
                </nav>
                <form role="search"><input type="search" name="q"><button>Search</button></form>
              </header>
              <main id="content">
                <article>
                  <h1>Getting started</h1>
                  <p class="lead">Install the <strong>Example</strong> package and
                     configure it in <em>two</em> steps.</p>
                  <h2 id="install">1. Install</h2>
                  <p>Run the following command:</p>
                  <pre><code class="language-bash">dotnet add package Example --version 2.*
            </code></pre>
                  <h2>2. Configure</h2>
                  <ol>
                    <li>Open <code>Program.cs</code>.</li>
                    <li>Call <code>services.AddExample()</code>:
                      <ul>
                        <li>pass options, or</li>
                        <li>use the defaults.</li>
                      </ul>
                    </li>
                  </ol>
                  <blockquote><p><b>Note:</b> options are read once at startup.</p></blockquote>
                  <table>
                    <thead><tr><th>Option</th><th>Default</th></tr></thead>
                    <tbody>
                      <tr><td><code>Timeout</code></td><td>30 s</td></tr>
                      <tr><td><code>Retries</code></td><td>3</td></tr>
                    </tbody>
                  </table>
                  <figure>
                    <img src="images/architecture.png" alt="Architecture diagram">
                    <figcaption>How the pieces fit together</figcaption>
                  </figure>
                  <p>Read the <a href="../reference/options" title="Options reference">options reference</a>
                     or <a href="javascript:void(0)" onclick="openChat()">ask us</a>.</p>
                  <div class="newsletter" hidden><p>Subscribe!</p></div>
                </article>
              </main>
              <footer><p>&copy; 2026 Example</p></footer>
              <script>document.write('<p>injected</p>');</script>
            </body>
            </html>
            """;

        var markdown = Convert(html, new HtmlToMarkdownOptions { BaseUri = new Uri("https://docs.example.com/guides/getting-started") });

        const string expected = """
            # Getting started

            Install the **Example** package and configure it in _two_ steps.

            ## 1. Install

            Run the following command:

            ```bash
            dotnet add package Example --version 2.*
            ```

            ## 2. Configure

            1. Open `Program.cs`.
            2. Call `services.AddExample()`:
               - pass options, or
               - use the defaults.

            > **Note:** options are read once at startup.

            | Option | Default |
            | --- | --- |
            | `Timeout` | 30 s |
            | `Retries` | 3 |

            ![Architecture diagram](https://docs.example.com/guides/images/architecture.png)

            _How the pieces fit together_

            Read the [options reference](https://docs.example.com/reference/options "Options reference") or ask us.

            """;

        Assert.Equal(expected.ReplaceLineEndings("\n"), markdown);
    }

    private sealed class FakeConverter : IHtmlToMarkdownConverter
    {
        public string Convert(string html, HtmlToMarkdownOptions options = null)
        {
            return html;
        }
    }
}
