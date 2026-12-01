using ModelicaParser.Documentation;

namespace ModelicaParser.Tests.Documentation;

public class HtmlToMarkdownTests
{
    private static string Md(string html, Func<string, string?>? rewrite = null) =>
        HtmlToMarkdown.Convert(html, rewrite);

    // ---- documents and paragraphs -----------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n ")]
    [InlineData("<html></html>")]
    [InlineData("<html><p>&nbsp;</p><br></html>")]
    public void NothingToSay_IsEmpty(string? html) =>
        Assert.Equal(string.Empty, HtmlToMarkdown.Convert(html));

    [Fact]
    public void Paragraphs_AreSeparatedByABlankLine()
    {
        Assert.Equal("First one.\n\nSecond one.", Md("<html><p>First\n   one.</p><p>Second one.</p></html>"));
    }

    [Fact]
    public void UnclosedParagraphs_CloseAtTheNextOne()
    {
        Assert.Equal("One\n\nTwo\n\nThree", Md("<P>One<P>Two<p>Three"));
    }

    [Fact]
    public void TextOutsideAnyParagraph_IsAParagraph()
    {
        Assert.Equal("Before\n\nInside\n\nAfter", Md("Before<p>Inside</p>After"));
    }

    [Fact]
    public void LineBreaks_AreKept_AndRunsOfThemAreOneBlankLine()
    {
        Assert.Equal("a\nb\n\nc", Md("<p>a<br>b<br/><br><br />c<br></p>"));
    }

    [Fact]
    public void AClosingBr_IsALineBreak()
    {
        Assert.Equal("a\nb", Md("a</br>b"));
    }

    [Fact]
    public void CrLfInput_IsReadAsLf()
    {
        Assert.Equal("a b\n\nc", Md("<p>a\r\nb</p>\r<p>c</p>"));
    }

    [Fact]
    public void Entities_AreDecoded_AndNbspIsASpace()
    {
        Assert.Equal("a < b & \"c\" d", Md("<p>a &lt; b &amp; &quot;c&quot;&nbsp;&nbsp;d</p>"));
    }

    [Fact]
    public void CommentsAndDeclarations_AreDropped()
    {
        Assert.Equal("Kept", Md("<!DOCTYPE html><?xml x?><!-- gone -->Kept<!-- unterminated"));
        Assert.Equal("x", Md("x<!DOCTYPE"));
    }

    [Fact]
    public void HeadStyleScriptAndTitle_AreDroppedWithTheirContent()
    {
        Assert.Equal("Body",
            Md("<html><head><title>T</title><style type=\"text/css\">p{}</style></head><body><script>x()</script>Body</body></html>"));
        Assert.Equal("Before", Md("Before<style>never closed"));
        Assert.Equal("Before", Md("Before<style>never closed</style"));
        Assert.Equal("a b", Md("a <title/> b"));
    }

    // ---- what is and is not a tag -------------------------------------------------------------------

    // Text, and where it would read as a tag to a Markdown reader its "<" is escaped.
    [Theory]
    [InlineData("x<y and z>w", "x\\<y and z>w")]
    [InlineData("a < b", "a < b")]
    [InlineData("<1>", "<1>")]
    [InlineData("<starttime nout=2>", "\\<starttime nout=2>")]
    [InlineData("a <b", "a \\<b")]
    [InlineData("<pre\">x", "\\<pre\">x")]
    [InlineData("<a href=\"x>y", "\\<a href=\"x>y")]
    [InlineData("<", "\\<")]   // at the end of a text, whatever comes next may be a letter
    public void TextThatIsNotATag_IsText(string html, string expected) =>
        Assert.Equal(expected, Md(html));

    [Fact]
    public void ProseAboutATag_KeepsItAsText()
    {
        Assert.Equal("Wrap it in \\<html> and \\</html>, or \\<!-- a comment -->; a < b",
            Md("Wrap it in &lt;html&gt; and &lt;/html&gt;, or &lt;!-- a comment --&gt;; a &lt; b"));
        Assert.Equal("`<html>`", Md("<code>&lt;html&gt;</code>"));
    }

