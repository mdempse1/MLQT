using MLQT.McpServer.Helpers;
using ModelicaParser.Helpers;
using ModelicaParser.Visitors;
using Xunit;
using ModelicaGraph.Diagrams;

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
        var times = new List<(string Id, double Ms, int Connects)>();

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
                // Timed, because a check built on the report runs it for every class checked.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var found = RouteFaults.Find(host.Libraries, node.Id, code);
                times.Add((node.Id, clock.Elapsed.TotalMilliseconds, own));
                foreach (var fault in found)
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
        var sorted = times.Select(t => t.Ms).Order().ToList();
        report.Add($"judged in {times.Sum(t => t.Ms) / 1000:0.0} s; median {(sorted.Count > 0 ? sorted[sorted.Count / 2] : 0):0.0} ms a class");
        report.Add("slowest:");
        report.AddRange(times.OrderByDescending(t => t.Ms).Take(5).Select(t => $"  {t.Id}: {t.Ms:0} ms for {t.Connects} connects"));
        report.AddRange(WhatTheCheckReports(host.Libraries.CombinedGraph));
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
    /// The four <c>MLQT.Diagram.*</c> rules (B535) over the same library, every rule on, as
    /// <c>mlqt check</c> runs them: the findings by rule and the time taken. A finding is one connect
    /// and kind, so these are at most the report's faults less <c>noLine</c> and what the check cannot
    /// tell; the time is the whole analysis, with its parallelism, over every readable class.
    /// </summary>
    private static IEnumerable<string> WhatTheCheckReports(ModelicaGraph.DirectedGraph graph)
    {
        var analyzer = new ModelicaGraph.Analysis.DiagramLineAnalyzer();
        var settings = new ModelicaGraph.StyleCheckingSettings();
        foreach (var rule in analyzer.RuleIds)
            settings.RuleSeverities[rule] = ModelicaParser.DataTypes.RuleSeverity.Warning;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var findings = ModelicaGraph.Analysis.GraphAnalysisRunner.Run(
            new ModelicaGraph.Analysis.GraphAnalysisContext(graph, settings, [.. graph.ModelNodes]), [analyzer]);
        var seconds = clock.Elapsed.TotalSeconds;

        yield return $"the check: {findings.Count} findings in {findings.Select(f => f.ModelId).Distinct().Count()} classes, {seconds:0.0} s";
        foreach (var rule in findings.GroupBy(f => f.RuleId).OrderBy(g => g.Key, StringComparer.Ordinal))
            yield return $"  {rule.Key}: {rule.Count()}";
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
                IReadOnlyList<DiagramPoint>? RouteAndAsk(string portA, string portB)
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
    /// Every class's own connects routed whole, together, as <c>route_connections</c> routes what it
    /// picks and the image routes a class with no lines: as first routed, untangled (§5), and untangled
    /// and nudged (§6), counting where lines of different nets cross, run close, or run close beside a
    /// component, and what the report finds. Written to <c>route-faults-whole.txt</c>.
    /// </summary>
    [Fact]
    public async Task RoutingEachClassWhole_WithAndWithoutUntangling_IsWrittenOut()
    {
        var roots = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(roots))
            return;

        using var host = new TestHost();
        foreach (var root in roots.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await host.Libraries.AddLibraryFromDirectoryAsync(root);

        // Three ways: as first routed, untangled (§5), and untangled then nudged (§6).
        string[] ways = ["plain", "untangled", "nudged"];
        var faults = new Dictionary<string, int[]>(StringComparer.Ordinal);
        var crossed = new int[3];
        var close = new int[3];
        var hugs = new int[3];
        var ms = new double[3];
        var failures = new List<string>();
        var better = new List<(string Id, int Without, int With)>();
        var nudgedFaults = new List<string>();
        int classes = 0, connects = 0, untangled = 0, nudged = 0;

        foreach (var node in host.Libraries.CombinedGraph.ModelNodes
                     .Where(n => !n.IsExternalStub && n.Definition.ModelicaCode?.Contains("connect", StringComparison.Ordinal) == true)
                     .OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            var code = node.Definition.ModelicaCode!;
            var composition = ModelicaParserHelper.Parse(code)?.class_definition()?.FirstOrDefault()
                ?.class_specifier()?.long_class_specifier()?.composition();
            var own = ConnectClauses.WithEquations(composition).Where(c => !c.Clause.IsNested)
                .Select(c => (c.Clause.PortA, c.Clause.PortB)).ToList();
            if (own.Count < 2)
                continue;
            classes++;
            connects += own.Count;

            try
            {
                int Crossed(DiagramGeometry.Router router, IReadOnlyList<IReadOnlyList<DiagramPoint>?> routes)
                {
                    var count = 0;
                    for (var i = 0; i < routes.Count; i++)
                    for (var j = i + 1; j < routes.Count; j++)
                        if (routes[i] is { } a && routes[j] is { } b && router.NetOf(own[i].PortA) != router.NetOf(own[j].PortA))
                            count += DiagramLineFaults.Crossings(a, b);
                    return count;
                }

                // Lines of different nets side by side under two grid steps apart, and segments between
                // bends running beside a component that near: what nudging is for.
                (int Close, int Hugs) Crowding(DiagramGeometry.Router router, IReadOnlyList<IReadOnlyList<DiagramPoint>?> routes)
                {
                    var grid = router.SearchFor(own[0].PortA, own[0].PortB)?.Grid ?? 2;
                    var boxes = router.SearchFor(own[0].PortA, own[0].PortB)?.Obstacles ?? [];
                    var near = 2 * grid;
                    var (closeRuns, hugging) = (0, 0);
                    for (var i = 0; i < routes.Count; i++)
                    {
                        if (routes[i] is not { } a)
                            continue;
                        for (var j = i + 1; j < routes.Count; j++)
                            if (routes[j] is { } b && router.NetOf(own[i].PortA) != router.NetOf(own[j].PortA))
                                closeRuns += SideBySide(a, b, near);
                        // Once a component: its icon and each connector are obstacles of their own.
                        for (var k = 1; k + 2 < a.Count; k++)
                            hugging += boxes.GroupBy(o => o.Name).Count(g => g.Any(o => Beside(a[k], a[k + 1], o.Box, near)));
                    }
                    return (closeRuns, hugging);
                }

                var clock = System.Diagnostics.Stopwatch.StartNew();
                var results = new List<(DiagramGeometry.Router Router, IReadOnlyList<IReadOnlyList<DiagramPoint>?> Routes)>();
                foreach (var (way, index) in ways.Select((w, n) => (w, n)))
                {
                    clock.Restart();
                    var router = new DiagramGeometry.Router(host.Libraries, node.Id, code);
                    var routes = router.RouteTogether(own, rounds: way == "plain" ? 0 : GridSearch.Rounds, nudge: way == "nudged");
                    ms[index] += clock.Elapsed.TotalMilliseconds;
                    results.Add((router, routes));
                    if (way == "untangled")
                        untangled += router.Untangled;
                    if (way == "nudged")
                        nudged += router.Nudged;
                }

                for (var n = 0; n < 3; n++)
                {
                    var (router, routes) = results[n];
                    crossed[n] += Crossed(router, routes);
                    var (c, h) = Crowding(router, routes);
                    close[n] += c;
                    hugs[n] += h;
                    var written = ConnectionLineAnnotator.Annotate(code,
                        (a, b) => routes[own.FindIndex(x => x == (a, b))] is { } r ? r : null, (_, _) => null);
                    foreach (var fault in RouteFaults.Find(host.Libraries, node.Id, written))
                    {
                        if (!faults.TryGetValue(fault.Kind, out var counts))
                            faults[fault.Kind] = counts = new int[3];
                        counts[n]++;
                        if (n == 2)
                            nudgedFaults.Add($"{fault.Kind}\t{node.Id}: connect({fault.PortA}, {fault.PortB}) - {fault.Detail}");
                    }
                }
                var (without, with) = (Crossed(results[0].Router, results[0].Routes), Crossed(results[2].Router, results[2].Routes));
                if (with != without)
                    better.Add((node.Id, without, with));
            }
            catch (Exception ex)
            {
                failures.Add($"{node.Id}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        string Row(string what, IReadOnlyList<int> v) => $"{what}: {v[0]} -> {v[1]} -> {v[2]}";
        var report = new List<string>
        {
            $"{classes} classes with {connects} connects of their own, each class routed whole: plain -> untangled -> nudged",
            $"{untangled} lines changed by untangling, {nudged} moved by nudging",
            Row("crossings between nets", crossed),
            Row("close runs (different nets side by side under two grid steps)", close),
            Row("hugs (a segment between bends beside a component under two grid steps)", hugs),
            $"time: {ms[0] / 1000:0.0} s -> {ms[1] / 1000:0.0} s -> {ms[2] / 1000:0.0} s",
            "faults by kind:",
        };
        foreach (var (kind, counts) in faults.OrderBy(f => f.Key, StringComparer.Ordinal))
            report.Add("  " + Row(kind, counts));
        report.Add($"exceptions: {failures.Count}");
        report.Add(string.Empty);
        report.Add("--- classes whose crossings changed, plain to nudged, most first ---");
        report.AddRange(better.OrderByDescending(b => b.Without - b.With).Take(SamplesPerKind * 2)
            .Select(b => $"{b.Id}: {b.Without} -> {b.With}"));
        report.Add(string.Empty);
        report.Add("--- every fault, untangled and nudged ---");
        report.AddRange(nudgedFaults);
        report.Add(string.Empty);
        report.AddRange(failures);

        var path = Path.Combine(AppContext.BaseDirectory, "route-faults-whole.txt");
        await File.WriteAllLinesAsync(path, report);
        TestContext.Current.SendDiagnosticMessage($"Whole-class routing written to {path}");

        Assert.True(failures.Count == 0, $"{failures.Count} classes threw:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(10))}");
        Assert.True(crossed[1] <= crossed[0], $"untangling added crossings: {crossed[0]} -> {crossed[1]}");
        Assert.True(crossed[2] <= crossed[1], $"nudging added crossings: {crossed[1]} -> {crossed[2]}");
    }

    // How many pairs of segments, one of each line, run side by side closer than `near` along some length.
    private static int SideBySide(IReadOnlyList<DiagramPoint> a, IReadOnlyList<DiagramPoint> b, double near)
    {
        var count = 0;
        for (var i = 0; i + 1 < a.Count; i++)
        for (var j = 0; j + 1 < b.Count; j++)
        {
            var (p, q, r, s) = (a[i], a[i + 1], b[j], b[j + 1]);
            if (p.Y == q.Y && r.Y == s.Y && p.X != q.X && r.X != s.X && Math.Abs(p.Y - r.Y) is > 1e-6 and var d && d < near
                && Math.Min(Math.Max(p.X, q.X), Math.Max(r.X, s.X)) - Math.Max(Math.Min(p.X, q.X), Math.Min(r.X, s.X)) > 1e-6)
                count++;
            else if (p.X == q.X && r.X == s.X && p.Y != q.Y && r.Y != s.Y && Math.Abs(p.X - r.X) is > 1e-6 and var e && e < near
                && Math.Min(Math.Max(p.Y, q.Y), Math.Max(r.Y, s.Y)) - Math.Max(Math.Min(p.Y, q.Y), Math.Min(r.Y, s.Y)) > 1e-6)
                count++;
        }
        return count;
    }

    // Whether segment p-q runs outside box, beside one of its edges, closer than `near`, along some length.
    private static bool Beside(DiagramPoint p, DiagramPoint q, double[] box, double near)
    {
        if (p.Y == q.Y && p.X != q.X && Math.Min(Math.Max(p.X, q.X), box[2]) - Math.Max(Math.Min(p.X, q.X), box[0]) > 1e-6)
            return (p.Y > box[3] && p.Y - box[3] < near) || (p.Y < box[1] && box[1] - p.Y < near);
        if (p.X == q.X && p.Y != q.Y && Math.Min(Math.Max(p.Y, q.Y), box[3]) - Math.Max(Math.Min(p.Y, q.Y), box[1]) > 1e-6)
            return (p.X > box[2] && p.X - box[2] < near) || (p.X < box[0] && box[0] - p.X < near);
        return false;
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
