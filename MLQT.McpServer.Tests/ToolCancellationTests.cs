using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Services;
using MLQT.McpServer.Tools;

namespace MLQT.McpServer.Tests;

/// <summary>
/// A cancelled call ends, and gives back its turn at the <see cref="ToolCallGate"/>. The gate frees a call
/// only when the call returns - it cannot do otherwise, since the call may still be changing the graph -
/// so the tools that run alone stop when cancelled, at a point that leaves the session whole. Before
/// this, a cancelled check of a large library kept every later call waiting until it had finished.
/// </summary>
public sealed class ToolCancellationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string PackageMo = """
        within;
        package P "p"
          model A "a"
            parameter Real k = 1 "gain";
          end A;
          model B "uses a"
            A a1(k = 2);
          end B;
        end P;
        """.Replace("\r\n", "\n");

    private static readonly string OtherMo = """
        within;
        package Q "q"
          model C "c"
          end C;
        end Q;
        """.Replace("\r\n", "\n");

    private static string LoadP(TestHost host)
    {
        var dir = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = PackageMo });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        return dir;
    }

    private static AnalysisFacadeTools Analysis(TestHost h) =>
        new(h.Libraries, h.Repositories, h.Resources, h.CodeReview, h.CustomDictionary, h.DictionaryManager, h.Impact, h.Session);

    private static CancellationToken Cancelled() => new(canceled: true);

    // ---- over the protocol ----------------------------------------------------------------------

    /// <summary>
    /// The report, end to end: a client cancels a call that runs alone, and the call it sends next gets
    /// in. The cancel is the protocol's <c>notifications/cancelled</c>, which the SDK turns into the call's
    /// token, through the gate's filter, to the tool.
    /// </summary>
    /// <remarks>
    /// Sent by hand: the C# client (1.4.1) does not send it when its own token is cancelled - it only stops
    /// waiting, and the server runs on (seen in this test's first version, whose server received no
    /// notification at all). A client that cancels, Claude Code among them, sends the notification.
    /// </remarks>
    [Fact]
    public async Task ACancelledCallThatStopsLetsTheNextCallIn()
    {
        var wait = new WaitGate();
        await using var server = await InProcessServer.StartAsync(after: b =>
        {
            b.Services.AddSingleton(wait);
            b.WithTools<WaitingTools>();
        });
        using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var id = new RequestId("held-call");
        var waiting = server.Client.SendRequestAsync(new JsonRpcRequest
        {
            Id = id,
            Method = RequestMethods.ToolsCall,
            Params = JsonSerializer.SerializeToNode(new CallToolRequestParams { Name = "host_wait" }, McpJsonUtilities.DefaultOptions),
        }, stopWaiting.Token);
        await wait.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var status = server.CallAsync("mlqt_session", []);
        await Task.Delay(200, Ct);
        Assert.False(status.IsCompleted, "the status read did not wait for the call running alone");

        await server.Client.SendNotificationAsync(NotificationMethods.CancelledNotification,
            new CancelledNotificationParams { RequestId = id, Reason = "the user stopped it" },
            cancellationToken: Ct);

        await wait.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotEqual(true, (await status.WaitAsync(TimeSpan.FromSeconds(10), Ct)).IsError);

        // A cancelled request is not answered; stop waiting for it.
        await stopWaiting.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    // ---- each tool stops whole ------------------------------------------------------------------

    [Fact]
    public async Task ACancelledCheckRecordsNothingAndPutsThePackageSourceBack()
    {
        using var host = new TestHost();
        LoadP(host);
        var tools = Analysis(host);
        Assert.IsType<CheckFacadeResult>(await tools.Check(settings: new StyleSettingsInput { ClassHasDescription = true }));
        var recorded = host.CodeReview.LogMessages.Count;
        var source = host.Libraries.GetModelById("P")!.Definition.ModelicaCode;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.Check(
            settings: new StyleSettingsInput { ClassHasDescription = true, CheckUnusedClass = true },
            cancellationToken: Cancelled()));

        Assert.Equal(recorded, host.CodeReview.LogMessages.Count);
        Assert.Equal(source, host.Libraries.GetModelById("P")!.Definition.ModelicaCode);
        Assert.False(host.Session.DependenciesAnalyzed);
    }

    [Fact]
    public async Task ACancelledAnalysisLeavesTheSessionUnanalysed_AndTheNextCallRunsIt()
    {
        using var host = new TestHost();
        LoadP(host);
        var tools = Analysis(host);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tools.Dependencies(classIds: ["P.A"], direction: "used_by", cancellationToken: Cancelled()));
        Assert.False(host.Session.DependenciesAnalyzed);
        Assert.False(host.Session.ResourcesAnalyzed);

        var answer = Assert.IsType<DependenciesFacadeResult>(await tools.Dependencies(classIds: ["P.A"], direction: "used_by"));
        var usedBy = Assert.IsType<DependencyResult>(answer.Classes.Single().Answer);
        Assert.Contains(usedBy.Items, r => r.Id == "P.B");
        Assert.True(host.Session.DependenciesAnalyzed);
    }

    [Fact]
    public async Task ALoadStoppedPartWayForgetsTheAnalysisOfTheLibrariesBefore()
    {
        using var host = new TestHost();
        var p = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = PackageMo });
        var q = host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = OtherMo });
        host.Session.DependenciesAnalyzed = true;
        host.Session.ResourcesAnalyzed = true;

        // Stopped once the first library is in, so the second is never started.
        using var cancel = new CancellationTokenSource();
        host.Libraries.OnLibrariesChanged += () => cancel.Cancel();
        var tools = new LoadTools(host.Libraries, host.Repositories, host.Resources, host.Session)
        {
            DesktopSettingsDirectory = null,
            Environment_ = _ => null,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tools.Load([p, q], withDependencies: false, cancellationToken: cancel.Token));

        Assert.Equal(["P"], host.Libraries.Libraries.Select(l => l.Name));
        Assert.False(host.Session.DependenciesAnalyzed);
        Assert.False(host.Session.ResourcesAnalyzed);
    }

    [Fact]
    public async Task AReloadStoppedPartWayResetsTheAnalysis()
    {
        using var host = new TestHost();
        LoadP(host);
        host.Libraries.AddLibraryFromDirectoryAsync(
            host.WriteLibraryDir(new Dictionary<string, string> { ["package.mo"] = OtherMo })).GetAwaiter().GetResult();
        host.Session.DependenciesAnalyzed = true;
        host.Session.ResourcesAnalyzed = true;

        using var cancel = new CancellationTokenSource();
        host.Libraries.OnLibrariesChanged += () => cancel.Cancel();
        var session = new SessionTools(host.Libraries, host.Repositories, host.Resources, host.Session);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Reload(cancellationToken: cancel.Token));

        Assert.True(cancel.IsCancellationRequested, "nothing was reloaded, so nothing below is tested");
        Assert.False(host.Session.DependenciesAnalyzed);
        Assert.False(host.Session.ResourcesAnalyzed);
        // The library being reloaded when it stopped is loaded again, not lost.
        Assert.Equal(["P", "Q"], host.Libraries.Libraries.Select(l => l.Name).Order());
    }

    [Fact]
    public async Task ACancelledFormatOfALibraryWritesNothing()
    {
        using var host = new TestHost();
        var dir = host.WriteLibraryDir(new Dictionary<string, string>
        {
            ["package.mo"] = "within;\npackage P \"p\"\nmodel A \"a\"\nparameter Real   k=1 \"g\";\nend A;\nend P;\n",
        });
        host.Libraries.AddLibraryFromDirectoryAsync(dir).GetAwaiter().GetResult();
        var file = Path.Combine(dir, "package.mo");
        var before = await File.ReadAllTextAsync(file, Ct);
        var tools = new WriteFormatTools(host.Libraries, host.Repositories, host.Resources, host.Session);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tools.Format(library: "P", cancellationToken: Cancelled()));

        Assert.Equal(before, await File.ReadAllTextAsync(file, Ct));
    }

    // ---- the rule -------------------------------------------------------------------------------

    /// <summary>
    /// The tools that answer at once, and so run to their end however they are called. Every other tool
    /// takes the call's <see cref="CancellationToken"/>: one that runs alone and cannot be stopped keeps
    /// every later call waiting for as long as it runs, cancelled or not.
    /// </summary>
    private static readonly HashSet<string> AnswerAtOnce = new(StringComparer.Ordinal)
    {
        "mlqt_browse",
        "mlqt_create_library",
        "mlqt_edit_class",
        "mlqt_get_diagram_image",
        "mlqt_get_guidance",
        "mlqt_list_findings",
        "mlqt_style_settings",
        "mlqt_write_class",
    };

    [Fact]
    public void EveryToolThatCanRunLongTakesTheCallsCancellationToken()
    {
        var tools = typeof(ClassQueryTools).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(m => (Method: m, Name: m.GetCustomAttribute<McpServerToolAttribute>()?.Name))
            .Where(t => t.Name is not null)
            .ToList();
        Assert.True(tools.Count > 10, $"only {tools.Count} tools found; the reflection query is wrong");
        Assert.Subset(tools.Select(t => t.Name!).ToHashSet(StringComparer.Ordinal), AnswerAtOnce);

        var without = tools
            .Where(t => !AnswerAtOnce.Contains(t.Name!))
            .Where(t => t.Method.GetParameters().All(p => p.ParameterType != typeof(CancellationToken)))
            .Select(t => t.Name!)
            .ToList();

        Assert.Empty(without);
    }
}

/// <summary>Where a <see cref="WaitingTools"/> call says it has started, and that it has stopped.</summary>
public sealed class WaitGate
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>A host's tool that runs until it is cancelled, and stops when it is.</summary>
[McpServerToolType]
public sealed class WaitingTools
{
    [McpServerTool(Name = "host_wait"), Description("Runs until cancelled.")]
    public static async Task<string> Wait(WaitGate gate, CancellationToken cancellationToken)
    {
        gate.Entered.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return "never";
        }
        finally
        {
            gate.Stopped.TrySetResult();
        }
    }
}