    [Fact]
    public void Attributes_ReadInEveryForm()
    {
        Assert.Equal("[a](u1)", Md("<a href=\"u1\">a</a>"));
        Assert.Equal("[a](u2)", Md("<a href='u2'>a</a>"));
        Assert.Equal("[a](u3/x)", Md("<a HREF = u3/x>a</a>"));
        Assert.Equal("[a](u4)", Md("<a disabled href=\"u4\" href=\"other\">a</a>"));
        Assert.Equal("[a](u5)", Md("<a = href=\"u5\">a</a>"));
        Assert.Equal("[a](x&y)", Md("<a href=\"x&amp;y\">a</a>"));
    }

    [Fact]
    public void UnmatchedClosingTags_AreIgnored()
    {
        Assert.Equal("a b", Md("a</strong></p></ul> b"));
    }

    [Fact]
    public void UnknownInlineTags_KeepTheirText()
    {
        Assert.Equal("red big small span under ins", Md(
            "<font color=\"red\">red</font> <big>big</big> <small>small</small> <span style=\"x\">span</span> <u>under</u> <ins>ins</ins>"));
    }

    // ---- headings -----------------------------------------------------------------------------------

    [Fact]
    public void Headings_KeepTheirLevel()
    {
        Assert.Equal("# One\n\n#### Four\n\n###### Six", Md("<h1>One</h1><h4>Four</h4><h6>Six</h6>"));
    }

    [Fact]
    public void Heading_IsOneLine_AndAnEmptyOneIsDropped()
    {
        Assert.Equal("## a b", Md("<h2>a<br>b</h2><h3> </h3>"));
    }

    // ---- inline formatting --------------------------------------------------------------------------

    [Fact]
    public void Emphasis_StrongAndStrike()
    {
        Assert.Equal("**bold** **b** *it* *i* *cite* ~~gone~~ ~~s~~",
            Md("<strong>bold</strong> <b>b</b> <em>it</em> <i>i</i> <cite>cite</cite> <del>gone</del> <s>s</s>"));
    }

    [Fact]
    public void Emphasis_MovesOuterSpacesOutside()
    {
        Assert.Equal("a **b** c", Md("a<b> b </b>c"));
    }

    [Fact]
    public void Emphasis_WithNothingInIt_LeavesNoMarkers()
    {
        Assert.Equal("a b", Md("a<b> </b>b<em></em>"));
    }

    [Fact]
    public void NestedEmphasisOfOneKind_IsMarkedOnce()
    {
        Assert.Equal("**a b c** *d* ~~e~~", Md("<b>a <strong>b</strong> c</b> <i><em>d</em></i> <s><del>e</del></s>"));
    }

    [Fact]
    public void Code_IsACodeSpan_OfItsTextOnly()
    {
        Assert.Equal("Use `m_flow = 0` and `der(x)` or `k` `y`",
            Md("Use <code>m_flow <b>=</b> 0</code> and <tt>der(x)</tt> or <var>k</var> <kbd>y</kbd><samp> </samp>"));
    }

    [Fact]
    public void Code_KeepsItsOuterSpacesOutside_AndAWhitespaceOnlySpanIsASpace()
    {
        Assert.Equal("uses `noEvent` around", Md("uses<code> noEvent </code>around"));
        Assert.Equal("**elseif** *expression*", Md("<b>elseif</b><tt>&nbsp;</tt><i>expression</i>"));
        Assert.Equal("ab", Md("a<code></code>b"));
    }

    [Fact]
    public void MarkupCharactersInProse_AreEscaped_ButAnUnderscoreInsideAWordIsNot()
    {
        Assert.Equal("cv\\*m\\*der(T) with m_flow, \\_start\\_ and \\`x\\`", Md("cv*m*der(T) with m_flow, _start_ and `x`"));
        Assert.Equal("a\n\\| b \\| c", Md("a<br>| b | c"));
    }

    [Fact]
    public void APipeInACell_IsEscapedOnce_WhetherProseOrCode()
    {
        Assert.Equal("| a | b |\n| --- | --- |\n| x \\| y | `p\\|q` |", Md("<table><tr><td>a<td>b<tr><td>x | y<td><code>p|q</code></table>"));
    }

    [Fact]
    public void ALinkWithASpaceForItsLabel_KeepsTheSpace()
    {
        Assert.Equal("A **u** first", Md("A<b><a href=\"u\"> </a></b>first"));
    }

