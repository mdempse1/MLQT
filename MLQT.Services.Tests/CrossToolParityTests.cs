using ModelicaGraph;
using ModelicaGraph.DataTypes;
using MLQT.Services;
using MLQT.Services.Checking;
using MLQT.Services.DataTypes;
using MLQT.Services.Helpers;
using ModelicaParser.DataTypes;
using ModelicaParser.StyleRules;

namespace MLQT.Services.Tests;

/// <summary>
/// Guards that the three tools (GUI, CLI, MCP) report the SAME set of style findings on the same
/// library. They deliberately share the count-determining primitives — <see cref="PackageCodeTrimmer"/>,
/// <see cref="StyleCheckContext"/>, <see cref="StyleCheckRunner"/>, <see cref="LibraryCheckSession"/> —
/// but each wraps them in its own orchestration (background workers vs a synchronous facade). If a
/// future change touches one orchestration and not the others, these tests fail rather than silently
/// letting the tools disagree on a count in CI vs the desktop app.
/// </summary>
public class CrossToolParityTests
{
    // A package that stores several standalone child classes inline (as MSL packages do). The trimmer
    // moves those children out of the package's stored source; each child then has its own node. Every
    // path must still check the same set of classes and produce the same findings.
    private const string Library = @"within;
package P ""P package""
  model A
    Real x;
  equation
    x = 1;
  end A;

  model B ""has a description""
    parameter Real p = 1;
  equation

  end B;

  package Sub ""sub package""
    model C
      Real y;
    equation
      y = 2;
    end C;
  end Sub;
end P;
";

    /// <summary>
    /// The two per-class rules this comparison is about, and nothing else.
    ///
    /// <para>Built from <see cref="StyleCheckingSettings.NothingEnabled"/> rather than a fresh
    /// object, which now has <c>MLQT.Structure.SingleFilePackage</c> on. That is a graph analysis:
    /// the facade would run it and the worker driven directly below would not, so the two counts
    /// would differ for a reason that has nothing to do with the parity being tested.</para>
    /// </summary>
    private static StyleCheckingSettings Settings()
    {
        var settings = StyleCheckingSettings.NothingEnabled();
        settings.ClassHasDescription = true;
        settings.ParameterHasDescription = true;
        return settings;
    }

    private static (DirectedGraph graph, List<ModelNode> models) LoadTrimmed()
    {
        var data = new LibraryDataService();
        var library = data.AddLibraryFromFileAsync("P.mo", Library).GetAwaiter().GetResult();
        var graph = data.CombinedGraph;

        // Same first step every checking path takes.
        PackageCodeTrimmer.TrimStandaloneChildren(graph);

        var models = library.ModelIds
            .Select(id => data.GetModelById(id))
            .Where(m => m is not null && !m.IsParseFailurePlaceholder)!
            .Cast<ModelNode>()
            .ToList();
        return (graph, models);
    }

    /// <summary>CLI/MCP path: the shared <see cref="LibraryCheckSession"/> facade.</summary>
    private static int FacadeCount()
    {
        var (graph, models) = LoadTrimmed();
        return LibraryCheckSession
            .Check(graph, models, Settings(), new CustomDictionaryService(), new DictionaryManagerService())
            .Count;
    }

    /// <summary>GUI path: drive the real background <see cref="StyleCheckingWorker"/> to completion.</summary>
    private static int WorkerCount()
    {
        var (graph, models) = LoadTrimmed();
        var worker = new StyleCheckingWorker(graph, Settings(), "test", spellChecker: null);

        var findings = new List<LogMessage>();
        var done = new ManualResetEventSlim(false);
        worker.OnFindingFound += (_, v) => { lock (findings) findings.AddRange(v); };
        worker.OnWorkCompleted += (_, _) => done.Set();

        foreach (var m in models)
            worker.AddToQueue(m.Id);
        worker.StartProcessing();

        Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "worker did not complete in time");
        return findings.Count;
    }

    [Fact]
    public void Facade_And_Worker_ReportSameFindingCount()
    {
        var facade = FacadeCount();
        var worker = WorkerCount();

        Assert.True(facade > 0, "fixture should produce findings");
        Assert.Equal(facade, worker);
    }

    // --- Whole-graph analyses -------------------------------------------------------------------
    //
    // The tests above compare the per-class rules only, which is how the GUI came to report fewer
    // findings than the CLI on the same library: the whole-graph analyzers ran on one GUI entry
    // point (whole-project checking) but not the other (Apply in repository settings / adding a
    // repository), and they were raced against dependency analysis rather than sequenced after it.
    // The fixture below turns on a graph rule that needs dependency edges, so every path has to run
    // dependency analysis before checking to report the finding at all.

    // P references Q.Thing but declares no uses(Q(...)) → one MLQT.Uses.Undeclared finding on P.
    // Model A also has no description → at least one per-class finding, so both families are covered.
    private const string LibraryP = @"within;
