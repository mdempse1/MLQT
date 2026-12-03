using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// A file changed on disk after MLQT read it is not written over. The server watches no files, and
/// every write tool composes its edit from the text it read, so an edit to a class whose file sed, a
/// script or a pull had changed put the old text back: a parameter set by hand was silently reset by
/// the next mlqt_edit_class, and only a simulation result showed it.
/// </summary>
public class ExternalChangeGuardTests
{
    private const string Package =
        "within;\npackage P \"p\"\n  model M \"m\"\n    parameter Real k = 1 \"gain\";\n    Real a;\n  equation\n" +
        "    a = k;\n  end M;\nend P;\n";

    private static string Load(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Package });
        h.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return Path.Combine(dir, "package.mo");
    }

    private static EditClassTools Edit(TestHost h) =>
        new(h.Libraries, h.Repositories, h.CustomDictionary, h.DictionaryManager, h.Resources, h.Session);

    private static WriteFormatTools WriteFormat(TestHost h) =>
        new(h.Libraries, h.Repositories, h.Resources, h.Session);

    private static ClassEditOperation Replace(string old, string @new) => new() { Op = "replace", Old = old, New = @new };

    /// <summary>The change a script makes: new text, and a write time the load did not see.</summary>
    private static void ChangeOutsideMlqt(string file, string from, string to)
    {
        var before = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, File.ReadAllText(file).Replace(from, to));
        File.SetLastWriteTimeUtc(file, before.AddSeconds(2));
    }

    [Fact]
    public async Task AnEdit_ToAFileChangedOutsideMlqt_IsRefused_AndTheChangeKept()
    {
        using var host = new TestHost();
        var file = Load(host);
        ChangeOutsideMlqt(file, "k = 1", "k = 5");

        var error = Assert.IsType<ToolError>(await Edit(host).EditClass("P.M", [Replace("Real a;", "Real a \"a\";")]));

        Assert.Contains("changed on disk since MLQT read it", error.Error);
        Assert.Contains("mlqt_session's reload", error.Error);
        Assert.Contains(file, error.Error);
        var text = File.ReadAllText(file);
        Assert.Contains("k = 5", text);
        Assert.DoesNotContain("Real a \"a\";", text);
    }

    [Fact]
    public async Task AfterAReload_TheEditGoesAhead_OnTheChangedText()
    {
        using var host = new TestHost();
        var file = Load(host);
        ChangeOutsideMlqt(file, "k = 1", "k = 5");

        ToolAssert.Ok<ReloadResult>(await new SessionTools(host.Libraries, host.Repositories, host.Resources, host.Session).Reload());
        ToolAssert.Ok<EditClassResult>(await Edit(host).EditClass("P.M", [Replace("Real a;", "Real a \"a\";")]));

        var text = File.ReadAllText(file);
        Assert.Contains("k = 5", text);
        Assert.Contains("Real a \"a\";", text);
    }

    [Fact]
    public async Task MlqtsOwnWrites_DoNotCountAsChanges()
    {
        using var host = new TestHost();
        var file = Load(host);

        ToolAssert.Ok<EditClassResult>(await Edit(host).EditClass("P.M", [Replace("Real a;", "Real a \"a\";")]));
        ToolAssert.Ok<EditClassResult>(await Edit(host).EditClass("P.M", [Replace("k = 1", "k = 2")]));
        ToolAssert.Ok<FormatClassResult>(await WriteFormat(host).Format(classId: "P.M"));

        Assert.Contains("2 \"gain\"", File.ReadAllText(file));
    }

    [Fact]
    public async Task AFormat_OfAFileChangedOutsideMlqt_GoesAhead_AndKeepsTheChange()
    {
        // mlqt_format re-reads the file, so it has nothing to undo: refusing it sent an agent to reload
        // for a change it would have kept. The reload it makes brings the graph up to date.
        using var host = new TestHost();
        var file = Load(host);
        ChangeOutsideMlqt(file, "k = 1", "k = 5");
        File.WriteAllText(file, File.ReadAllText(file).Replace("    Real a;", "Real    a;"));
        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(2));

        var formatted = ToolAssert.Ok<FormatClassResult>(await WriteFormat(host).Format(classId: "P.M"));

        Assert.True(formatted.Changed);
        Assert.Contains("5 \"gain\"", File.ReadAllText(file));
        Assert.Empty(FileWritability.ChangedSinceLoaded(host.Libraries, [file]));
        ToolAssert.Ok<EditClassResult>(await Edit(host).EditClass("P.M", [Replace("Real a;", "Real a \"a\";")]));
    }

    [Fact]
    public void AFileNotInTheGraph_OrNotChanged_IsNotJudged()
    {
        using var host = new TestHost();
        var file = Load(host);
        var newFile = Path.Combine(Path.GetDirectoryName(file)!, "New.mo");

        Assert.Empty(FileWritability.ChangedSinceLoaded(host.Libraries, [file, newFile]));

        File.Delete(file);
        Assert.Equal([file], FileWritability.ChangedSinceLoaded(host.Libraries, [file, newFile]));
    }
}
