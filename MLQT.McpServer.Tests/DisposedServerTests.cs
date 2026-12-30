using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Tests;

/// <summary>
/// A host built on <see cref="MlqtMcpServerExtensions.AddMlqtMcpServer"/>, stopped and disposed, can be
/// collected, with the libraries it loaded - whichever tool it was last asked for. A host that replaces
/// its server keeps a library graph for each one otherwise.
///
/// <para>Two things once held a disposed server, and each row here failed for one of them. Every server
/// registered its tools with one static <c>JsonSerializerOptions</c>, and Microsoft.Extensions.AI keeps
/// its tool descriptors in a table keyed by the options object, each holding a delegate that captures
/// the server's service provider: every server was kept. With a copy for each server, one was still
/// kept: the runtime shares a metadata cache among equal options, the cache keeps the options that made
/// it, and the static options joined the cache of whichever server's copy was live when they were first
/// used - here the first server to answer a tool that measures its reply.</para>
///
/// <para>A row per tool, because a tool is where the next one would come from: anything process-wide a
/// call reaches that keeps what it was given. A row fails only if that server is kept, so a new row
/// costs a server and is worth adding with a new tool.</para>
/// </summary>
public sealed class DisposedServerTests
{
    private const string Model =
        "model M \"A modle\"\n" +
        "  Modelica.Blocks.Sources.Constant c(k=1) annotation(Placement(transformation(extent={{-60,-10},{-40,10}})));\n" +
        "  Modelica.Blocks.Math.Gain g(k=2) annotation(Placement(transformation(extent={{0,-10},{20,10}})));\n" +
        "equation\n" +
        "  connect(c.y, g.u);\n" +
        "  annotation(Documentation(info=\"<html><p>Some txt</p></html>\"));\n" +
        "end M;";

    /// <summary>The call a row makes after the library and its class are written; none for the first three.</summary>
    private static (string Tool, Dictionary<string, object?> Arguments)? Step(string name) => name switch
    {
        "library only" or "library and class" or "in a git repository" => null,
        "status" => ("mlqt_session", []),
        "reload" => ("mlqt_session", new() { ["action"] = "reload" }),
        "browse" => ("mlqt_browse", []),
        "find" => ("mlqt_find", new() { ["query"] = "M" }),
        "find text" => ("mlqt_find", new() { ["text"] = "connect" }),
        "get class" => ("mlqt_get_class", new()
        {
            ["classIds"] = new[] { "Lib.M" },
            ["views"] = new[] { "info", "source", "interface", "elements", "layout", "documentation" },
        }),
        "style" => ("mlqt_check", new()
        {
            ["classId"] = "Lib.M",
            ["settings"] = new Dictionary<string, object?> { ["classHasDescription"] = true },
        }),
        "spelling" => ("mlqt_check", new() { ["classId"] = "Lib.M", ["checks"] = new[] { "spelling" } }),
        "references" => ("mlqt_check", new() { ["classId"] = "Lib.M", ["checks"] = new[] { "references" } }),
        "resources" => ("mlqt_check", new() { ["classId"] = "Lib.M", ["checks"] = new[] { "resources" } }),
        "check library" => ("mlqt_check", new()
        {
            ["libraryId"] = "Lib",
            ["checks"] = new[] { "style", "spelling", "references", "resources" },
        }),
        "findings" => ("mlqt_list_findings", new() { ["classId"] = "Lib.M" }),
        "uses" => ("mlqt_dependencies", new() { ["classIds"] = new[] { "Lib.M" } }),
        "used by" => ("mlqt_dependencies", new()
        {
            ["classIds"] = new[] { "Lib.M" }, ["direction"] = "used_by", ["transitive"] = true,
        }),
        "diagram image" => ("mlqt_get_diagram_image", new() { ["classId"] = "Lib.M" }),
        "format" => ("mlqt_format", new() { ["classId"] = "Lib.M" }),
        "style settings" => ("mlqt_style_settings", []),
        "route connections" => ("mlqt_edit_class", new()
        {
            ["classId"] = "Lib.M",
            ["operations"] = new[] { new Dictionary<string, object?> { ["op"] = "route_connections" } },
        }),
        "rename" => ("mlqt_refactor_class", new() { ["classId"] = "Lib.M", ["action"] = "rename", ["newName"] = "N" }),
        "delete" => ("mlqt_refactor_class", new() { ["classId"] = "Lib.M", ["action"] = "delete" }),
        "guidance" => ("mlqt_get_guidance", new() { ["topic"] = "overview" }),
        _ => throw new ArgumentException($"No step is called '{name}'.", nameof(name)),
    };

    [Theory]
    [InlineData("library only")]
    [InlineData("library and class")]
    [InlineData("in a git repository")]
    [InlineData("status")]
    [InlineData("reload")]
    [InlineData("browse")]
    [InlineData("find")]
    [InlineData("find text")]
    [InlineData("get class")]
    [InlineData("style")]
    [InlineData("spelling")]
    [InlineData("references")]
    [InlineData("resources")]
    [InlineData("check library")]
    [InlineData("findings")]
    [InlineData("uses")]
    [InlineData("used by")]
    [InlineData("diagram image")]
    [InlineData("format")]
    [InlineData("style settings")]
    [InlineData("route connections")]
    [InlineData("rename")]
    [InlineData("delete")]
    [InlineData("guidance")]
    public async Task ADisposedServerIsCollectedWithItsLibraries(string step)
    {
        var (libraries, library, services) = await ServeAndDisposeAsync(step);

        // Off the stack the server was made on, so nothing of it is left in a frame still running.
        await Task.Yield();
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(services.IsAlive, "the disposed server's service provider is still referenced");
        Assert.False(libraries.IsAlive, "the disposed server's library data service is still referenced");
        Assert.False(library.IsAlive, "a library the disposed server loaded is still referenced");
    }

    // Not inlined, and returning only weak references, so no local of the test holds the server.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Libraries, WeakReference Library, WeakReference Services)> ServeAndDisposeAsync(string step)
    {
        await using var server = await InProcessServer.StartAsync();
        var root = server.TempDirectory();
        if (step is not ("library only" or "library and class"))
            LibGit2Sharp.Repository.Init(root);

        var created = await server.CallAsync("mlqt_create_library", new() { ["name"] = "Lib", ["directory"] = root });
        Assert.NotEqual(true, created.IsError);

        if (step != "library only")
        {
            var written = await server.CallAsync("mlqt_write_class", new()
            {
                ["classes"] = new[] { new Dictionary<string, object?> { ["parentId"] = "Lib", ["source"] = Model } },
            });
            Assert.NotEqual(true, written.IsError);
        }

        // A step that was refused would hold nothing and prove nothing.
        if (Step(step) is var (tool, arguments))
            Assert.NotEqual(true, (await server.CallAsync(tool, arguments)).IsError);

        var libraries = server.Services.GetRequiredService<ILibraryDataService>();
        Assert.NotEmpty(libraries.Libraries);
        return (new WeakReference(libraries), new WeakReference(libraries.Libraries.First()), new WeakReference(server.Services));
    }
}