    [Fact]
    public void Code_WithBackticks_IsFencedLongerThanThem()
    {
        Assert.Equal("``a`b``", Md("<code>a`b</code>"));
        Assert.Equal("`` `a ``", Md("<code>`a</code>"));
    }

    [Fact]
    public void SubAndSup_StayAsHtml()
    {
        // A space inside the tag's edge is a space beside it, as a browser shows it.
        Assert.Equal("x<sub>i</sub> m <sup>2</sup>", Md("x<sub>i</sub> m<sup> 2</sup><sup></sup>"));
        Assert.Equal("G <sub>dif</sub> a", Md("G<sub> dif </sub>a<sup> </sup>"));
    }

    [Fact]
    public void Q_IsQuoted()
    {
        Assert.Equal("say \"hi\"", Md("say <q>hi</q>"));
    }

    // ---- links and images ---------------------------------------------------------------------------

    [Fact]
    public void ModelicaClassLinks_KeepTheirScheme()
    {
        Assert.Equal("See [PID](modelica://Modelica.Blocks.Continuous.PID).",
            Md("See <a href=\"modelica://Modelica.Blocks.Continuous.PID\">PID</a>."));
    }

    [Fact]
    public void LinkWithinThePage_AndNamedAnchor_AreText()
    {
        Assert.Equal("see refs and here", Md("see <a href=\"#refs\">refs</a> and <a name=\"x\">here</a>"));
    }

    [Fact]
    public void Link_WhoseTextIsItsTarget_IsWrittenOnce()
    {
        Assert.Equal("Visit https://modelica.org now", Md("Visit <a href=\"https://modelica.org\">https://modelica.org</a> now"));
        Assert.Equal("Mail a@b.c", Md("Mail <a href=\"mailto:a@b.c\">a@b.c</a>"));
    }

    [Fact]
    public void Link_WithNoText_IsItsTarget()
    {
        Assert.Equal("go https://x.org", Md("go <a href=\"https://x.org\"> </a>"));
    }

    [Fact]
    public void Link_KeepsOuterSpacesOutside_AndALineBreakInItsTextIsASpace()
    {
        Assert.Equal("a [b c](u) d", Md("a<a href=\"u\"> b<br>c </a>d"));
    }

    [Fact]
    public void Link_FormattedText_IsKept()
    {
        Assert.Equal("[**Bold**](u)", Md("<a href=\"u\"><b>Bold</b></a>"));
    }

    [Fact]
    public void Destination_WithSpacesOrBrackets_IsAngleBracketed()
    {
        Assert.Equal("[a](<my file (1).pdf>)", Md("<a href=\"my file (1).pdf\">a</a>"));
        Assert.Equal("[a](<x%3Ey z>)", Md("<a href=\"x&gt;y z\">a</a>"));
    }

    [Fact]
    public void Images_UseAltText_OrTheirFileName()
    {
        Assert.Equal("![Bode plot](modelica://Modelica/Resources/Images/bode.png)",
            Md("<img src=\"modelica://Modelica/Resources/Images/bode.png\" alt=\"Bode plot\" border=\"0\">"));
        Assert.Equal("![eq.png](modelica://Modelica/Resources/Images/eq.png)",
            Md("<img src=\"modelica://Modelica/Resources/Images/eq.png\">"));
        Assert.Equal("![x.png](C:\\img\\x.png)", Md("<img src=\"C:\\img\\x.png\" alt=\" \">"));
        Assert.Equal("a b", Md("a <img alt=\"no source\"> b"));
    }

    [Fact]
    public void RewriteTarget_ReplacesLinksAndImages_WhereItAnswers()
    {
        string? Rewrite(string target) =>
            target.StartsWith("modelica://Lib/", StringComparison.Ordinal) ? "/root/" + target["modelica://Lib/".Length..] : null;

        Assert.Equal("[data](/root/Resources/d.txt) [cls](modelica://Lib.A) ![p.png](/root/Resources/p.png)",
            Md("<a href=\"modelica://Lib/Resources/d.txt\">data</a> <a href=\"modelica://Lib.A\">cls</a> <img src=\"modelica://Lib/Resources/p.png\">",
                Rewrite));
    }

