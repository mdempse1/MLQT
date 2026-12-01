using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// mlqt_get_class's documentation view in Markdown, its default: plain text lost every paragraph, list
/// item and link target, and deleted the code blocks outright, so an agent got prose it could not follow.
/// </summary>
public class DocumentationMarkdownTests
{
    // Written as Modelica source writes it, escapes and all.
    private const string Package = """
        within;
        package D "d"
          partial model Base "the base"
            Real x;
            annotation (Documentation(info = "<html><p>Base: see <a href=\"modelica://D.Leaf\">Leaf</a>.</p><pre>y = k*u;</pre></html>"));
          end Base;
          model Leaf "a leaf"
            extends Base;
            annotation (Documentation(info = "<html>
        <p>What it does:</p>
        <ul><li>one<li>two</ul>
        <p><img src=\"modelica://D/Resources/Images/there.png\" alt=\"There\">
        <img src=\"modelica://D/Resources/Images/missing.png\" alt=\"Missing\">
        <a href=\"modelica://NotLoaded/Resources/x.txt\">elsewhere</a>
        <a href=\"modelica://D/Resources/Images/there.png#detail\">fragment</a>
        <a href=\"modelica://D/Resources/My%20Notes.txt\">encoded</a>
        <a href=\"modelica://D/../outside.txt\">climbs out</a></p>
        </html>", revisions = "<html><table><tr><th>Version</th><th>Note</th></tr><tr><td>1.0</td><td>first</td></tr></table></html>"));
          end Leaf;
        end D;
        """;

    private static (ViewTools Tools, string Dir) Load(TestHost host)
    {
        var root = host.WriteLibraryDir(new Dictionary<string, string>
        {
            [Path.Combine("D", "package.mo")] = Package.ReplaceLineEndings("\n"),
            [Path.Combine("D", "Resources", "Images", "there.png")] = "png",
            [Path.Combine("D", "Resources", "My Notes.txt")] = "notes",
            // Beside the library, not in it: a link climbing out with ".." must not be followed to it.
            ["outside.txt"] = "outside",
        });
        var dir = Path.Combine(root, "D");
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return (new ViewTools(host.Libraries), dir);
    }

