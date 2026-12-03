using MLQT.McpServer.Dtos;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

public class CreateLibraryTests
{
    private static SessionTools Session(TestHost h) => new(h.Libraries, h.Repositories, h.Resources, h.Session);

    [Fact]
    public async Task Create_WritesPackageMo_LoadsIt_AndCreateClassWorks()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();

        var res = ToolAssert.Ok<CreateLibraryResult>(
            await Session(host).CreateLibrary("MyLib", dir, description: "my library", version: "1.0.0"));

        Assert.True(res.Loaded);
        var libDir = Path.Combine(dir, "MyLib");
        Assert.True(File.Exists(Path.Combine(libDir, "package.mo")));
        Assert.True(File.Exists(Path.Combine(libDir, "package.order")));

        var content = File.ReadAllText(Path.Combine(libDir, "package.mo"));
        Assert.Contains("package MyLib \"my library\"", content);
        Assert.Contains("version=\"1.0.0\"", content);
        Assert.Contains("end MyLib;", content);

        // The library is loaded and usable as a mlqt_write_class parent.
        Assert.NotNull(host.Libraries.GetModelById("MyLib"));
        var edit = new EditTools(host.Libraries, host.Resources, host.Session);
        ToolAssert.Ok<CreateClassResult>(
            await edit.CreateClass("MyLib", "model First\n  Real x;\nend First;"));
        Assert.NotNull(host.Libraries.GetModelById("MyLib.First"));
    }

    [Fact]
    public async Task Create_Minimal_NoDescriptionOrVersion()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Bare", dir));
        var content = File.ReadAllText(Path.Combine(dir, "Bare", "package.mo"));
        Assert.Contains("package Bare\n", content);
        Assert.DoesNotContain("annotation", content);
        Assert.DoesNotContain("\"", content);
    }

    [Fact]
    public async Task Create_Preview_WritesNothing()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        var res = ToolAssert.Ok<CreateLibraryResult>(
            await Session(host).CreateLibrary("Prev", dir, preview: true));
        Assert.True(res.PreviewOnly);
        Assert.Contains("package Prev", res.PackageContent);
        Assert.False(Directory.Exists(Path.Combine(dir, "Prev")));
    }

    [Fact]
    public async Task Create_ExistingFolder_Rejected()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        Directory.CreateDirectory(Path.Combine(dir, "Taken"));
        Assert.IsType<ToolError>(await Session(host).CreateLibrary("Taken", dir));
    }

    [Fact]
    public async Task Create_NameAlreadyLoaded_Rejected_UntilUnloaded()
    {
        using var host = new TestHost();
        var first = host.NewTempDir();
        ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Dup", first));

        // Elsewhere on disk, but the name is the loaded library's: refused, nothing written, the
        // loaded one untouched, and the error names the way out.
        var second = host.NewTempDir();
        var error = Assert.IsType<ToolError>(await Session(host).CreateLibrary("Dup", second));
        Assert.Contains("mlqt_session(action='unload', library='Dup')", error.Error);
        Assert.False(Directory.Exists(Path.Combine(second, "Dup")));
        Assert.Equal(Path.Combine(first, "Dup"), Assert.Single(host.Libraries.Libraries).SourcePath);

        // Previewing is refused the same way, because the write would be.
        Assert.IsType<ToolError>(await Session(host).CreateLibrary("Dup", second, preview: true));

        // Once unloaded, the name is free.
        ToolAssert.Ok<UnloadLibraryResult>(Session(host).UnloadLibrary("Dup"));
        var res = ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Dup", second));
        Assert.Equal(Path.Combine(second, "Dup"), res.Path);
        Assert.Equal(Path.Combine(second, "Dup"), Assert.Single(host.Libraries.Libraries).SourcePath);
    }

    [Fact]
    public async Task Create_NameDiffersOnlyInCase_Allowed()
    {
        // Modelica names are case-sensitive, so 'dup' is not the loaded 'Dup'.
        using var host = new TestHost();
        ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Dup", host.NewTempDir()));
        ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("dup", host.NewTempDir()));
    }

    // ---- The repository a new library belongs to ---------------------------------------------------

    private static string SettingsFile(string root) => Path.Combine(root, ".mlqt", "settings.json");

    [Fact]
    public async Task Create_InAFolderWithNoSettings_MakesItARepository_WithTheDefaults()
    {
        // A library in no repository had no settings at all, so an agent had to reset and reload it as a
        // repository before mlqt_style_settings or the formatter would act on it.
        using var host = new TestHost();
        var dir = host.NewTempDir();
        var res = ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Fresh", dir));

        Assert.True(File.Exists(SettingsFile(dir)));
        Assert.True(res.SettingsCreated);
        Assert.Equal(SettingsFile(dir), res.SettingsPath);
        var repository = Assert.Single(host.Repositories.Repositories);
        Assert.Equal(repository.Id, res.RepositoryId);
        Assert.Equal(repository.Id, host.Libraries.Libraries.Single(l => l.Id == res.LibraryId).RepositoryId);
        Assert.NotNull(repository.StyleSettings);
        Assert.False(res.FormatsWrites);
        Assert.Contains("mlqt_style_settings", res.Note);

        // The file is the defaults, and loading the repository takes it as it is.
        Assert.Equal(new ModelicaGraph.StyleCheckingSettings().ToJson(),
            ModelicaGraph.StyleCheckingSettings.FromJson(File.ReadAllText(SettingsFile(dir)))!.ToJson());
    }

    [Fact]
    public async Task Create_InARepositoryNotLoaded_TakesItsSettings_AndLoadsOnlyTheNewLibrary()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        Directory.CreateDirectory(Path.Combine(dir, ".mlqt"));
        var json = new ModelicaGraph.StyleCheckingSettings { ApplyFormattingRules = true, CommitRequiresIssueNumber = true }.ToJson() + "\n";
        File.WriteAllText(SettingsFile(dir), json);
        Directory.CreateDirectory(Path.Combine(dir, "Other"));
        File.WriteAllText(Path.Combine(dir, "Other", "package.mo"), "package Other\nend Other;\n");

        var res = ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Second", dir));

        Assert.False(res.SettingsCreated);
        Assert.True(res.FormatsWrites);
        var repository = Assert.Single(host.Repositories.Repositories);
        Assert.True(repository.StyleSettings!.CommitRequiresIssueNumber);
        Assert.Equal("Second", Assert.Single(host.Libraries.Libraries).Name);
        Assert.Equal(json, File.ReadAllText(SettingsFile(dir)));   // read, not rewritten
    }

    [Fact]
    public async Task Create_InARepositoryLoaded_JoinsIt()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        Directory.CreateDirectory(Path.Combine(dir, "Other"));
        File.WriteAllText(Path.Combine(dir, "Other", "package.mo"), "package Other\nend Other;\n");
        var load = await Session(host).LoadRepository(dir);
        Assert.True(load.Success);

        var res = ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Joined", dir));

        var repository = Assert.Single(host.Repositories.Repositories);
        Assert.Equal(load.RepositoryId, res.RepositoryId);
        Assert.Equal("Joined", repository.DiscoveredLibraries["Joined"]);
        Assert.Equal(2, host.Libraries.Libraries.Count(l => l.RepositoryId == repository.Id));
    }

    [Fact]
    public async Task Create_DeeperThanARepositorysLibraries_Refused_NothingWritten()
    {
        using var host = new TestHost();
        var repo = host.NewTempDir();
        Directory.CreateDirectory(Path.Combine(repo, ".mlqt"));
        var nested = Path.Combine(repo, "libs");

        var error = Assert.IsType<ToolError>(await Session(host).CreateLibrary("Deep", nested));

        Assert.Contains(repo, error.Error);
        Assert.False(Directory.Exists(nested));
        Assert.Empty(host.Libraries.Libraries);
    }

    [Fact]
    public async Task Create_InsideALibrary_Refused()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        File.WriteAllText(Path.Combine(dir, "package.mo"), "package Host\nend Host;\n");

        Assert.IsType<ToolError>(await Session(host).CreateLibrary("Inner", dir));
        Assert.False(Directory.Exists(Path.Combine(dir, ".mlqt")));
    }

    [Fact]
    public async Task Create_Preview_SaysASettingsFileWouldBeWritten_AndWritesNone()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        var res = ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Prev", dir, preview: true));

        Assert.True(res.SettingsCreated);
        Assert.Equal(dir, res.RepositoryPath);
        Assert.False(Directory.Exists(Path.Combine(dir, ".mlqt")));
        Assert.Empty(host.Repositories.Repositories);
    }

    [Fact]
    public async Task Create_NotLoaded_StillWritesTheSettings_AndRegistersNothing()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        var res = ToolAssert.Ok<CreateLibraryResult>(await Session(host).CreateLibrary("Later", dir, loadIntoSession: false));

        Assert.False(res.Loaded);
        Assert.True(File.Exists(SettingsFile(dir)));
        Assert.Empty(host.Repositories.Repositories);
        Assert.Empty(host.Libraries.Libraries);
    }

    [Fact]
    public async Task Create_InvalidName_Rejected()
    {
        using var host = new TestHost();
        var dir = host.NewTempDir();
        Assert.IsType<ToolError>(await Session(host).CreateLibrary("1Bad", dir));
    }
}