    [Fact]
    public void RewriteTarget_OfALinkWhoseTextIsItsTarget_GivesTheNewTargetOnce()
    {
        Assert.Equal("see /root/d.txt", Md("see <a href=\"modelica://Lib/d.txt\">modelica://Lib/d.txt</a>", _ => "/root/d.txt"));
    }

    [Fact]
    public void RewriteTarget_IsNotAskedAboutAnchors()
    {
        var asked = new List<string>();
        Md("<a href=\"#x\">x</a><a name=\"y\">y</a>", t => { asked.Add(t); return null; });
        Assert.Empty(asked);
    }

    // ---- lists --------------------------------------------------------------------------------------

    [Fact]
    public void UnorderedList_WithUnclosedItems()
    {
        Assert.Equal("Intro\n\n- one\n- two\n- three\n\nAfter",
            Md("<p>Intro<ul><li>one<li>two</li><LI>three</ul><p>After"));
    }

    [Fact]
    public void OrderedList_NumbersFromItsStart()
    {
        Assert.Equal("1. a\n2. b", Md("<ol><li>a</li><li>b</li></ol>"));
        Assert.Equal("3. a\n4. b", Md("<ol start=\"3\"><li>a<li>b</ol>"));
        Assert.Equal("1. a", Md("<ol start=\"x\"><li>a</ol>"));
    }

    [Fact]
    public void NestedLists_AreIndented()
    {
        Assert.Equal("- a\n  - a1\n  - a2\n- b\n  1. b1",
            Md("<ul><li>a<ul><li>a1<li>a2</ul><li>b<ol><li>b1</ol></ul>"));
    }

    [Fact]
    public void ListItem_WithParagraphs_KeepsThemUnderTheItem()
    {
        Assert.Equal("- first\n  second\n- next",
            Md("<ul><li><p>first</p><p>second</p></li><li>next</li></ul>"));
    }

    [Fact]
    public void ListItem_WithACodeBlock_KeepsBlankLinesUnindented()
    {
        Assert.Equal("- item\n  ```\n  a\n\n  b\n  ```",
            Md("<ul><li>item<pre>a\n\nb</pre></ul>"));
    }

    [Fact]
    public void ContentBeforeTheFirstItem_ComesBeforeTheList_AndEmptyItemsAreDropped()
    {
        Assert.Equal("stray\n\n- real\n- tail", Md("<ul>stray<li>real<li> </li>tail</ul>"));
        Assert.Equal(string.Empty, Md("<ul><li></li></ul>"));
    }

    [Fact]
    public void ParagraphsBetweenItems_BelongToTheItemBefore()
    {
        Assert.Equal("1. one\n   more about one\n2. two", Md("<ol><li>one</li><p>more about one</p><li>two</li></ol>"));
    }

    [Fact]
    public void LineBreaksAndTabsInATarget_AreNotPartOfIt()
    {
        Assert.Equal("[C](modelica://Lib.C) ![i.png](a/i.png)", Md("<a href=\"modelica://\n  Lib.C\">C</a> <img src=\"a/\ti.png\">"));
    }

    [Fact]
    public void ProseThatStartsALineLikeAListOrHeading_IsEscaped()
    {
        Assert.Equal("a\n\\- b\n\\# c\n1\\. d\n12\\) e\n\\> f\n\\* g\n-x\n**bold**\n#x\n1.5 h\n7",
            Md("a<br>- b<br># c<br>1. d<br>12) e<br>&gt; f<br>* g<br>-x<br><b>bold</b><br>#x<br>1.5 h<br>7"));
    }

    [Fact]
    public void ALineThatIsARule_IsEscaped_SoTheLineAboveIsNoHeading()
    {
        // A star or underscore is escaped wherever it is, so those lines need nothing more.
        Assert.Equal("a\n\\---\nb\n\\===\nc\n\\- - -\n\\*\\*\\*\n\\_\n--x", Md("a<br>---<br>b<br>===<br>c<br>- - -<br>***<br>_<br>--x"));
    }

    [Fact]
    public void ARuleInAListItem_HasABlankLineBeforeIt()
    {
        Assert.Equal("- text\n\n  ---\n  more", Md("<ul><li>text<hr>more</ul>"));
    }

