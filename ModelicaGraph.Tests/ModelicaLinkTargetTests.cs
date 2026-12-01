using ModelicaGraph;
using ModelicaGraph.DataTypes;
using Xunit;

namespace ModelicaGraph.Tests;

/// <summary>
/// <see cref="GraphBuilder.ResolveModelicaLinkTarget"/>: the file a <c>modelica://</c> link in a class's
/// documentation leads to, as the MCP server's documentation view gives it - resolved as every other
/// resource is, with what a link carries and a path does not read first, and never a file outside the
/// library it names.
/// </summary>
public class ModelicaLinkTargetTests : IDisposable
{
    private readonly string _root;
    private readonly string _library;
    private readonly List<LibraryInfo> _libraries;

    public ModelicaLinkTargetTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "mlqt-link-" + Guid.NewGuid().ToString("N"));
        _library = Path.Combine(_root, "Lib");
        Directory.CreateDirectory(Path.Combine(_library, "Resources", "Images"));
        Directory.CreateDirectory(Path.Combine(_library, "Sub"));
        File.WriteAllText(Path.Combine(_library, "Resources", "Images", "a.png"), "png");
        File.WriteAllText(Path.Combine(_library, "Resources", "My Notes.txt"), "notes");
        File.WriteAllText(Path.Combine(_library, "Sub", "s.txt"), "sub");
        File.WriteAllText(Path.Combine(_root, "outside.txt"), "outside");
        _libraries = [new LibraryInfo("Lib", _library)];
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private string? Resolve(string uri) => GraphBuilder.ResolveModelicaLinkTarget(uri, _libraries, null);

    private string InLibrary(params string[] parts) => Path.GetFullPath(Path.Combine([_library, .. parts]));

    [Fact]
    public void AResourceThatIsThere_IsItsFile()
    {
        Assert.Equal(InLibrary("Resources", "Images", "a.png"), Resolve("modelica://Lib/Resources/Images/a.png"));
        Assert.Equal(InLibrary("Sub", "s.txt"), Resolve("modelica://Lib.Sub/s.txt"));
    }

    [Fact]
    public void AFragmentOrQuery_IsNotPartOfThePath()
    {
        Assert.Equal(InLibrary("Resources", "Images", "a.png"), Resolve("modelica://Lib/Resources/Images/a.png#top"));
        Assert.Equal(InLibrary("Resources", "Images", "a.png"), Resolve("modelica://Lib/Resources/Images/a.png?x=1"));
    }

    [Fact]
    public void PercentEncoding_IsRead()
    {
        Assert.Equal(InLibrary("Resources", "My Notes.txt"), Resolve("modelica://Lib/Resources/My%20Notes.txt"));
    }

    [Theory]
    [InlineData("modelica://Lib/Resources/Images/missing.png")]   // not there
    [InlineData("modelica://Lib/../outside.txt")]                 // there, but outside the library
    [InlineData("modelica://Lib/Resources/../../outside.txt")]
    [InlineData("modelica://Lib/%2E%2E/outside.txt")]             // the same, percent-encoded
    [InlineData("modelica://NotLoaded/Resources/a.png")]          // a library not loaded
    [InlineData("modelica://Lib.Sub")]                            // a class link
    [InlineData("modelica://Lib.Sub#doc")]
    [InlineData("https://modelica.org/x.png")]                    // not a modelica:// link
    public void AnythingElse_IsNull(string uri) => Assert.Null(Resolve(uri));
}