    [Fact]
    public void MarkdownIsTheDefault_AndKeepsTheStructure()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        var doc = ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("D.Leaf"));

        Assert.Equal("markdown", doc.Format);
        Assert.StartsWith("What it does:\n\n- one\n- two\n\n", doc.Info);
        Assert.Equal("| Version | Note |\n| --- | --- |\n| 1.0 | first |", doc.Revisions);
    }

    [Fact]
    public void AResourceThatIsThere_IsGivenAsItsFile_AndOneThatIsNot_AsWritten()
    {
        using var host = new TestHost();
        var (tools, dir) = Load(host);

        var info = ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("D.Leaf")).Info!;

        var there = Path.GetFullPath(Path.Combine(dir, "Resources", "Images", "there.png"));
        Assert.Contains($"![There]({there})", info);
        Assert.Contains("![Missing](modelica://D/Resources/Images/missing.png)", info);
        Assert.Contains("[elsewhere](modelica://NotLoaded/Resources/x.txt)", info);
    }

    [Fact]
    public void ALinksFragmentAndPercentEncoding_AreRead_AndOneClimbingOutOfItsLibrary_IsNotFollowed()
    {
        using var host = new TestHost();
        var (tools, dir) = Load(host);

        var info = ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("D.Leaf")).Info!;

        Assert.Contains($"[fragment]({Path.GetFullPath(Path.Combine(dir, "Resources", "Images", "there.png"))})", info);
        Assert.Contains($"[encoded](<{Path.GetFullPath(Path.Combine(dir, "Resources", "My Notes.txt"))}>)", info);
        Assert.Contains("[climbs out](modelica://D/../outside.txt)", info);
    }

    [Fact]
    public void HtmlAndText_GiveTheStringsValue_NotItsEscapes()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        var html = ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("D.Base", format: "html")).Info!;

        Assert.Contains("<a href=\"modelica://D.Leaf\">Leaf</a>", html);
        Assert.DoesNotContain("\\\"", html);
    }

    [Fact]
    public void TheBases_AreMarkdownToo_AndAClassLinkKeepsItsScheme()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        var doc = ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("D.Leaf", includeBases: true));

        Assert.Equal("Base: see [Leaf](modelica://D.Leaf).\n\n```\ny = k*u;\n```", Assert.Single(doc.Bases!).Info);
    }

    [Theory]
    [InlineData("MARKDOWN", "markdown")]
    [InlineData("md", "markdown")]
    [InlineData("Text", "text")]
    [InlineData("HTML", "html")]
    public void TheFormat_IsReadWhateverItsCase_AndAnUnknownOneIsMarkdown(string asked, string given)
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        Assert.Equal(given, ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("D.Leaf", format: asked)).Format);
    }

    [Fact]
    public void Text_IsStillTheWordsAlone()
    {
        using var host = new TestHost();
        var (tools, _) = Load(host);

        var doc = ToolAssert.Ok<ClassDocumentationResult>(tools.GetClassDocumentation("D.Base", format: "text"));

        Assert.Equal("Base: see Leaf .", doc.Info);
    }

    [Fact]
    public void AMarkdownCut_EndsAtABlock()
    {
        var text = "first paragraph\n\nsecond paragraph that runs on";
        Assert.Equal("first paragraph", ViewTools.CutAt(text, 25, ViewTools.DocumentationFormats.Markdown));
    }

    [Fact]
    public void AMarkdownCut_InsideACodeBlock_ClosesIt()
    {
        var text = "intro\n\n````\nline one\nline two\nline three\n````";
        Assert.Equal("intro\n\n````\nline one\n````", ViewTools.CutAt(text, 27, ViewTools.DocumentationFormats.Markdown));
    }

    [Fact]
    public void AMarkdownCut_ThatWouldLoseMostOfWhatFits_IsNotMovedBack()
    {
        var text = "a\n\n" + new string('b', 100);
        Assert.Equal("a\n\n" + new string('b', 47), ViewTools.CutAt(text, 50, ViewTools.DocumentationFormats.Markdown));
    }

    [Fact]
    public void AMarkdownTextThatFits_IsNotCut()
    {
        Assert.Equal("short", ViewTools.CutAt("short", 50, ViewTools.DocumentationFormats.Markdown));
    }

    [Fact]
    public void ABaseOverTheCap_IsCutAsMarkdown()
    {
        var paragraphs = string.Concat(Enumerable.Range(0, 2_000).Select(i => $"<p>para {i}</p>"));
        var package = "within;\npackage H \"h\"\n  partial model Big \"big\"\n    Real x;\n" +
                      $"    annotation (Documentation(info = \"<html>{paragraphs}</html>\"));\n  end Big;\n" +
                      "  model Leaf \"leaf\"\n    extends Big;\n  end Leaf;\nend H;\n";
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();

        var cut = Assert.Single(ToolAssert.Ok<ClassDocumentationResult>(
            new ViewTools(host.Libraries).GetClassDocumentation("H.Leaf", includeBases: true)).Bases!).Info!;

        var body = cut[..cut.IndexOf("\n\n... (cut at", StringComparison.Ordinal)];
        Assert.Matches(@"para \d+$", body);
    }

    [Fact]
    public void ABaseCutInsideACodeBlock_ClosesIt_AndTheNoteIsNotOnTheClosingLine()
    {
        // A note on the line that closes a code block stops it closing it, and the rest reads as code.
        var lines = string.Concat(Enumerable.Range(0, 2_000).Select(i => $"line {i}\\n"));
        var package = "within;\npackage C \"c\"\n  partial model Big \"big\"\n    Real x;\n" +
                      $"    annotation (Documentation(info = \"<html><pre>{lines}</pre></html>\"));\n  end Big;\n" +
                      "  model Leaf \"leaf\"\n    extends Big;\n  end Leaf;\nend C;\n";
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = package });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();

        var cut = Assert.Single(ToolAssert.Ok<ClassDocumentationResult>(
            new ViewTools(host.Libraries).GetClassDocumentation("C.Leaf", includeBases: true)).Bases!).Info!;

        Assert.Matches(@"\n```\n\n\.\.\. \(cut at \d+ characters; ask for C\.Big's documentation view\)$", cut);
        Assert.Equal(2, cut.Split('\n').Count(l => l.StartsWith("```", StringComparison.Ordinal)));
    }
}