    [Fact]
    public void AOneCellFrameRoundACodeBlockOrTable_IsReadAsWhatItFrames()
    {
        Assert.Equal("```\ny = k*u\n```", Md("<table border=\"1\"><tr><td><pre>y = k*u</pre></td></tr></table>"));
        Assert.Equal("| a | b |\n| --- | --- |", Md("<table><tr><td><table><tr><td>a<td>b</table></td></tr></table>"));
    }

    [Fact]
    public void AStrayClosingTagInACell_DoesNotCloseTheTable()
    {
        Assert.Equal("- item\n\n  | a | b |\n  | --- | --- |\n  | c | d |",
            Md("<ul><li>item<table><tr><td>a</li><td>b</div><tr><td>c<td>d</table></ul>"));
    }

    [Fact]
    public void ACellIsNotEscaped_ForNoCellIsReadAsAList()
    {
        Assert.Equal("| n | v |\n| --- | --- |\n| 1 | 1. |", Md("<table><tr><td>n<td>v<tr><td>1<td>1.</table>"));
    }

    [Fact]
    public void ATableInAListItem_HasABlankLineRoundIt()
    {
        Assert.Equal("- If x:\n\n  | a | b |\n  | --- | --- |\n\n  after\n- next",
            Md("<ul><li>If x:<table><tr><td>a<td>b</table>after<li>next</ul>"));
    }

    [Fact]
    public void ACodeSpanRoundALink_IsTheLinkWithItsLabelInCode()
    {
        Assert.Equal("the [`PID`](modelica://Lib.PID) block", Md("the <code><a href=\"modelica://Lib.PID\">PID</a></code> block"));
        Assert.Equal("see [A](u) and [B](v)", Md("see <code><a href=\"u\">A</a> and <a href=\"v\">B</a></code>"));
    }

    [Fact]
    public void ItemOutsideAList_IsItsContent()
    {
        Assert.Equal("loose", Md("<li>loose</li>"));
    }

    [Fact]
    public void DefinitionList_IsTermThenDefinition()
    {
        Assert.Equal("- **k**\n  Gain of the block\n- **T**\n  Time constant\ntrailing",
            Md("<dl><dt>k<dd>Gain of the block<dt><b>T</b></dt><dd>Time constant</dd><dt> </dt>trailing</dl>"));
    }

    // ---- code blocks and quotes ---------------------------------------------------------------------

    [Fact]
    public void Pre_IsAFence_WithItsTextAsWritten()
    {
        Assert.Equal("```\nmodel M\n  Real x = 1 < 2;\nend M;\n```",
            Md("<pre>\nmodel M\n  Real <b>x</b> = 1 &lt; 2;   \nend M;\n\n</pre>"));
    }

    [Fact]
    public void Pre_BrIsANewline_AndNbspASpace()
    {
        Assert.Equal("```\na\n b\n```", Md("<pre>a<br>&nbsp;b</pre>"));
    }

    [Fact]
    public void Pre_WithBackticks_HasALongerFence()
    {
        Assert.Equal("````\na ``` b\n````", Md("<pre>a ``` b</pre>"));
    }

    [Fact]
    public void EmptyPre_IsDropped()
    {
        Assert.Equal("x", Md("x<pre> \n </pre>"));
    }

    [Fact]
    public void Blockquote_AroundOnlyACodeBlock_IsJustTheFence()
    {
        Assert.Equal("Equation:\n\n```\ny = k*u\n```", Md("<p>Equation:</p><blockquote>\n<pre>y = k*u</pre>\n</blockquote>"));
    }

    [Fact]
    public void Blockquote_OfProse_IsQuoted()
    {
        Assert.Equal("> one\n>\n> two", Md("<blockquote><p>one</p><p>two</p></blockquote>"));
        Assert.Equal(string.Empty, Md("<blockquote> </blockquote>"));
    }

    [Fact]
    public void HorizontalRule()
    {
        Assert.Equal("a\n\n---\n\nb", Md("a<hr size=\"1\">b"));
    }

    [Fact]
    public void InlineTagAroundBlocks_IsReadAsItsBlocks()
    {
        Assert.Equal("one\n\ntwo", Md("<font size=\"2\"><p>one</p><p>two</p></font>"));
        Assert.Equal("one\n\ntwo", Md("<div><div>one</div>two</div>"));
    }

