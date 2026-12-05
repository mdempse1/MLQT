using MLQT.McpServer.Helpers;
using ModelicaParser.Helpers;
using ModelicaParser.Visitors;
using Xunit;

namespace MLQT.McpServer.Tests;

/// <summary>
/// What the route-fault report (<see cref="RouteFaults"/>, B534) says about diagrams people drew by
/// hand. A library's own lines are the nearest thing there is to a set of sound routes, so a kind of
/// fault that is common there is either a real habit of the library's or the report being wrong, and
/// which it is has to be read, sample by sample, before the report is trusted as the router's oracle.
///
/// <para><b>Opt-in</b>, as the other corpora are: point <c>MLQT_ROUTE_FAULT_CORPUS</c> at library
/// directories, separated by <c>;</c>, loaded together so each finds its dependencies. With it unset
/// the test returns at once. It asserts nothing about the counts: it writes them, with samples of each
/// kind, to <c>route-faults.txt</c> beside the test assembly, and every fault to
/// <c>route-faults-all.txt</c>.</para>
/// </summary>
public class RouteFaultCorpusTests
{
    private const string Variable = "MLQT_ROUTE_FAULT_CORPUS";
    private const int SamplesPerKind = 25;

    [Fact]
    public async Task TheFaultsInHandDrawnDiagrams_AreWrittenOut()
    {
        var roots = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(roots))
            return;

