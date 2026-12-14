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

    // The user's library U, and a reference library V that uses one of its classes - a rename or move
    // of U.A rewrites V's reference to it.
    private static async Task<(string Users, string Vendors)> LoadUsedByReference(TestHost h, bool markReference = true)
    {
        var users = h.WriteLibraryDir(new Dictionary<string, string>
        {
            ["package.mo"] = "within;\npackage U \"u\"\n  model A \"a\"\n    Real x;\n  end A;\n  package Q \"q\"\n  end Q;\nend U;\n"
        });
        var vendors = h.WriteLibraryDir(new Dictionary<string, string>
        {
            ["package.mo"] = "within;\npackage W \"w\"\n  model D \"d\"\n    U.A a;\n  end D;\nend W;\n"
        });
        await h.Libraries.AddLibraryFromDirectoryAsync(users);
        var library = await h.Libraries.AddLibraryFromDirectoryAsync(vendors);
        library.IsReferenceOnly = markReference;
        await new DependencyTools(h.Libraries, h.Impact, h.Resources, h.Session).AnalyzeDependencies();
        return (Path.Combine(users, "package.mo"), Path.Combine(vendors, "package.mo"));
    }

    private static EditTools Refactor(TestHost h) => new(h.Libraries, h.Resources, h.Session, h.Repositories);

    [Fact]
    public async Task RenamingOrMovingAClassAReferenceLibraryUses_IsRefused_AndNothingIsWritten()
    {
        using var host = new TestHost();
        var (users, vendors) = await LoadUsedByReference(host);
        var (usersBefore, vendorsBefore) = (await File.ReadAllTextAsync(users), await File.ReadAllTextAsync(vendors));

        var rename = ToolAssert.Error(await Refactor(host).RenameClass("U.A", "B"));
        var move = ToolAssert.Error(await Refactor(host).MoveClass("U.A", "U.Q"));

        Assert.Contains("loaded for reference", rename.Error);
        Assert.Contains("'W'", rename.Error);
        Assert.Contains("loaded for reference", move.Error);
        Assert.Equal(usersBefore, await File.ReadAllTextAsync(users));
        Assert.Equal(vendorsBefore, await File.ReadAllTextAsync(vendors));
    }

    [Fact]
    public async Task RenamingAClassALibraryOfTheUsersUses_RewritesIt()
    {
        // The control: the refusal is about the mark.
        using var host = new TestHost();
        var (_, vendors) = await LoadUsedByReference(host, markReference: false);

        ToolAssert.Ok<RenameClassResult>(await Refactor(host).RenameClass("U.A", "B"));

        Assert.Contains("U.B a;", await File.ReadAllTextAsync(vendors));
    }

    [Fact]
    public async Task AReload_KeepsALibrarysReferenceMark()
    {
        // A host's mark is not in the path a directly loaded library is reloaded from: lost, the
        // vendor's library came back as the user's, to be checked, formatted and edited.
        using var host = new TestHost();
        await LoadReference(host);
        var session = new SessionTools(host.Libraries, host.Repositories, host.Resources, host.Session);

        Assert.IsNotType<ToolError>(await session.Reload());
        Assert.IsNotType<ToolError>(await session.Reload("V"));

        Assert.True(host.Libraries.Libraries.Single(l => l.Name == "V").IsReferenceOnly);
        Assert.Contains("loaded for reference", ToolAssert.Error(await Edit(host).EditClass("V.C",
            [new ClassEditOperation { Op = "replace", Old = "k = 1", New = "k = 2" }])).Error);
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