    // ---- tables -------------------------------------------------------------------------------------

    [Fact]
    public void SimpleTable_IsAPipeTable()
    {
        const string html = """
            <table border="1" cellspacing="0" cellpadding="2">
              <tr><th>Name</th><th>Meaning</th></tr>
              <tr><td>k</td><td>gain</td></tr>
              <tr><td valign="top">T</td><td>time <b>constant</b></td></tr>
            </table>
            """;
        Assert.Equal("| Name | Meaning |\n| --- | --- |\n| k | gain |\n| T | time **constant** |", Md(html));
    }

    [Fact]
    public void Table_WithUnclosedRowsAndCells_AndTbody()
    {
        Assert.Equal("| a | b |\n| --- | --- |\n| c | d |",
            Md("<table><tbody><tr><td>a<td>b<tr><td>c<td>d</tbody></table>"));
    }

    [Fact]
    public void Table_ShortRows_ArePadded_AndPipesEscaped()
    {
        Assert.Equal("| a | b |\n| --- | --- |\n| x\\|y |  |", Md("<table><tr><td>a<td>b<tr><td>x|y</table>"));
    }

    [Fact]
    public void Table_CellParagraphsAndListsAndBreaks_AreBrJoined()
    {
        Assert.Equal("| a | b |\n| --- | --- |\n| p1<br>p2 | - x<br>- y<br>z<br>w |",
            Md("<table><tr><td>a<td>b<tr><td><p>p1</p><p>p2</p><td><ul><li>x<li>y</ul>z<br>w</table>"));
    }

    [Fact]
    public void Table_Caption_IsBoldBeforeIt()
    {
        Assert.Equal("**Parameters**\n\n| a | b |\n| --- | --- |\n| 1 | 2 |",
            Md("<table><caption>Parameters</caption><tr><td>a<td>b<tr><td>1<td>2</table>"));
    }

    [Fact]
    public void OneCellTable_IsLayout_AndReadAsItsContent()
    {
        Assert.Equal("![eq.png](eq.png)", Md("<table border=\"0\"><tr><td><img src=\"eq.png\"></td></tr></table>"));
    }

    [Fact]
    public void Table_WithNoRows_IsItsOtherContent()
    {
        Assert.Equal("**c**\n\nloose", Md("<table><caption>c</caption>loose</table>"));
        Assert.Equal(string.Empty, Md("<table><tr></tr></table>"));
    }

    [Fact]
    public void Table_WithASpannedCell_StaysHtml_ReducedToItsStructure()
    {
        const string html = """
            <table border="1" cellpadding="2"><tr><th colspan="2" align="left">Version</th></tr>
            <tr><td rowspan=3>1.0</td><td>First <b>release</b></td></tr></table>
            """;
        Assert.Equal("<table>\n<tr><th colspan=\"2\">Version</th></tr>\n<tr><td rowspan=\"3\">1.0</td><td>First <b>release</b></td></tr>\n</table>",
            Md(html));
    }

    [Fact]
    public void Table_WithANestedTableOrCodeBlock_StaysHtml()
    {
        Assert.Equal("<table>\n<tr><td>a</td><td><table>\n<tr><td>x</td><td>y</td></tr>\n<tr><td>1</td><td>2</td></tr>\n</table></td></tr>\n</table>",
            Md("<table><tr><td>a<td><table><tr><td>x<td>y<tr><td>1<td>2</table></table>"));
        Assert.Equal("<table>\n<tr><td>a</td><td><pre>c<br><br>  d &lt; e</pre></td></tr>\n</table>",
            Md("<table><tr><td>a<td><pre>\nc\n\n  d &lt; e</pre></table>"));
    }