        using var host = new TestHost();
        foreach (var root in roots.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await host.Libraries.AddLibraryFromDirectoryAsync(root);

        int classes = 0, connects = 0;
        var byKind = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var classesWithFaults = new HashSet<string>(StringComparer.Ordinal);
        var failures = new List<string>();

        foreach (var node in host.Libraries.CombinedGraph.ModelNodes
                     .Where(n => !n.IsExternalStub && n.Definition.ModelicaCode?.Contains("connect", StringComparison.Ordinal) == true)
                     .OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            var code = node.Definition.ModelicaCode!;
            var composition = ModelicaParserHelper.Parse(code)?.class_definition()?.FirstOrDefault()
                ?.class_specifier()?.long_class_specifier()?.composition();
            var own = ConnectClauses.WithEquations(composition).Count(c => !c.Clause.IsNested);
            if (own == 0)
                continue;

            classes++;
            connects += own;
            try
            {
                foreach (var fault in RouteFaults.Find(host.Libraries, node.Id, code))
                {
                    classesWithFaults.Add(node.Id);
                    if (!byKind.TryGetValue(fault.Kind, out var list))
                        byKind[fault.Kind] = list = [];
                    list.Add($"{node.Id}: connect({fault.PortA}, {fault.PortB}) - {fault.Detail}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{node.Id}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        var report = new List<string>
        {
            $"{classes} classes with {connects} connects of their own; {classesWithFaults.Count} classes have a fault",
        };
        foreach (var (kind, list) in byKind.OrderByDescending(k => k.Value.Count))
            report.Add($"{kind}: {list.Count}");
        report.Add($"exceptions: {failures.Count}");
        foreach (var (kind, list) in byKind.OrderByDescending(k => k.Value.Count))
        {
            report.Add(string.Empty);
            report.Add($"--- {kind} ---");
            // Spread across the list, so one library's habit does not fill every sample.
            var step = Math.Max(1, list.Count / SamplesPerKind);
            report.AddRange(list.Where((_, i) => i % step == 0).Take(SamplesPerKind));
        }
        report.Add(string.Empty);
        report.AddRange(failures);

        var path = Path.Combine(AppContext.BaseDirectory, "route-faults.txt");
        await File.WriteAllLinesAsync(path, report);
        // Every fault, kind by kind, to count a habit by rather than read a sample of it.
        await File.WriteAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "route-faults-all.txt"),
            byKind.OrderBy(k => k.Key, StringComparer.Ordinal).SelectMany(k => k.Value.Select(line => $"{k.Key}\t{line}")));
        TestContext.Current.SendDiagnosticMessage($"Route faults written to {path}");

        Assert.True(classes > 0, $"{Variable} gave no class with a connect to judge");
        Assert.True(failures.Count == 0, $"{failures.Count} classes threw:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(10))}");
    }

    /// <summary>
    /// The router (<see cref="GridSearch"/>, B534) against the same diagrams: every one of a class's own
    /// connects routed again, one after another as the annotator does, and the result judged by the same
    /// report. Written to <c>route-faults-routed.txt</c>: the faults by kind beside the hand-drawn
    /// lines', the connects that fell back to the route ignoring obstacles, and the time taken - the
    /// slowest classes named, since nothing may scale with the library rather than the diagram.
    /// </summary>
    [Fact]
    public async Task TheRoutersLines_OverTheSameDiagrams_AreWrittenOut()
    {
        var roots = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(roots))
            return;

        using var host = new TestHost();
        foreach (var root in roots.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await host.Libraries.AddLibraryFromDirectoryAsync(root);

        var drawn = new Dictionary<string, int>(StringComparer.Ordinal);
        var routed = new Dictionary<string, int>(StringComparer.Ordinal);
        var samples = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var times = new List<(string Id, double Ms, int Connects)>();
        var failures = new List<string>();
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var reasonSamples = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        int classes = 0, connects = 0, fellBack = 0;

        foreach (var node in host.Libraries.CombinedGraph.ModelNodes
                     .Where(n => !n.IsExternalStub && n.Definition.ModelicaCode?.Contains("connect", StringComparison.Ordinal) == true)
                     .OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            var code = node.Definition.ModelicaCode!;
            var composition = ModelicaParserHelper.Parse(code)?.class_definition()?.FirstOrDefault()
                ?.class_specifier()?.long_class_specifier()?.composition();
            var own = ConnectClauses.WithEquations(composition).Count(c => !c.Clause.IsNested);
            if (own == 0)
                continue;
            classes++;
            connects += own;

            try
            {
                foreach (var fault in RouteFaults.Find(host.Libraries, node.Id, code))
                    drawn[fault.Kind] = drawn.GetValueOrDefault(fault.Kind) + 1;

                var clock = System.Diagnostics.Stopwatch.StartNew();
                var router = new DiagramGeometry.Router(host.Libraries, node.Id, code);
                // Why a connection found no way through, asked before it is routed: what the search
                // finds with the other lines taken away, and with the components taken away.
                IReadOnlyList<DiagramGeometry.Pt>? RouteAndAsk(string portA, string portB)
                {
                    var inputs = router.SearchFor(portA, portB);
                    var before = router.FellBack.Count;
                    var route = router.Route(portA, portB);
                    if (router.FellBack.Count > before && inputs is { } s)
                    {
                        var withoutLines = GridSearch.Route(s.A, s.B, s.Net, s.Obstacles, [], s.Grid) is not null;
                        var withoutBoxes = GridSearch.Route(s.A, s.B, s.Net, [], s.Wires, s.Grid) is not null;
                        var why = (withoutLines, withoutBoxes) switch
                        {
                            (true, true) => "lines or components",
                            (true, false) => "other lines",
                            (false, true) => "components",
                            _ => "both together, or the ends' facings",
                        };
                        reasons[why] = reasons.GetValueOrDefault(why) + 1;
                        if (!reasonSamples.TryGetValue(why, out var list))
                            reasonSamples[why] = list = [];
                        list.Add($"{node.Id}: connect({portA}, {portB}) from {s.A.Point} facing {s.A.Facing} on {s.A.Component ?? "-"} to {s.B.Point} facing {s.B.Facing} on {s.B.Component ?? "-"}");
                    }
                    return route;
                }
                var again = ConnectionLineAnnotator.Annotate(code, RouteAndAsk, (_, _) => null);
                clock.Stop();
                times.Add((node.Id, clock.Elapsed.TotalMilliseconds, own));
                fellBack += router.FellBack.Count;

                foreach (var fault in RouteFaults.Find(host.Libraries, node.Id, again))
                {
                    // A fault on a line that fell back is the fallback's, not the search's.
                    var kind = router.FellBack.Any(f => (f.PortA, f.PortB) == (fault.PortA, fault.PortB))
                        ? fault.Kind + " (fell back)"
                        : fault.Kind;
                    routed[kind] = routed.GetValueOrDefault(kind) + 1;
                    if (!samples.TryGetValue(kind, out var list))
                        samples[kind] = list = [];
                    list.Add($"{node.Id}: connect({fault.PortA}, {fault.PortB}) - {fault.Detail}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{node.Id}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        var report = new List<string>
        {
            $"{classes} classes with {connects} connects of their own, routed again in {times.Sum(t => t.Ms) / 1000:0.0} s; {fellBack} connects fell back",
            "kind: hand-drawn -> routed",
        };
        foreach (var kind in drawn.Keys.Union(routed.Keys).Order(StringComparer.Ordinal))
            report.Add($"{kind}: {drawn.GetValueOrDefault(kind)} -> {routed.GetValueOrDefault(kind)}");
        report.Add($"exceptions: {failures.Count}");
        report.Add("fell back because of:");
        foreach (var (why, count) in reasons.OrderByDescending(r => r.Value))
            report.Add($"  {why}: {count}");
        foreach (var (why, list) in reasonSamples.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            report.Add(string.Empty);
            report.Add($"--- fell back: {why} ---");
            var step = Math.Max(1, list.Count / SamplesPerKind);
            report.AddRange(list.Where((_, i) => i % step == 0).Take(SamplesPerKind));
        }
        report.Add(string.Empty);
        report.Add("--- slowest ---");
        report.AddRange(times.OrderByDescending(t => t.Ms).Take(10).Select(t => $"{t.Id}: {t.Ms:0} ms for {t.Connects} connects"));
        foreach (var (kind, list) in samples.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            report.Add(string.Empty);
            report.Add($"--- {kind} ---");
            var step = Math.Max(1, list.Count / SamplesPerKind);
            report.AddRange(list.Where((_, i) => i % step == 0).Take(SamplesPerKind));
        }
        report.Add(string.Empty);
        report.AddRange(failures);

        var path = Path.Combine(AppContext.BaseDirectory, "route-faults-routed.txt");
        await File.WriteAllLinesAsync(path, report);
        TestContext.Current.SendDiagnosticMessage($"Routed faults written to {path}");

        Assert.True(failures.Count == 0, $"{failures.Count} classes threw:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(10))}");
    }

    /// <summary>
    /// <c>route_connections</c> given nothing (decision 2), over the same diagrams: how many of an
    /// author's lines it would change - only those breaking a rule - and what is left after it. Written
    /// to <c>route-faults-mended.txt</c>.
    /// </summary>
    [Fact]
    public async Task MendingEveryClass_ChangesOnlyBrokenLines_AndIsWrittenOut()
    {
        var roots = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(roots))
            return;

        using var host = new TestHost();
        foreach (var root in roots.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await host.Libraries.AddLibraryFromDirectoryAsync(root);

        var before = new Dictionary<string, int>(StringComparer.Ordinal);
        var after = new Dictionary<string, int>(StringComparer.Ordinal);
        var samples = new List<string>();
        var failures = new List<string>();
        int classes = 0, changed = 0, fellBack = 0, leftAlone = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        foreach (var node in host.Libraries.CombinedGraph.ModelNodes
                     .Where(n => !n.IsExternalStub && n.Definition.ModelicaCode?.Contains("connect", StringComparison.Ordinal) == true)
                     .OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            var code = node.Definition.ModelicaCode!;
            try
            {
                var faults = RouteFaults.Find(host.Libraries, node.Id, code);
                if (faults.Count == 0)
                    continue;
                classes++;
                foreach (var fault in faults)
                    before[fault.Kind] = before.GetValueOrDefault(fault.Kind) + 1;

                var mended = ConnectionLineAnnotator.RouteAgain(host.Libraries, node.Id, code,
                    ConnectionLineAnnotator.Breaking(faults), withoutPoints: true, out var outcome);
                changed += outcome.Changed.Count;
                fellBack += outcome.FellBack.Count;
                leftAlone += outcome.LeftAlone.Count;
                foreach (var fault in RouteFaults.Find(host.Libraries, node.Id, mended))
                {
                    after[fault.Kind] = after.GetValueOrDefault(fault.Kind) + 1;
                    if (fault.Kind is RouteFaults.ThroughComponent or RouteFaults.OnAnotherLine or RouteFaults.NoLine)
                        samples.Add($"{node.Id}: connect({fault.PortA}, {fault.PortB}) - {fault.Detail}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{node.Id}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        var report = new List<string>
        {
            $"{classes} classes with a fault; {changed} lines routed again, {fellBack} fell back, {leftAlone} left as written, in {clock.Elapsed.TotalSeconds:0.0} s",
            "kind: before -> after",
        };
        foreach (var kind in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
            report.Add($"{kind}: {before.GetValueOrDefault(kind)} -> {after.GetValueOrDefault(kind)}");
        report.Add($"exceptions: {failures.Count}");
        report.Add(string.Empty);
        report.Add("--- a rule still broken ---");
        report.AddRange(samples.Take(SamplesPerKind * 2));
        report.Add(string.Empty);
        report.AddRange(failures);

        var path = Path.Combine(AppContext.BaseDirectory, "route-faults-mended.txt");
        await File.WriteAllLinesAsync(path, report);
        TestContext.Current.SendDiagnosticMessage($"Mended faults written to {path}");

        Assert.True(failures.Count == 0, $"{failures.Count} classes threw:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(10))}");
    }
}
