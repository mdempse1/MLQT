using MLQT.Services;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;
using ModelicaGraph;
using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;

namespace MLQT.Services.Tests;

/// <summary>
/// Unit tests for the StyleCheckingService class.
/// </summary>
public class StyleCheckingServiceTests
{
    private LibraryDataService _libraryDataService = null!;
    private RepositoryService _repositoryService = null!;
    private InMemorySettingsService _settingsService = null!;
    private CodeReviewService _codeReviewService = null!;

    private StyleCheckingService CreateService()
    {
        _libraryDataService = new LibraryDataService();
        _settingsService = new InMemorySettingsService();
        var fileMonitoringService = new FileMonitoringService();
        _repositoryService = new RepositoryService(_libraryDataService, _settingsService, fileMonitoringService);
        var customDictionaryService = new StubCustomDictionaryService();
        var dictionaryManagerService = new StubDictionaryManagerService();
        _codeReviewService = new CodeReviewService();
        return new StyleCheckingService(_libraryDataService,
            _repositoryService,
            customDictionaryService,
            dictionaryManagerService,
            _codeReviewService);
    }

    private class StubCustomDictionaryService : ICustomDictionaryService
    {
#pragma warning disable CS0067
        public event Action<string>? OnDictionaryChanged;
#pragma warning restore CS0067
        public string? LegacyMachineDictionaryPath => null;
        public string PathFor(string repositoryRoot) => Path.Combine(repositoryRoot, ".mlqt", "dictionary.txt");
        public IReadOnlyCollection<string> WordsFor(string? repositoryRoot) => Array.Empty<string>();
        public Task AddWordAsync(string repositoryRoot, string word) => Task.CompletedTask;
        public Task RemoveWordAsync(string repositoryRoot, string word) => Task.CompletedTask;
        public Task<IReadOnlyCollection<string>> LoadAsync(string repositoryRoot) =>
            Task.FromResult<IReadOnlyCollection<string>>(Array.Empty<string>());
        public Task<int> MergeFromAsync(string repositoryRoot, string sourceFile) => Task.FromResult(0);
        public Task ExportAsync(string repositoryRoot, string targetFile) => Task.CompletedTask;
    }

    private class StubDictionaryManagerService : IDictionaryManagerService
    {
        public IReadOnlyList<DictionaryInfo> GetAvailableDictionaries() => new List<DictionaryInfo>
        {
            new("en_US", "English (US)", IsBundled: true),
            new("en_GB", "English (UK)", IsBundled: true)
        };
        public Task<string?> ImportDictionaryAsync(string affFilePath, string dicFilePath) => Task.FromResult<string?>(null);
        public Task<bool> RemoveImportedDictionaryAsync(string languageCode) => Task.FromResult(false);
        public ModelicaParser.SpellChecking.DictionarySource? GetImportedDictionaryPaths(string languageCode) => null;
#pragma warning disable CS0067
        public event Action? OnDictionariesChanged;
#pragma warning restore CS0067
    }

    /// <summary>
    /// Helper to create a repository with models loaded into LibraryDataService.
    /// </summary>
    private async Task<Repository> CreateRepositoryWithModelsAsync(
        StyleCheckingSettings? settings = null,
        params (string id, string code)[] models)
    {
        var repo = new Repository
        {
            Name = "TestRepo",
            StyleSettings = settings ?? new StyleCheckingSettings()
        };

        foreach (var (id, code) in models)
        {
            var library = await _libraryDataService.AddLibraryFromFileAsync($"{id}.mo", code);
            library.RepositoryId = repo.Id;
        }

        return repo;
    }

