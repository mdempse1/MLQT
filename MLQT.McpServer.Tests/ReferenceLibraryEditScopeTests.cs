using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// A library loaded for reference is a vendor's code, loaded so references into it resolve, and MLQT
/// never writes it - readable or not. The desktop app has never formatted or annotated one; the MCP
/// server's editing tools asked only whether a class was read-only, so they edited and formatted a
/// readable reference library. Each test fails if <c>ReadOnlyClassGuard</c> or <c>mlqt_format</c>'s
/// library check stops asking <c>ReferenceOnlyScope</c>.
/// </summary>
public class ReferenceLibraryEditScopeTests
{
    private static readonly string Vendors = """
        within;
        package V "v"
          model C "c"
            parameter Real k = 1 "gain";
          end C;
        end V;
        """.Replace("\r\n", "\n");

    private static async Task<string> LoadReference(TestHost h)
    {
        var dir = h.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = Vendors });
        var library = await h.Libraries.AddLibraryFromDirectoryAsync(dir);
        library.IsReferenceOnly = true;
        return Path.Combine(dir, "package.mo");
    }

    private static EditClassTools Edit(TestHost h) =>
        new(h.Libraries, h.Repositories, h.CustomDictionary, h.DictionaryManager, h.Resources, h.Session);

    private static WriteFormatTools WriteFormat(TestHost h) =>
        new(h.Libraries, h.Repositories, h.Resources, h.Session);

    [Fact]
    public async Task EditingAReferenceLibrarysClass_IsRefused_AndNothingIsWritten()
    {
        using var host = new TestHost();
        var file = await LoadReference(host);
        var before = await File.ReadAllTextAsync(file);

        var err = ToolAssert.Error(await Edit(host).EditClass("V.C",
            [new ClassEditOperation { Op = "replace", Old = "k = 1", New = "k = 2" }]));

        Assert.Contains("loaded for reference", err.Error);
        Assert.Equal(before, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task ReplacingAReferenceLibrarysClass_IsRefused()
    {
        using var host = new TestHost();
        await LoadReference(host);

        var err = ToolAssert.Error(await WriteFormat(host).WriteClass(
            [new ClassToWrite { ParentId = "V", Source = "model C \"c\"\n  parameter Real k = 3 \"gain\";\nend C;" }],
            replace: true));

        Assert.Contains("loaded for reference", err.Error);
    }

    [Fact]
    public async Task FormattingAReferenceLibrary_OrOneOfItsClasses_IsRefused()
    {
        using var host = new TestHost();
        await LoadReference(host);
        var tools = WriteFormat(host);

        Assert.Contains("loaded for reference", ToolAssert.Error(await tools.Format(library: "V")).Error);
        Assert.Contains("loaded for reference", ToolAssert.Error(await tools.Format(classId: "V.C")).Error);
    }

    [Fact]
    public async Task TheSameLibrary_NotMarkedReferenceOnly_IsEdited()
    {
        // The control: the refusals above are about the mark, not the fixture.
        using var host = new TestHost();
        await LoadReference(host);
        host.Libraries.Libraries.Single(l => l.Name == "V").IsReferenceOnly = false;

        ToolAssert.Ok<EditClassResult>(await Edit(host).EditClass("V.C",
            [new ClassEditOperation { Op = "replace", Old = "k = 1", New = "k = 2" }]));
    }
}