package P ""P package""
  model A
    Q.Thing t ""a thing"";
  end A;
end P;
";

    private const string LibraryQ = @"within;
package Q ""Q package""
  model Thing ""a thing""
    Real x ""a real"";
  end Thing;
end Q;
";

    private static StyleCheckingSettings GraphSettings() => new()
    {
        ClassHasDescription = true,
        CheckUsesUndeclared = true,
    };

    /// <summary>Loads both libraries into one repository, trimmed the way every checking path starts.</summary>
    private static (LibraryDataService data, Repository repo) LoadTwoLibraryRepo()
    {
        var data = new LibraryDataService();
        var repo = new Repository { Name = "ParityRepo", StyleSettings = GraphSettings() };
        foreach (var (file, code) in new[] { ("P.mo", LibraryP), ("Q.mo", LibraryQ) })
        {
            var library = data.AddLibraryFromFileAsync(file, code).GetAwaiter().GetResult();
            library.RepositoryId = repo.Id;
        }
        PackageCodeTrimmer.TrimStandaloneChildren(data.CombinedGraph);
        return (data, repo);
    }

    /// <summary>CLI/MCP path: dependency analysis, then the shared facade — as CheckPipeline does.</summary>
    private static List<Finding> FacadeFindings()
    {
        var (data, _) = LoadTwoLibraryRepo();
        var graph = data.CombinedGraph;
        GraphBuilder.AnalyzeDependenciesAsync(graph).GetAwaiter().GetResult();

        var models = data.Libraries
            .SelectMany(l => l.ModelIds)
            .Select(data.GetModelById)
            .Where(m => m is not null && !m.IsParseFailurePlaceholder)!
            .Cast<ModelNode>()
            .ToList();

        return LibraryCheckSession
            .Check(graph, models, GraphSettings(), new CustomDictionaryService(), new DictionaryManagerService())
            .ToList();
    }

    /// <summary>
    /// GUI path: the real service, driven through whichever entry point the caller picks. Neither is
    /// given a pre-analysed graph — each has to arrange dependency analysis for itself, which is what
    /// the Apply-settings path previously failed to do.
    /// </summary>
    private static List<LogMessage> ServiceFindings(bool wholeProjectEntryPoint)
    {
        var (data, repo) = LoadTwoLibraryRepo();
        var settingsService = new InMemorySettingsService();
        var service = new StyleCheckingService(
            data,
            new RepositoryService(data, settingsService, new FileMonitoringService()),
            new CustomDictionaryService(),
            new DictionaryManagerService(),
            new CodeReviewService());

        var found = new List<LogMessage>();
        service.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        if (wholeProjectEntryPoint)
            service.StartBackgroundCheckingForRepositories(new List<Repository> { repo });
        else
            service.StartBackgroundChecking(repo);

        // Not a poll of IsRunning, for the reason the service documents: it is set by the flush loop,
        // which starts on a thread-pool thread, so a caller that looks a fixed moment after queuing
        // can see false before the loop has begun and conclude the run is over. On a CI runner under
        // the coverage collector it did exactly that, and this returned before the graph analyses had
        // reported - a failure that only ever appeared in the coverage job. The signal is armed
        // synchronously by the Start* call above and released after the final flush, so every finding
        // has been delivered through OnFindingsFound by the time this returns.
        Assert.True(service.WaitForCompletionAsync().Wait(TimeSpan.FromSeconds(30)),
            "style checking did not complete in time");

        lock (found)
            return found.ToList();
    }

    [Fact]
    public void GraphAnalyses_RunOnEverySurface_AndReportTheSameCount()
    {
        var facade = FacadeFindings();
        var wholeProject = ServiceFindings(wholeProjectEntryPoint: true);
        var singleRepository = ServiceFindings(wholeProjectEntryPoint: false);

        // The fixture must exercise both families, or the parity assertion proves nothing.
        Assert.Contains(facade, f => f.RuleId == ModelicaParser.StyleRules.RuleIds.UsesUndeclared);
        Assert.Contains(facade, f => f.RuleId == ModelicaParser.StyleRules.RuleIds.ClassDescription);

        Assert.Equal(facade.Count, wholeProject.Count);
        Assert.Equal(facade.Count, singleRepository.Count);
    }

    // --- Parse diagnostics ----------------------------------------------------------------------

    // A Documentation(info=...) annotation missing its closing quote. The parser recovers, so the
    // class still loads and every style rule reports on a tree that is missing part of the file.
    private const string UnterminatedString = """
        within;
        package P "P package"
          model A "a model"
          end A;
          annotation(Documentation(info="<html><p>docs</p>));
        end P;
        """;

    [Fact]
    public void ParseErrors_AreReportedByTheSharedFacade_WhateverTheSettings()
    {
        var data = new LibraryDataService();
        var library = data.AddLibraryFromFileAsync("P.mo", UnterminatedString).GetAwaiter().GetResult();
        var models = library.ModelIds.Select(data.GetModelById).Where(m => m is not null)!.Cast<ModelNode>().ToList();

        // No style rules at all — a check that returned nothing here would be reporting a clean bill
        // of health on code it could not read.
        var findings = LibraryCheckSession.Check(
            data.CombinedGraph, models, StyleCheckingSettings.NothingEnabled(),
            new CustomDictionaryService(), new DictionaryManagerService());

        Assert.NotEmpty(findings);
        Assert.All(findings, f => Assert.True(RuleIds.IsParseDiagnostic(f.RuleId)));
        Assert.All(findings, f => Assert.Equal(RuleSeverity.Error, f.Severity));
        Assert.Contains(findings, f => f.Message.Contains("Unterminated string literal"));
    }

    [Fact]
    public void ParseErrors_ReadIdenticallyAsFindingsAndAsMessages()
    {
        // The GUI consumes LogMessages and the CLI/MCP consume Findings. Both come from the same
        // conversion, so the wording and line numbers cannot drift between the surfaces.
        var data = new LibraryDataService();
        var library = data.AddLibraryFromFileAsync("P.mo", UnterminatedString).GetAwaiter().GetResult();
        var models = library.ModelIds.Select(data.GetModelById).Where(m => m is not null)!.Cast<ModelNode>().ToList();

        var findings = ParserErrorReporter.ToFindings(models);
        var messages = ParserErrorReporter.ToLogMessages(models);

        Assert.Equal(findings.Count, messages.Count);
        Assert.Equal(
            findings.Select(f => (f.ModelId, f.LineNumber, f.Message)).OrderBy(x => x.LineNumber).ToList(),
            messages.Select(m => (m.ModelName, m.LineNumber, m.Details)).OrderBy(x => x.LineNumber).ToList());
    }

    [Fact]
    public void ParseErrors_SurviveTheLazyReparseThatStyleCheckingTriggers()
    {
        // EnsureParsed re-parses a class in isolation. It used to overwrite the load-time errors with
        // its own, replacing the readable diagnosis and the real file line numbers — so the message a
        // user saw depended on whether anything had checked the class yet.
        var data = new LibraryDataService();
        var library = data.AddLibraryFromFileAsync("P.mo", UnterminatedString).GetAwaiter().GetResult();
        var models = library.ModelIds.Select(data.GetModelById).Where(m => m is not null)!.Cast<ModelNode>().ToList();

        var beforeCheck = ParserErrorReporter.ToFindings(models)
            .Select(f => (f.LineNumber, f.Message)).OrderBy(x => x.LineNumber).ToList();

        foreach (var model in models)
            model.Definition.EnsureParsed();

        var afterCheck = ParserErrorReporter.ToFindings(models)
            .Select(f => (f.LineNumber, f.Message)).OrderBy(x => x.LineNumber).ToList();

        Assert.Equal(beforeCheck, afterCheck);
    }

    // --- A within clause that does not match the directory (B458) -------------------------------

    /// <summary>The rule is off by default, so both surfaces are handed settings that enable it.</summary>
    private static StyleCheckingSettings WithinClauseEnabled()
    {
        var settings = new StyleCheckingSettings();
        settings.SetRuleEnabled(RuleIds.WithinClause, true);
        return settings;
    }

    /// <summary>
    /// A library on disk with two files whose within clause names a package other than the one
    /// whose directory they are in, loaded the way every surface loads a directory.
    /// </summary>
    private static (LibraryDataService data, Repository repo, string root) LoadMisplacedWithinLibrary()
    {
        var root = Path.Combine(Path.GetTempPath(), "mlqt-within-parity-" + Guid.NewGuid().ToString("N"));
        var lib = Path.Combine(root, "Lib");
        Directory.CreateDirectory(Path.Combine(lib, "Sub"));
        File.WriteAllText(Path.Combine(lib, "package.mo"), "within;\npackage Lib\n  package Q\n  end Q;\nend Lib;\n");
        File.WriteAllText(Path.Combine(lib, "R.mo"), "within Lib.Q;\nmodel R\nend R;\n");
        File.WriteAllText(Path.Combine(lib, "Sub", "package.mo"), "within Lib;\npackage Sub\nend Sub;\n");
        File.WriteAllText(Path.Combine(lib, "Sub", "X.mo"), "within Lib;\nmodel X\nend X;\n");
        File.WriteAllText(Path.Combine(lib, "Sub", "Y.mo"), "within Lib.Sub;\nmodel Y\nend Y;\n");

        var data = new LibraryDataService();
        var repo = new Repository { Name = "WithinRepo", StyleSettings = WithinClauseEnabled() };
        var library = data.AddLibraryFromDirectoryAsync(lib).GetAwaiter().GetResult();
        library.RepositoryId = repo.Id;
        PackageCodeTrimmer.TrimStandaloneChildren(data.CombinedGraph);
        return (data, repo, root);
    }

    [Fact]
    public void AWithinClauseThatDoesNotMatchItsDirectory_IsReportedAlikeByEverySurface()
    {
        var (data, repo, root) = LoadMisplacedWithinLibrary();
        try
        {
            var models = data.Libraries.SelectMany(l => l.ModelIds).Select(data.GetModelById)
                .Where(m => m is not null && !m.IsParseFailurePlaceholder)!.Cast<ModelNode>().ToList();
            var facade = LibraryCheckSession
                .Check(data.CombinedGraph, models, WithinClauseEnabled(),
                    new CustomDictionaryService(), new DictionaryManagerService())
                .Where(f => f.RuleId == RuleIds.WithinClause)
                .Select(f => f.ModelId).OrderBy(id => id, StringComparer.Ordinal).ToList();

            var service = new StyleCheckingService(
                data,
                new RepositoryService(data, new InMemorySettingsService(), new FileMonitoringService()),
                new CustomDictionaryService(),
                new DictionaryManagerService(),
                new CodeReviewService());
            var found = new List<LogMessage>();
            service.OnFindingsFound += v => { lock (found) found.AddRange(v); };
            service.StartBackgroundChecking(repo);
            Assert.True(service.WaitForCompletionAsync().Wait(TimeSpan.FromSeconds(30)),
                "style checking did not complete in time");

            List<string> gui;
            lock (found)
                gui = found.Where(m => m.RuleId == RuleIds.WithinClause)
                    .Select(m => m.ModelName).OrderBy(id => id, StringComparer.Ordinal).ToList();

            // R.mo in Lib/ saying Lib.Q, and X.mo in Lib/Sub/ saying Lib; Y and both package.mo files
            // say what they should.
            Assert.Equal(["Lib.Q.R", "Lib.X"], facade);
            Assert.Equal(facade, gui);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void SingleRepositoryCheck_RunsDependencyRequiringGraphAnalyzers()
    {
        // The reported bug in one assertion: Apply-in-settings checks a single repository, and used
        // to skip the graph analyzers entirely — so this finding was missing until the next restart.
        var findings = ServiceFindings(wholeProjectEntryPoint: false);

        Assert.Contains(findings, f => f.RuleId == ModelicaParser.StyleRules.RuleIds.UsesUndeclared);
    }

    [Fact]
    public void TheNamingRulesAreBuiltOncePerRun_AndTheFindingsAreUnchanged()
    {
        // The config is derived from the settings alone, so it is the same for every class in a run.
        // It is built with the other once-per-run inputs in StyleCheckContext; the per-class fallback
        // has to agree with it exactly, or which path a surface takes would decide what it reports.
        var settings = new StyleCheckingSettings { FollowNamingConvention = true };
        settings.NamingConvention.RecordNaming = ModelicaParser.StyleRules.NamingStyle.PascalCase;

        var data = new LibraryDataService();
        data.AddLibraryFromFileAsync("R.mo",
                "record lower_case_rec\n  Real x;\nend lower_case_rec;")
            .GetAwaiter().GetResult();
        var node = data.CombinedGraph.ModelNodes.Single();

        var context = StyleCheckContext.Build(settings, data.CombinedGraph, spellChecker: null);
        Assert.NotNull(context.NamingConfig);

        var viaContext = StyleCheckRunner.RunFindings(node, settings, context);
        node.Definition.ParsedCode = null;
        var viaFallback = StyleChecking.RunStyleCheckingFindings(node.Definition, settings, node.Id);

        Assert.Equal(
            viaFallback.Select(f => f.Fingerprint).OrderBy(f => f, StringComparer.Ordinal),
            viaContext.Select(f => f.Fingerprint).OrderBy(f => f, StringComparer.Ordinal));
        Assert.Contains(viaContext, f => f.RuleId == ModelicaParser.StyleRules.RuleIds.NamingConvention);
    }

    [Fact]
    public void AnEmptyLanguageList_MeansTheBundledDictionariesEverywhere()
    {
        // "When empty, defaults to all bundled dictionaries" is what the setting documents. The app
        // built its checker through its own copy of the construction, which read an empty list as no
        // dictionaries at all: every word a misspelling and no suggestions, while CI checking the same
        // library was fine. Deselecting every language in the settings is all it took.
        var libraries = new LibraryDataService();
        var settingsService = new InMemorySettingsService();
        var monitoring = new FileMonitoringService();
        var repositories = new RepositoryService(libraries, settingsService, monitoring);
        var service = new StyleCheckingService(
            libraries,
            repositories,
            new CustomDictionaryService(),
            new DictionaryManagerService(),
            new CodeReviewService());

        var app = service.EnsureSpellChecker(@"C:\repos\R", new List<string>());
        var headless = SpellCheckerFactory.Build(new List<string>(), [], new DictionaryManagerService());

        Assert.True(app.IsCorrect("house"));
        Assert.Equal(headless.IsCorrect("house"), app.IsCorrect("house"));
        Assert.Equal(headless.Suggest("hosue").Count > 0, app.Suggest("hosue").Count > 0);
    }

    [Fact]
    public void CheckingAClass_LeavesItsCoverageMeasured()
    {
        // The whole point: the app's style-checking pass has parsed the class anyway, so the Coverage
        // tab finds the work done instead of parsing every class in the project again.
        var data = new LibraryDataService();
        data.AddLibraryFromFileAsync("P.mo", Library).GetAwaiter().GetResult();
        var graph = data.CombinedGraph;
        var node = graph.ModelNodes.First(m => m.Id == "P.A");
        Assert.Null(node.Definition.Coverage);

        var context = StyleCheckContext.Build(Settings(), graph, spellChecker: null, collectCoverage: true);
        StyleCheckRunner.RunFindings(node, Settings(), context);

        Assert.NotNull(node.Definition.Coverage);
    }

    [Fact]
    public void CheckingWithoutAskingForCoverage_MeasuresNothing()
    {
        // A CI run that never reports coverage should not pay for measuring it.
        var data = new LibraryDataService();
        data.AddLibraryFromFileAsync("P.mo", Library).GetAwaiter().GetResult();
        var graph = data.CombinedGraph;
        var node = graph.ModelNodes.First(m => m.Id == "P.A");

        var context = StyleCheckContext.Build(Settings(), graph, spellChecker: null);
        StyleCheckRunner.RunFindings(node, Settings(), context);

        Assert.Null(node.Definition.Coverage);
    }

    // --- Diagram lines (B535) -------------------------------------------------------------------

    // Two components joined by a line through a third, with a diagonal last segment that stops seven
    // units off its connector: one finding for each of three of the four MLQT.Diagram rules.
    private const string DiagramParts = """
        within;
        package D "Diagram parts"
          connector Pin "A pin"
            Real v "A potential";
            flow Real i "A flow";
            annotation(Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
          end Pin;
          model Two "A two-pin component"
            Pin p "Left" annotation(Placement(transformation(extent={{-110,-10},{-90,10}})));
            Pin n "Right" annotation(Placement(transformation(extent={{90,-10},{110,10}})));
            annotation(Icon(graphics={Rectangle(extent={{-100,-50},{100,50}})}));
          end Two;
        end D;
        """;

    private const string DiagramUser = """
        within;
        model T "Lines drawn badly"
          D.Two a "Between" annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
          D.Two b "Left" annotation(Placement(transformation(extent={{-50,-10},{-30,10}})));
          D.Two c "Right" annotation(Placement(transformation(extent={{30,-10},{50,10}})));
        equation
          connect(b.n, c.p) annotation(Line(points={{-30,0},{20,0},{30,7}}));
        end T;
        """;

    private static StyleCheckingSettings DiagramSettings()
    {
        var settings = StyleCheckingSettings.NothingEnabled();
        foreach (var rule in new ModelicaGraph.Analysis.DiagramLineAnalyzer().RuleIds)
            settings.RuleSeverities[rule] = RuleSeverity.Warning;
        return settings;
    }

    [Fact]
    public void DiagramLineFindings_AreTheSameFromTheCliAndMcpPath_AndTheDesktopApps()
    {
        (LibraryDataService data, Repository repo) Load()
        {
            var data = new LibraryDataService();
            var repo = new Repository { Name = "DiagramRepo", StyleSettings = DiagramSettings() };
            foreach (var (file, code) in new[] { ("D.mo", DiagramParts), ("T.mo", DiagramUser) })
                data.AddLibraryFromFileAsync(file, code).GetAwaiter().GetResult().RepositoryId = repo.Id;
            PackageCodeTrimmer.TrimStandaloneChildren(data.CombinedGraph);
            return (data, repo);
        }

        var (facadeData, _) = Load();
        var models = facadeData.Libraries.SelectMany(l => l.ModelIds).Select(facadeData.GetModelById)
            .Where(m => m is not null && !m.IsParseFailurePlaceholder)!.Cast<ModelNode>().ToList();
        var facade = LibraryCheckSession
            .Check(facadeData.CombinedGraph, models, DiagramSettings(), new CustomDictionaryService(), new DictionaryManagerService())
            .Select(f => $"{f.RuleId} {f.ModelId}:{f.LineNumber} {f.Fingerprint}")
            .Order(StringComparer.Ordinal).ToList();

        var (data, repo) = Load();
        var service = new StyleCheckingService(
            data,
            new RepositoryService(data, new InMemorySettingsService(), new FileMonitoringService()),
            new CustomDictionaryService(),
            new DictionaryManagerService(),
            new CodeReviewService());
        var found = new List<LogMessage>();
        service.OnFindingsFound += v => { lock (found) found.AddRange(v); };
        service.StartBackgroundChecking(repo);
        Assert.True(service.WaitForCompletionAsync().Wait(TimeSpan.FromSeconds(30)),
            "style checking did not complete in time");
        List<string> gui;
        lock (found)
            gui = found.Where(m => m.RuleId?.StartsWith("MLQT.Diagram.", StringComparison.Ordinal) == true)
                .Select(m => $"{m.RuleId} {m.ModelName}:{m.LineNumber} {m.Fingerprint}")
                .Order(StringComparer.Ordinal).ToList();

        // Through a, off c.p, diagonal - all on the connect, the sixth line of the class as it is
        // stored, which starts at `model T` (the `within;` above it is the file's).
        Assert.Equal(3, facade.Count);
        Assert.All(facade, f => Assert.Contains(" T:6 ", f));
        Assert.Equal(facade, gui);
    }
}