    [Fact]
    public void Table_KeptAsHtml_IsHtmlThroughout_WithItsTargetsRewritten()
    {
        // A Markdown link inside an HTML block is text to a Markdown reader, so the cells stay HTML.
        Assert.Equal("<table><caption>Cap</caption>\n<tr><td colspan=\"2\"><a href=\"/r/x\">x &amp; y</a> <img src=\"/r/i.png\" alt=\"I\"> " +
                     "<img> <code>k</code><br>é</td></tr>\n<tr><td><ol start=\"2\"><li>one</li></ol></td><td>by <a href=\"mailto:a@b\">a</a> " +
                     "at anchor</td></tr>\n</table>",
            Md("<table border=\"1\"><caption>Cap</caption><tr><td colspan=2 align=left><font color=red><a href=\"modelica://L/x\">x &amp; y</a></font> " +
               "<img src=\"modelica://L/i.png\" alt=\"I\" border=0> <img> <code>k</code><br>&eacute;</td></tr>" +
               "<tr><td><ol start=\"2\"><li>one</ol><td>by <a href=\"mailto:a@b\">a</a> at <a name=\"n\">anchor</a></table>",
               t => t.StartsWith("modelica://L/", StringComparison.Ordinal) ? "/r/" + t["modelica://L/".Length..] : null));
    }

    [Fact]
    public void Table_WithContentBetweenRowsOrCells_StaysHtml_AndKeepsIt()
    {
        Assert.Equal("<table>stray\n<tr><td>a</td><td>b</td></tr>\n</table>", Md("<table>stray<tr><td>a<td>b</table>"));
        Assert.Equal("<table>\n<tr>x<td>a</td><td>b</td></tr>\n</table>", Md("<table><tr>x<td>a<td>b</table>"));
    }

    [Fact]
    public void Table_ColElementsAndWhitespace_AreNotContent()
    {
        Assert.Equal("| a | b |\n| --- | --- |", Md("<table><colgroup><col width=\"10\"></colgroup> <tr> <td>a</td> <td>b</td> </tr> </table>"));
    }

    [Fact]
    public void CellClosingTag_InsideANestedTable_DoesNotCloseTheOuterCell()
    {
        Assert.Equal("<table>\n<tr><td>a<table>\n</table>z</td><td>b</td></tr>\n<tr><td>c</td><td>d</td></tr>\n</table>",
            Md("<table><tr><td>a<table></td></table>z<td>b<tr><td>c<td>d</table>"));
    }

    [Fact]
    public void CellOutsideATable_IsItsContent()
    {
        Assert.Equal("a\n\nb", Md("<tr><td>a</td><td>b</td></tr>"));
    }

    // ---- Modelica string escapes --------------------------------------------------------------------

    [Fact]
    public void FromDocumentationString_ReadsModelicaEscapes()
    {
        Assert.Equal("[PID](modelica://Modelica.Blocks.Continuous.PID)",
            HtmlToMarkdown.FromDocumentationString("<html><a href=\\\"modelica://Modelica.Blocks.Continuous.PID\\\">PID</a></html>"));
        Assert.Equal(string.Empty, HtmlToMarkdown.FromDocumentationString(null));
    }

    // ---- a whole MSL-shaped document ----------------------------------------------------------------

    [Fact]
    public void MslShapedDocument()
    {
        const string html = """
            <html>
            <p>
            This blocks defines the transfer function between the input u and
            the output y as <em>first order</em> system:
            </p>
            <blockquote><pre>
                       k
                y = ------------ * u
                    T * s + 1
            </pre></blockquote>
            <p>
            If you would like to be able to change easily between different
            transfer functions, use instead block
            <a href="modelica://Modelica.Blocks.Continuous.TransferFunction">TransferFunction</a>.
            </p>
            <h4>Example</h4>
            <ul>
            <li> parameter: k = 0.3</li>
            <li> parameter: T = 0.4
            </ul>
            <p>
            <img src="modelica://Modelica/Resources/Images/Blocks/FirstOrder.png"
                 alt="FirstOrder.png">
            </p>
            </html>
            """;

        const string expected = """
            This blocks defines the transfer function between the input u and the output y as *first order* system:

            ```
                       k
                y = ------------ * u
                    T * s + 1
            ```

            If you would like to be able to change easily between different transfer functions, use instead block [TransferFunction](modelica://Modelica.Blocks.Continuous.TransferFunction).

            #### Example

            - parameter: k = 0.3
            - parameter: T = 0.4

            ![FirstOrder.png](modelica://Modelica/Resources/Images/Blocks/FirstOrder.png)
            """;

        Assert.Equal(expected.Replace("\r\n", "\n"), Md(html.Replace("\r\n", "\n")));
    }
}
