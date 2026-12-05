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
}