    /// <summary>
    /// A repository registered with the RepositoryService, so a model in it resolves to it. The
    /// lightweight fixture above builds a Repository the service never sees, which used to be
    /// papered over by an app-level fallback; rules now come only from the repository a class is in.
    /// </summary>
    private async Task<Repository> AddRegisteredRepositoryAsync(
        string directory, StyleCheckingSettings settings, string classCode)
    {
        var libraryDir = Path.Combine(directory, "P");
        Directory.CreateDirectory(libraryDir);
        await File.WriteAllTextAsync(Path.Combine(libraryDir, "package.mo"), classCode);
        await File.WriteAllTextAsync(Path.Combine(libraryDir, "package.order"), "");

        var added = await _repositoryService.AddRepositoryAsync(directory, startMonitoring: false);
        await _repositoryService.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = settings;
        return added.Repository;
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "mlqt-style-checking", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void IsRunning_InitiallyFalse()
    {
        var service = CreateService();

        Assert.False(service.IsRunning);
    }

    [Fact]
    public void QueuedCount_InitiallyZero()
    {
        var service = CreateService();

        Assert.Equal(0, service.QueuedCount);
    }

    [Fact]
    public async Task CheckModelAsync_ReturnsFindingsForBadModel()
    {
        var service = CreateService();
        var settings = new StyleCheckingSettings { ClassHasDescription = true };

        // Model without description string
        var model = new ModelDefinition("TestModel", @"model TestModel
  Real x;
end TestModel;");

        var findings = await service.CheckModelAsync(model, settings);

        // Should have finding for missing description
        Assert.NotEmpty(findings);
    }

    [Fact]
    public async Task CheckModelAsync_ReturnsEmptyForGoodModel()
    {
        var service = CreateService();
        var settings = new StyleCheckingSettings
        {
            ClassHasDescription = false,
            ClassHasDocumentationInfo = false,
            ClassHasDocumentationRevisions = false,
            ClassHasIcon = false,
            ParameterHasDescription = false,
            ConstantHasDescription = false,
            ImportStatementsFirst = false,
            ComponentsBeforeClasses = false,
            OneOfEachSection = false,
            DontMixEquationAndAlgorithm = false,
            DontMixConnections = false,
            InitialEQAlgoFirst = false,
            InitialEQAlgoLast = false,
            FollowNamingConvention = false,
            SpellCheckDescription = false,
            SpellCheckDocumentation = false
        };

        var model = new ModelDefinition("TestModel", @"model TestModel
  Real x;
end TestModel;");

        var findings = await service.CheckModelAsync(model, settings);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task CheckModelAsync_SetsStyleRulesChecked()
    {
        var service = CreateService();
        var settings = new StyleCheckingSettings { ClassHasDescription = false };

        var model = new ModelDefinition("TestModel", "model TestModel end TestModel;");

        Assert.False(model.StyleRulesChecked);

        await service.CheckModelAsync(model, settings);

        Assert.True(model.StyleRulesChecked);
    }

    [Fact]
    public async Task StartBackgroundCheckingAsync_FiresOnProgressChangedEvent()
    {
        var service = CreateService();
        var eventFired = false;
        service.OnProgressChanged += (_) => eventFired = true;

        var repo = await CreateRepositoryWithModelsAsync(
            new StyleCheckingSettings { ClassHasDescription = true },
            ("TestModel", "model TestModel end TestModel;"));

        await service.StartBackgroundCheckingAsync(repo);

        // Wait for background processing to complete
        await WaitForCompletionAsync(service);

        Assert.True(eventFired);
    }

    [Fact]
    public async Task StartBackgroundCheckingAsync_FiresOnFindingsFoundEvent()
    {
        var service = CreateService();
        var settings = new StyleCheckingSettings { ClassHasDescription = true };

        var findingsReceived = new List<LogMessage>();
        service.OnFindingsFound += v => findingsReceived.AddRange(v);

        var repo = await CreateRepositoryWithModelsAsync(
            settings,
            ("TestModel", "model TestModel Real x; end TestModel;"));

        await service.StartBackgroundCheckingAsync(repo);

        // Wait for background processing and flush to complete
        await WaitForCompletionAsync(service);

        Assert.NotEmpty(findingsReceived);
    }

    [Fact]
    public async Task StartBackgroundCheckingAsync_UsesRepositorySettings()
    {
        var service = CreateService();
        var findingsReceived = new List<LogMessage>();
        service.OnFindingsFound += v => findingsReceived.AddRange(v);

        // Create repo with description checking disabled - should find no findings
        var repo = await CreateRepositoryWithModelsAsync(
            new StyleCheckingSettings { ClassHasDescription = false },
            ("TestModel", "model TestModel Real x; end TestModel;"));

        await service.StartBackgroundCheckingAsync(repo);
        await WaitForCompletionAsync(service);

        Assert.Empty(findingsReceived);
    }

    [Fact]
    public async Task CheckModelsAsync_ReChecksSpecificModels()
    {
        var service = CreateService();
        var findingsReceived = new List<LogMessage>();
        service.OnFindingsFound += v => findingsReceived.AddRange(v);

        var directory = NewTempDirectory();
        try
        {
        await AddRegisteredRepositoryAsync(
            directory,
            new StyleCheckingSettings { ClassHasDescription = true },
            "within;\npackage P\n  model TestModel\n    Real x;\n  end TestModel;\nend P;\n");

        // Mark models as already checked
        var graph = _libraryDataService.CombinedGraph;
        foreach (var modelNode in graph.ModelNodes)
        {
            modelNode.Definition.StyleRulesChecked = true;
        }

        // CheckModelsAsync should reset the flag and re-check
        var modelIds = graph.ModelNodes.Select(m => m.Id).ToList();
        await service.CheckModelsAsync(modelIds, graph);
        await WaitForCompletionAsync(service);

        Assert.NotEmpty(findingsReceived);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task CheckModelsAsync_WithEmptyList_ReturnsEarly()
    {
        var service = CreateService();
        var findingsReceived = new List<LogMessage>();
        service.OnFindingsFound += v => findingsReceived.AddRange(v);

        await service.CheckModelsAsync(new List<string>(), _libraryDataService.CombinedGraph);

        Assert.Empty(findingsReceived);
    }

    /// <summary>
    /// B390. The app puts parse errors on the findings list by reading them off the classes, and it
    /// did so before the check - the pass that parses them. A class whose code had been replaced in
    /// memory (Format All) records its errors when the check first parses it, and those reached the
    /// list only when something unrelated re-read them later: the tree badge said "1 parser error" and
    /// the panel it pointed at had none. The same ordering B352 fixed in LibraryCheckSession.
    /// </summary>
    [Fact]
    public async Task AParseErrorRecordedDuringTheCheck_IsOnTheFindingsListWhenItCompletes()
    {
        var service = CreateService();
        var directory = NewTempDirectory();
        try
        {
            await AddRegisteredRepositoryAsync(
                directory,
                new StyleCheckingSettings { ClassHasDescription = true },
                "within;\npackage P \"p\"\n  model M \"m\"\n    Real x;\n  end M;\nend P;\n");
            var graph = _libraryDataService.CombinedGraph;
            var model = graph.ModelNodes.Single(m => m.Id == "P.M");

            // What Format All does: new code in memory, nothing reloaded. This code does not parse,
            // and nothing has parsed it yet.
            model.Definition.ModelicaCode = "model M \"m\"\n  Real x\n  Real y;\nend M;";
            Assert.Empty(model.Definition.ParserErrors);

            await service.CheckModelsAsync(["P.M"], graph);
            await service.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.NotEmpty(model.Definition.ParserErrors);   // the check did record it...
            var message = Assert.Single(_codeReviewService.LogMessages,
                m => m.Source == LogMessage.ParserSource && m.ModelName == "P.M");   // ...and reported it
            Assert.Equal(model.Definition.ParserErrors[0].Line, message.LineNumber);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ReSurfacingAfterTheCheck_DoesNotDuplicateAParseErrorAlreadyOnTheList()
    {
        // The load's own errors were put on the list before the check; reading them again after it
        // must replace them, not add a second copy.
        var service = CreateService();
        var directory = NewTempDirectory();
        try
        {
            await AddRegisteredRepositoryAsync(
                directory,
                new StyleCheckingSettings { ClassHasDescription = true },
                "within;\npackage P \"p\"\n  model M \"m\"\n    Real x\n  end M;\nend P;\n");
            var graph = _libraryDataService.CombinedGraph;
            var broken = graph.ModelNodes.Where(m => m.HasParserErrors).ToList();
            Assert.NotEmpty(broken);
            _codeReviewService.AddLogMessages(MLQT.Services.Checking.ParserErrorReporter.ToLogMessages(broken));
            var before = _codeReviewService.LogMessages.Count(m => m.Source == LogMessage.ParserSource);

            await service.CheckModelsAsync(graph.ModelNodes.Select(m => m.Id).ToList(), graph);
            await service.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(before, _codeReviewService.LogMessages.Count(m => m.Source == LogMessage.ParserSource));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task StartBackgroundChecking_Sync_FiresOnProgressChangedEvent()
    {
        var service = CreateService();
        var eventFired = false;
        service.OnProgressChanged += (_) => eventFired = true;

        var repo = await CreateRepositoryWithModelsAsync(
            new StyleCheckingSettings { ClassHasDescription = true },
            ("TestModel", "model TestModel end TestModel;"));

        service.StartBackgroundChecking(repo);

        await WaitForCompletionAsync(service);

        Assert.True(eventFired);
    }

    [Fact]
    public async Task StartBackgroundCheckingAsync_WithNullStyleSettings_UsesDefaults()
    {
        var service = CreateService();

        // Create repo without style settings - service should use defaults from settings service
        var repo = new Repository { Name = "TestRepo", StyleSettings = null };
        var library = await _libraryDataService.AddLibraryFromFileAsync("test.mo", "model TestModel end TestModel;");
        library.RepositoryId = repo.Id;

        // Should not throw even with null style settings
        await service.StartBackgroundCheckingAsync(repo);
        await WaitForCompletionAsync(service);

        Assert.NotNull(repo.StyleSettings); // Should have been set during processing
    }

    [Fact]
    public void StartBackgroundChecking_Sync_WithNullStyleSettings_DoesNotThrow()
    {
        var service = CreateService();
        var repo = new Repository { Name = "TestRepo", StyleSettings = null };

        // Should not throw
        service.StartBackgroundChecking(repo);
    }

    [Fact]
    public async Task StartBackgroundCheckingAsync_NoRulesEnabled_SkipsProcessing()
    {
        var service = CreateService();
        bool? completionSignal = null;
        service.OnProgressChanged += (allComplete) => completionSignal = allComplete;

        var repo = await CreateRepositoryWithModelsAsync(
            StyleCheckingSettings.NothingEnabled(), // all rules disabled, including the default-on one
            ("TestModel", "model TestModel end TestModel;"));

        await service.StartBackgroundCheckingAsync(repo);

        // With no rules enabled, should return immediately without starting workers
        Assert.False(service.IsRunning);
        Assert.Equal(0, service.QueuedCount);
        // Should signal completion so the UI knows style checking is done
        Assert.True(completionSignal);
    }

    [Fact]
    public async Task StartBackgroundChecking_Sync_NoRulesEnabled_SkipsProcessing()
    {
        var service = CreateService();
        bool? completionSignal = null;
        service.OnProgressChanged += (allComplete) => completionSignal = allComplete;

        var repo = await CreateRepositoryWithModelsAsync(
            StyleCheckingSettings.NothingEnabled(), // all rules disabled, including the default-on one
            ("TestModel", "model TestModel end TestModel;"));

        service.StartBackgroundChecking(repo);

        // With no rules enabled, should return immediately without starting workers
        Assert.False(service.IsRunning);
        Assert.Equal(0, service.QueuedCount);
        // Should signal completion so the UI knows style checking is done
        Assert.True(completionSignal);
    }

    [Fact]
    public async Task StartBackgroundCheckingForRepositories_WithMultipleRepos_ProcessesAll()
    {
        var service = CreateService();
        var findingsReceived = new List<LogMessage>();
        service.OnFindingsFound += v => findingsReceived.AddRange(v);

        var settings = new StyleCheckingSettings { ClassHasDescription = true };

        var repo1 = await CreateRepositoryWithModelsAsync(settings,
            ("Model1", "model Model1 Real x; end Model1;"));
        var repo2 = new Repository
        {
            Name = "TestRepo2",
            StyleSettings = new StyleCheckingSettings { ClassHasDescription = true }
        };
        var lib2 = await _libraryDataService.AddLibraryFromFileAsync("Model2.mo", "model Model2 Real y; end Model2;");
        lib2.RepositoryId = repo2.Id;

        service.StartBackgroundCheckingForRepositories(new List<Repository> { repo1, repo2 });
        await WaitForCompletionAsync(service);

        Assert.NotEmpty(findingsReceived);
    }

    [Fact]
    public async Task StartBackgroundCheckingForRepositories_AllSkipped_SignalsCompletion()
    {
        var service = CreateService();
        bool? completionSignal = null;
        service.OnProgressChanged += (allComplete) => completionSignal = allComplete;

        var repo1 = await CreateRepositoryWithModelsAsync(new StyleCheckingSettings(),
            ("Model1", "model Model1 end Model1;"));
        var repo2 = await CreateRepositoryWithModelsAsync(new StyleCheckingSettings(),
            ("Model2", "model Model2 end Model2;"));

        service.StartBackgroundCheckingForRepositories(new List<Repository> { repo1, repo2 });
        // Asynchronous now: nothing has rules, but the classes are still measured for the Coverage
        // tab, and completion means that work has finished too.
        await service.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(completionSignal);
    }

    [Fact]
    public async Task StartBackgroundCheckingForRepositories_NullSettings_LoadsDefaults()
    {
        var service = CreateService();

        var repo = new Repository { Name = "TestRepo", StyleSettings = null };
        var library = await _libraryDataService.AddLibraryFromFileAsync("test.mo", "model TestModel end TestModel;");
        library.RepositoryId = repo.Id;

        // Should not throw
        service.StartBackgroundCheckingForRepositories(new List<Repository> { repo });
        await WaitForCompletionAsync(service);

        Assert.NotNull(repo.StyleSettings);
    }

    [Fact]
    public void AClassWithNoRepository_StillGetsSuggestions()
    {
        // Suggestions come from the language dictionaries, which are installed per machine and belong
        // to nobody. Only recording an accepted word needs a repository. Tying the two together made
        // the correction menu say "No suggestions found" for a class MLQT could not place in one,
        // which is a different statement from "this word has no suggestions".
        var service = CreateService();

        var checker = service.EnsureSpellChecker(null);

        Assert.False(checker.IsCorrect("presure"));
        Assert.NotEmpty(checker.Suggest("presure"));
    }

    [Fact]
    public void TheNoRepositoryChecker_IsSeparateFromARepositorysOwn()
    {
        // It has no accepted words, so it must not be handed out as any repository's checker.
        var service = CreateService();

        Assert.NotSame(service.EnsureSpellChecker(null), service.EnsureSpellChecker(@"C:\repos\Alpha"));
    }

    [Fact]
    public void EnsureSpellChecker_CreatesOnePerRepository()
    {
        // The accepted words live with the repository, so two repositories must not share a checker
        // — that would let one repository's spellings silence findings in another.
        var service = CreateService();

        var first = service.EnsureSpellChecker(@"C:
epos\Alpha");
        var second = service.EnsureSpellChecker(@"C:
epos\Beta");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first, second);
    }

    [Fact]
    public void EnsureSpellChecker_ReturnsSameInstanceForTheSameRepository()
    {
        var service = CreateService();

        var first = service.EnsureSpellChecker(@"C:
epos\Alpha");
        var second = service.EnsureSpellChecker(@"C:
epos\Alpha");

        Assert.Same(first, second);
    }

    [Fact]
    public void EnsureSpellChecker_RebuildsWhenTheLanguagesChange()
    {
        var service = CreateService();

        var english = service.EnsureSpellChecker(@"C:
epos\Alpha", new[] { "en_US" });
        var british = service.EnsureSpellChecker(@"C:
epos\Alpha", new[] { "en_GB" });

        Assert.NotSame(english, british);
    }

    [Fact]
    public async Task ARepositoryThatIsRemoved_TakesItsSpellCheckerWithIt()
    {
        // A checker holds its own copy of the language dictionaries, about 20 MB. Kept for every
        // repository a session had ever checked, each project switch left the last project's behind.
        var service = CreateService();
        var kept = NewTempDirectory();
        var removed = NewTempDirectory();
        try
        {
            const string code = "within;\npackage P\nend P;\n";
            await AddRegisteredRepositoryAsync(kept, new StyleCheckingSettings(), code);
            var leaving = await AddRegisteredRepositoryAsync(removed, new StyleCheckingSettings(), code);

            var keptChecker = service.EnsureSpellChecker(kept);
            var noRepository = service.EnsureSpellChecker(null);
            var gone = CheckerOf(service, removed);

            _repositoryService.RemoveRepository(leaving.Id);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(gone.IsAlive, "the removed repository's spell checker is still held");
            Assert.Same(keptChecker, service.EnsureSpellChecker(kept));
            Assert.Same(noRepository, service.EnsureSpellChecker(null));
        }
        finally
        {
            try { Directory.Delete(kept, recursive: true); } catch (IOException) { }
            try { Directory.Delete(removed, recursive: true); } catch (IOException) { }
        }
    }

    // Not inlined, so no local of the test holds the checker it asks about.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference CheckerOf(StyleCheckingService service, string root) =>
        new(service.EnsureSpellChecker(root));

    [Fact]
    public async Task CheckModelsAsync_GroupsModelsByRepository()
    {
        var service = CreateService();
        var findingsReceived = new List<LogMessage>();
        service.OnFindingsFound += v => findingsReceived.AddRange(v);

        var directory = NewTempDirectory();
        try
        {
            await AddRegisteredRepositoryAsync(
                directory,
                new StyleCheckingSettings { ClassHasDescription = true },
                "within;\npackage P\n  model Model1\n    Real x;\n  end Model1;\nend P;\n");

            var graph = _libraryDataService.CombinedGraph;
            var modelIds = graph.ModelNodes.Select(m => m.Id).ToList();
            await service.CheckModelsAsync(modelIds, graph);
            await WaitForCompletionAsync(service);

            // The classes are checked with their own repository's rules.
            Assert.NotEmpty(findingsReceived);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task StartBackgroundCheckingAsync_WithSpellCheckEnabled_CreatesSpellChecker()
    {
        var service = CreateService();
        var settings = new StyleCheckingSettings { SpellCheckDescription = true };

        var repo = await CreateRepositoryWithModelsAsync(settings,
            ("TestModel", "model TestModel \"A good description\" Real x; end TestModel;"));

        await service.StartBackgroundCheckingAsync(repo);
        await WaitForCompletionAsync(service);

        Assert.NotNull(service.GetSpellCheckerIfNeeded(repo));
    }

    [Fact]
    public async Task ReRun_ClearsOldStyleCheckingFindingsFromCodeReviewService()
    {
        var service = CreateService();
        var findingsReceived = new List<LogMessage>();
        service.OnFindingsFound += v =>
        {
            _codeReviewService.AddLogMessages(v);
            findingsReceived.AddRange(v);
        };

        var settings = new StyleCheckingSettings { ClassHasDescription = true };
        var repo = await CreateRepositoryWithModelsAsync(settings,
            ("TestModel", "model TestModel Real x; end TestModel;"));

        // First run — produces findings
        service.StartBackgroundChecking(repo);
        await WaitForCompletionAsync(service);
        var firstRunCount = _codeReviewService.LogMessages.Count;
        Assert.True(firstRunCount > 0, "First run should produce findings");

        // Second run — old findings should be cleared, not duplicated
        findingsReceived.Clear();
        service.StartBackgroundChecking(repo);
        await WaitForCompletionAsync(service);

        Assert.Equal(firstRunCount, _codeReviewService.LogMessages.Count);
    }

    [Fact]
    public async Task ReRun_PreservesNonStyleCheckingMessages()
    {
        var service = CreateService();
        service.OnFindingsFound += v => _codeReviewService.AddLogMessages(v);

        // Add a non-style-checking message (e.g., a parser error)
        _codeReviewService.AddLogMessage(new LogMessage("SomeModel", "Parser error", 1, "Syntax error"));

        var settings = new StyleCheckingSettings { ClassHasDescription = true };
        var repo = await CreateRepositoryWithModelsAsync(settings,
            ("TestModel", "model TestModel Real x; end TestModel;"));

        service.StartBackgroundChecking(repo);
        await WaitForCompletionAsync(service);

        // Parser error should survive style checking re-run
        Assert.Contains(_codeReviewService.LogMessages, m => m.Source != "StyleChecking" && m.Summary == "Syntax error");
    }

    [Fact]
    public void StyleCheckingFindings_HaveSourceSetToStyleChecking()
    {
        var settings = new StyleCheckingSettings { ClassHasDescription = true };
        var model = new ModelDefinition("TestModel", "model TestModel Real x; end TestModel;");

        var findings = StyleChecking.RunStyleChecking(model, settings, "Pkg.TestModel");

        Assert.NotEmpty(findings);
        Assert.All(findings, v => Assert.Equal("StyleChecking", v.Source));
    }

    /// <summary>
    /// Waits for the style checking service to finish processing.
    /// </summary>
    [Fact]
    public void WaitForCompletionAsync_WithNothingRunning_IsAlreadyComplete()
    {
        Assert.True(CreateService().WaitForCompletionAsync().IsCompleted);
    }

    [Fact]
    public async Task WaitForCompletionAsync_ReturnsOnlyOnceTheCheckingHasFinished()
    {
        // The Start* methods queue work and return, so a caller that treated them as the whole run
        // reported the step complete and handed the app back while every core was still checking —
        // a UI that barely responds under a dialog that says it has finished.
        var service = CreateService();
        var findings = new List<LogMessage>();
        service.OnFindingsFound += v => { lock (findings) findings.AddRange(v); };

        var repo = await CreateRepositoryWithModelsAsync(
            new StyleCheckingSettings { ClassHasDescription = true },
            ("A", "model A Real x; end A;"),
            ("B", "model B Real y; end B;"));

        service.StartBackgroundCheckingForRepositories([repo]);
        await service.WaitForCompletionAsync();

        Assert.False(service.IsRunning);
        lock (findings)
            Assert.NotEmpty(findings);   // already delivered when the wait returned — no polling
    }

    [Fact]
    public async Task WaitForCompletionAsync_WithNoRulesEnabled_DoesNotWaitForever()
    {
        // Nothing is queued, so no completion is ever signalled by the flush loop — the case that
        // once left the startup dialog spinning with no way out.
        var service = CreateService();
        var repo = await CreateRepositoryWithModelsAsync(
            new StyleCheckingSettings(), ("A", "model A Real x; end A;"));

        service.StartBackgroundCheckingForRepositories([repo]);

        await service.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StyleChecking_DoesNotMeasureCoverage_ForARepositoryWithNoRules()
    {
        // Coverage follows the rules. With everything Off the Coverage tab has no rows for this
        // repository, so measuring its classes would be a tree walk each for a report nobody sees.
        var service = CreateService();
        var repo = await CreateRepositoryWithModelsAsync(
            StyleCheckingSettings.NothingEnabled(),   // nothing enabled
            ("A", "model A \"a\"\n  Real x;\nequation\n  x = 1;\nend A;"));

        var node = _libraryDataService.CombinedGraph.ModelNodes.First(m => m.Id == "A");

        service.StartBackgroundCheckingForRepositories([repo]);
        await service.WaitForCompletionAsync();

        Assert.Null(node.Definition.Coverage);
    }

    [Fact]
    public async Task StyleChecking_MeasuresOnlyTheDimensionsTheRepositoryTracks()
    {
        // The sweep and the workers measure the same set — what this repository would show — so a
        // class reached by neither still reports the same dimensions as one checked in full.
        var service = CreateService();
        var repo = await CreateRepositoryWithModelsAsync(
            new StyleCheckingSettings { ClassHasDescription = true },
            ("A", "model A \"a\"\n  Real x;\nequation\n  x = 1;\nend A;"));

        var node = _libraryDataService.CombinedGraph.ModelNodes.First(m => m.Id == "A");

        service.StartBackgroundCheckingForRepositories([repo]);
        await service.WaitForCompletionAsync();

        var coverage = node.Definition.Coverage;
        Assert.NotNull(coverage);
        Assert.Equal(CoverageDimension.ClassDescription, coverage!.Measured);
        Assert.True(coverage.HasDescription);
    }

    [Fact]
    public async Task StyleChecking_DoesNotMeasureAClassTwice()
    {
        var service = CreateService();
        var repo = await CreateRepositoryWithModelsAsync(
            new StyleCheckingSettings { ClassHasDescription = true },
            ("A", "model A\n  Real x;\nequation\n  x = 1;\nend A;"));

        service.StartBackgroundCheckingForRepositories([repo]);
        await service.WaitForCompletionAsync();

        var node = _libraryDataService.CombinedGraph.ModelNodes.First(m => m.Id == "A");
        var measured = node.Definition.Coverage;
        Assert.NotNull(measured);

        service.StartBackgroundCheckingForRepositories([repo]);
        await service.WaitForCompletionAsync();

        Assert.Same(measured, node.Definition.Coverage);
    }

    [Fact]
    public async Task WaitForCompletionAsync_ReturnsOnlyAfterTheCompletionHasBeenAnnounced()
    {
        // Whoever awaits the run resumes to look at what the run produced, and the completion event is
        // part of that. Releasing the wait first let the two race, which is the sort of failure that
        // shows up once in twenty runs and reads as flakiness rather than as ordering.
        var service = CreateService();
        var announced = false;
        service.OnProgressChanged += done => { if (done) announced = true; };

        var repo = await CreateRepositoryWithModelsAsync(
            new StyleCheckingSettings { ClassHasDescription = true },
            ("A", "model A Real x; end A;"));

        service.StartBackgroundCheckingForRepositories([repo]);
        await service.WaitForCompletionAsync();

        Assert.True(announced);
    }

    /// <summary>
    /// Two repositories, each with rules of its own, and one of them re-checked. Applying settings to
    /// a repository re-checks that repository alone, so the other one's findings have to survive it —
    /// nothing would put them back.
    /// </summary>
    private async Task<(StyleCheckingService Service, Repository First, Repository Second,
        IReadOnlyList<string> FirstModels, IReadOnlyList<string> SecondModels)> TwoCheckedRepositoriesAsync()
    {
        var service = CreateService();
        service.OnFindingsFound += v => _codeReviewService.AddLogMessages(v);

        var first = new Repository
        {
            Name = "FirstRepo",
            StyleSettings = new StyleCheckingSettings { ClassHasDescription = true }
        };
        var firstLibrary = await _libraryDataService.AddLibraryFromFileAsync(
            "Model1.mo", "model Model1 Real x; end Model1;");
        firstLibrary.RepositoryId = first.Id;

        var second = new Repository
        {
            Name = "SecondRepo",
            StyleSettings = new StyleCheckingSettings { ClassHasDescription = true }
        };
        var secondLibrary = await _libraryDataService.AddLibraryFromFileAsync(
            "Model2.mo", "model Model2 Real y; end Model2;");
        secondLibrary.RepositoryId = second.Id;

        service.StartBackgroundCheckingForRepositories([first, second]);
        await WaitForCompletionAsync(service);

        return (service, first, second, firstLibrary.ModelIds.ToList(), secondLibrary.ModelIds.ToList());
    }

    private int FindingCountFor(IEnumerable<string> modelIds)
    {
        var ids = modelIds.ToHashSet(StringComparer.Ordinal);
        return _codeReviewService.LogMessages.Count(m => ids.Contains(m.ModelName));
    }

    [Fact]
    public async Task StartBackgroundChecking_ForOneRepository_KeepsTheOtherRepositorysFindings()
    {
        var (service, first, _, firstModels, secondModels) = await TwoCheckedRepositoriesAsync();

        var firstCount = FindingCountFor(firstModels);
        var secondCount = FindingCountFor(secondModels);
        Assert.True(firstCount > 0, "The first repository should have findings to re-check");
        Assert.True(secondCount > 0, "The second repository should have findings to preserve");

        service.StartBackgroundChecking(first);
        await WaitForCompletionAsync(service);

        Assert.Equal(secondCount, FindingCountFor(secondModels));
        Assert.Equal(firstCount, FindingCountFor(firstModels));   // re-checked, not duplicated
    }

    [Fact]
    public async Task StartBackgroundCheckingAsync_ForOneRepository_KeepsTheOtherRepositorysFindings()
    {
        var (service, first, _, firstModels, secondModels) = await TwoCheckedRepositoriesAsync();

        var firstCount = FindingCountFor(firstModels);
        var secondCount = FindingCountFor(secondModels);

        await service.StartBackgroundCheckingAsync(first);
        await WaitForCompletionAsync(service);

        Assert.Equal(secondCount, FindingCountFor(secondModels));
        Assert.Equal(firstCount, FindingCountFor(firstModels));
    }

    [Fact]
    public async Task StartBackgroundChecking_WithNoRulesEnabled_StillKeepsTheOtherRepositorysFindings()
    {
        // Turning every rule off for a repository clears its findings and starts nothing. The early
        // return that path takes must not have taken the other repository's findings with it.
        var (service, first, _, firstModels, secondModels) = await TwoCheckedRepositoriesAsync();

        var secondCount = FindingCountFor(secondModels);
        first.StyleSettings = new StyleCheckingSettings();

        service.StartBackgroundChecking(first);
        await WaitForCompletionAsync(service);

        Assert.Equal(0, FindingCountFor(firstModels));
        Assert.Equal(secondCount, FindingCountFor(secondModels));
    }

    private static async Task WaitForCompletionAsync(StyleCheckingService service, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        // Wait for processing to start
        await Task.Delay(100);
        // Then wait for it to finish
        while (service.IsRunning && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }
        // Extra delay for final flush
        await Task.Delay(600);
    }
}
