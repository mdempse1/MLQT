using System.Collections.Concurrent;
using ModelicaGraph;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;
using ModelicaParser.StyleRules;
using ModelicaParser.SpellChecking;
using MLQT.Services.Helpers;
using MLQT.Services.DataTypes;
using MLQT.Services.Checking;
using MLQT.Services.Interfaces;
using static MLQT.Services.LoggingService;

namespace MLQT.Services;

/// <summary>
/// Singleton service that manages style checking of Modelica models.
/// Handles background processing with queue management and batched UI updates.
/// </summary>
public class StyleCheckingService : IStyleCheckingService
{
    private readonly object _pendingFindingsLock = new();
    private readonly List<LogMessage> _pendingFindings = new();
    private readonly object _workerLock = new();
    private List<StyleCheckingWorker> _workers = new();

    private bool _isRunning;

    // Set by a full run over every repository; cleared by the flush loop when it performs the sweep.
    private bool _coverageSweepPending;
    private bool _stopRequested;
    private long _lastProgressTicks = 0;

    // Number of graph-analysis passes currently in flight. The completion signal waits on these as
    // well as on the per-model workers, so the count the UI shows when checking reports "complete"
    // is the final count rather than a partial one that grows a moment later.
    private int _graphAnalysesRunning;

    // Bumped whenever a whole-project run is cancelled, and per repository when only that
    // repository's run is. A graph-analysis pass captures both before it awaits dependency analysis
    // (which can take minutes) and abandons the findings a newer run has taken over — all of them
    // for a global cancel, and for a scoped one only those of the repository that was re-started.
    private int _runGeneration;
    private readonly ConcurrentDictionary<string, int> _repositoryGenerations = new(StringComparer.Ordinal);

    /// <summary>
    /// Cancels any in-flight workers, clears pending findings, and removes
    /// previously delivered style checking messages from CodeReviewService so a
    /// new checking run starts from a clean slate. Must be called at the top of
    /// every public entry point that starts style checking.
    /// </summary>
    private void CancelExistingWorkers()
    {
        CancelRunningWorkers();
        // Remove style checking findings already delivered to CodeReviewService
        // so they don't duplicate when the new run re-produces them
        _codeReviewService.RemoveLogMessagesByPredicate(m => m.Source == LogMessage.StyleCheckingSource);
    }

    /// <summary>
    /// Cancels any running workers and clears unflushed findings, but does NOT
    /// remove already-delivered findings from CodeReviewService. Used by targeted
    /// checks (CheckModelsAsync) where the caller handles removal for specific models.
    /// </summary>
    private void CancelRunningWorkers()
    {
        EndRun();   // whoever was waiting on the cancelled run is not waiting for anything any more
        Interlocked.Increment(ref _runGeneration);
        lock (_workerLock)
        {
            foreach (var worker in _workers)
                worker.CancelProcessing();
            _workers.Clear();
        }
        lock (_pendingFindingsLock)
        {
            _pendingFindings.Clear();
        }
    }

    /// <summary>
    /// Cancels the work in flight for one repository and removes that repository's already-delivered
    /// style findings, leaving every other repository's run and findings alone. Used by the
    /// single-repository entry points.
    ///
    /// <para>A project can hold several repositories, each with rules of its own, and applying
    /// settings to one of them re-checks only that one. Cancelling everything and clearing every
    /// finding — which is what the whole-project cancel does — therefore emptied the Code Review list
    /// for the other repositories and left nothing to put their findings back.</para>
    /// </summary>
    private void CancelWorkFor(Repository repository)
    {
        var modelIds = ModelIdsFor(repository);

        _repositoryGenerations.AddOrUpdate(repository.Id, 1, (_, generation) => generation + 1);

        lock (_workerLock)
        {
            foreach (var worker in _workers.Where(w => w.RepositoryId == repository.Id).ToList())
            {
                worker.CancelProcessing();
                _workers.Remove(worker);
            }
        }

        lock (_pendingFindingsLock)
        {
            // Only this repository's unflushed findings: another repository's worker may still be
            // running, and those findings are the only copy there is.
            _pendingFindings.RemoveAll(m => modelIds.Contains(m.ModelName));
        }

        _codeReviewService.RemoveLogMessagesByPredicate(
            m => m.Source == LogMessage.StyleCheckingSource && modelIds.Contains(m.ModelName));

        // Nothing is left of the run that was cancelled, and the caller may yet decide there is no
        // work to start — release whoever was waiting on it rather than leaving them waiting on a run
        // that has ended.
        bool anyWorkersLeft;
        lock (_workerLock)
            anyWorkersLeft = _workers.Count > 0;
        if (!anyWorkersLeft && Volatile.Read(ref _graphAnalysesRunning) == 0)
            EndRun();
    }

    /// <summary>The generation of the run currently owning a repository's findings.</summary>
    private int GenerationFor(string repositoryId) => _repositoryGenerations.GetValueOrDefault(repositoryId);

    /// <summary>
    /// Code the user has no say over is loaded so references resolve, and reported on never: findings
    /// against a vendor's library are findings nobody can act on, which is what
    /// <c>settings-reference.md</c> promises in as many words.
    ///
    /// <para>Here rather than at one entry point because only one of the four had it. Adding a
    /// repository with <b>Reference only</b> ticked went straight into
    /// <see cref="StartBackgroundChecking"/>, which had no guard at all, and stayed quiet only while
    /// the vendor's own <c>.mlqt/settings.json</c> enabled nothing — which is not a property of the
    /// flag. The whole-graph analyses had no guard on any path; see
    /// <see cref="StartGraphAnalyses"/>. Nor did the incremental <see cref="CheckModelsAsync"/>,
    /// which a reload reaches from another repository's change (B404).</para>
    /// </summary>
    private static bool SkipBecauseReferenceOnly(Repository repository)
    {
        if (!repository.IsReferenceOnly)
            return false;

        LogProcessStart("StyleCheckingService", $"Skipping {repository.Name} — reference only");
        return true;
    }

    /// <inheritdoc/>
    public event Action<bool>? OnProgressChanged;

    /// <inheritdoc/>
    public event Action<List<LogMessage>>? OnFindingsFound;

    /// <inheritdoc/>
    public bool IsRunning => _isRunning;

    // Completed when the run started by the last Start* call has finished — every worker done, every
    // graph analysis done, every finding flushed. IsRunning cannot be polled instead: it is set by
    // the flush loop, which starts on a thread-pool thread, so a caller that checks it immediately
    // after queuing work can see false before the loop has begun and conclude the run is over.
    private TaskCompletionSource<bool>? _completion;
    private readonly object _completionLock = new();

    /// <inheritdoc/>
    public Task WaitForCompletionAsync()
    {
        lock (_completionLock)
            return _completion?.Task ?? Task.CompletedTask;
    }

    /// <summary>
    /// Arms the completion signal, immediately before the flush loop that will release it is started.
    ///
    /// <para>If a loop is already running it absorbs this run's workers too — they go in the same list
    /// — and releases this signal when it drains, which is the right moment either way. Two runs
    /// starting within a few milliseconds of each other can still let a waiter return a moment early,
    /// no worse than not waiting at all, which is what callers did before this existed.</para>
    /// </summary>
    private void BeginRun()
    {
        lock (_completionLock)
        {
            if (_completion is null || _completion.Task.IsCompleted)
                _completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Releases anything waiting on the run, whether it finished or was cancelled.</summary>
    private void EndRun()
    {
        lock (_completionLock)
            _completion?.TrySetResult(true);
    }

    private readonly ILibraryDataService _libraryDataService;
    private readonly IRepositoryService _repositoryService;
    private readonly ICustomDictionaryService _customDictionaryService;
    private readonly IDictionaryManagerService _dictionaryManagerService;
    private readonly ICodeReviewService _codeReviewService;
    // One spell checker per repository, because the accepted words now live with the repository.
    // A single shared checker would hand one repository's words to another — which is the sort of
    // cross-contamination the move to per-repository lists exists to prevent.
    private readonly Dictionary<string, (SpellChecker Checker, List<string>? Languages)> _spellCheckers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _spellCheckerLock = new();


    public StyleCheckingService(
        ILibraryDataService libraryDataService,
        IRepositoryService repositoryService,
        ICustomDictionaryService customDictionaryService,
        IDictionaryManagerService dictionaryManagerService,
        ICodeReviewService codeReviewService)
    {
        _libraryDataService = libraryDataService;
        _repositoryService = repositoryService;
        _customDictionaryService = customDictionaryService;
        _dictionaryManagerService = dictionaryManagerService;
        _codeReviewService = codeReviewService;

        // Rebuild on the next request rather than eagerly: a word added mid-session should apply to
        // the repository it was added for, and to no other.
        _customDictionaryService.OnDictionaryChanged += repositoryRoot =>
        {
            lock (_spellCheckerLock)
                _spellCheckers.Remove(repositoryRoot);
        };
        _dictionaryManagerService.OnDictionariesChanged += () =>
        {
            lock (_spellCheckerLock)
                _spellCheckers.Clear();
        };

        // A checker holds its own copy of the language dictionaries, about 20 MB, and was kept for
        // every repository the session had ever checked: one removed, or left behind by a project
        // switch, held its copy until the application closed.
        _repositoryService.OnRepositoriesChanged += DropSpellCheckersOfRepositoriesGone;
    }

    /// <summary>
    /// Forgets the checker of every root that is no longer a repository's, bar the one kept for a
    /// class in no repository. A check still running with one keeps it until it finishes; the next
    /// request for a root that comes back builds it again.
    /// </summary>
    private void DropSpellCheckersOfRepositoriesGone()
    {
        var roots = _repositoryService.Repositories
            .Select(r => r.LocalPath)
            .Where(path => !string.IsNullOrEmpty(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_spellCheckerLock)
        {
            foreach (var root in _spellCheckers.Keys.Where(key => key.Length > 0 && !roots.Contains(key)).ToList())
                _spellCheckers.Remove(root);
        }
    }

    /// <inheritdoc/>
    public int QueuedCount
    {
        get
        {
            int result = 0;
            foreach(var worker in _workers)
            {
                result += worker.QueuedCount;
            }
            return result;
        }
    }

    /// <inheritdoc/>
    public event Action<string>? OnSpellCheckWarning;

    /// <inheritdoc/>
    public SpellChecker EnsureSpellChecker(string? repositoryRoot, IEnumerable<string>? languages = null)
    {
        var wanted = languages?.ToList();

        // No repository means no accepted words — not no checker. The language dictionaries are
        // installed per machine and belong to nobody, so a class outside a repository can still be
        // offered corrections; only recording a word needs somewhere to record it. Keyed by the empty
        // string, which is not a path any repository has.
        repositoryRoot ??= string.Empty;

        // Ask for the words before looking in the cache. That re-reads the repository's list if it has
        // changed on disk since it was last read, and a change drops any checker built from the old
        // list — which is what lets an updated list take effect without restarting the app.
        var words = _customDictionaryService.WordsFor(repositoryRoot);

        lock (_spellCheckerLock)
        {
            if (_spellCheckers.TryGetValue(repositoryRoot, out var existing)
                && (wanted is null || LanguagesMatch(wanted, existing.Languages)))
            {
                return existing.Checker;
            }
        }

        // Built outside the lock: loading the language dictionaries from disk is slow.
        Info("StyleCheckingService",
            $"Building spell checker for {repositoryRoot} with {words.Count} accepted word(s) from " +
            _customDictionaryService.PathFor(repositoryRoot));

        // Raised here, where a checker is genuinely built, so it is said once per repository rather
        // than on every cache hit. The dictionaries are installed per machine while the languages are
        // committed, so this is a real and silent way for one person's results to differ from
        // another's — and the CLI has warned about it all along.
        if (DictionaryAvailability.WarningFor(wanted, _dictionaryManagerService) is { } warning)
        {
            Warn("StyleCheckingService", warning);
            OnSpellCheckWarning?.Invoke(warning);
        }

        var checker = CreateSpellChecker(wanted, words);

        lock (_spellCheckerLock)
        {
            _spellCheckers[repositoryRoot] = (checker, wanted);
            return checker;
        }
    }

    /// <summary>
    /// Creates a SpellChecker through the same factory the CLI and MCP use.
    ///
    /// <para>This used to be a second implementation of the same construction, and the two had drifted:
    /// an empty language list meant "no dictionaries at all" here — every word misspelled, no
    /// suggestions — while the factory read it as the setting documents it, "all bundled
    /// dictionaries". Deselecting every language in the settings therefore produced a different answer
    /// in the app from the one CI gave for the same library.</para>
    /// </summary>
    private SpellChecker CreateSpellChecker(List<string>? languages, IEnumerable<string>? customWords) =>
        SpellCheckerFactory.Build(
            languages, customWords?.ToList() ?? [], _dictionaryManagerService);

    private static bool LanguagesMatch(List<string>? a, List<string>? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;
        if (a.Count != b.Count) return false;
        return a.SequenceEqual(b, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public Task<List<LogMessage>> CheckModelAsync(ModelDefinition model, StyleCheckingSettings settings)
    {
        return Task.FromResult(StyleChecking.RunStyleChecking(model, settings));
    }

    /// <inheritdoc/>
    public async Task StartBackgroundCheckingAsync(Repository repository)
    {
        CancelWorkFor(repository);
        _stopRequested = false;

        if (SkipBecauseReferenceOnly(repository))
        {
            SignalCompleteIfNoWorkers();
            return;
        }

        // A repository is loaded with settings of its own; this is only for one that somehow arrived
        // without any, and the answer is the same defaults a new repository gets.
        repository.StyleSettings ??= new StyleCheckingSettings();

        // Skip entirely if no style rules are enabled — avoids queuing and parsing all models
        if (!repository.StyleSettings.HasAnyStyleRuleEnabled)
        {
            LogProcessStart("StyleCheckingService", $"Skipping style checking for {repository.Name} — no rules enabled");
            SignalCompleteIfNoWorkers();
            return;
        }

        //Reset StyleRulesChecked flag so models get re-checked with current settings
        ResetStyleRulesChecked(repository);
        EnsureTrimmedForChecking(ModelIdsFor(repository));

        //Create worker for this repository
        int queuedModels = 0;
        var spellChecker = GetSpellCheckerIfNeeded(repository);
        var worker = new StyleCheckingWorker(_libraryDataService.CombinedGraph, repository.StyleSettings,
            repository.Name, spellChecker, repository.Id);
        worker.OnFindingFound += FindingsFound;
        worker.OnProgressChanged += ProgressChanged;
        worker.OnWorkCompleted += WorkerCompletedChecks;
        lock (_workerLock) {
            _workers.Add(worker);
        }
        foreach (var library in _libraryDataService.Libraries)
        {
            if (library.RepositoryId == repository.Id)
            {
                foreach(var model in library.ModelIds)
                {
                    worker.AddToQueue(model);
                    queuedModels++;
                }
            }
        }
        //Ensure the worker is processing the queue and that the UI update task is running
        worker.StartProcessing();
        _ = StartGraphAnalyses([repository], removeStaleFirst: false);
        BeginRun();
        _ = ProcessQueueAsync();

        LogProcessStart("StyleCheckingService", $"Background style checking ({repository.Name} models)");
        OnProgressChanged?.Invoke(false);
    }

    /// <inheritdoc/>
    public void StartBackgroundChecking(Repository repository)
    {
        CancelWorkFor(repository);
        _stopRequested = false;

        if (SkipBecauseReferenceOnly(repository))
        {
            SignalCompleteIfNoWorkers();
            return;
        }

        repository.StyleSettings ??= new StyleCheckingSettings();

        // Skip entirely if no style rules are enabled — avoids queuing and parsing all models
        if (!repository.StyleSettings.HasAnyStyleRuleEnabled)
        {
            LogProcessStart("StyleCheckingService", $"Skipping style checking for {repository.Name} — no rules enabled");
            SignalCompleteIfNoWorkers();
            return;
        }

        //Reset StyleRulesChecked flag so models get re-checked with current settings
        ResetStyleRulesChecked(repository);
        EnsureTrimmedForChecking(ModelIdsFor(repository));

        //Create worker for this repository
        int queuedModels = 0;
        var spellChecker = GetSpellCheckerIfNeeded(repository);
        var worker = new StyleCheckingWorker(_libraryDataService.CombinedGraph, repository.StyleSettings,
            repository.Name, spellChecker, repository.Id);
        worker.OnFindingFound += FindingsFound;
        worker.OnProgressChanged += ProgressChanged;
        worker.OnWorkCompleted += WorkerCompletedChecks;
        lock (_workerLock) {
            _workers.Add(worker);
        }
        foreach (var library in _libraryDataService.Libraries)
        {
            if (library.RepositoryId == repository.Id)
            {
                foreach(var model in library.ModelIds)
                {
                    worker.AddToQueue(model);
                    queuedModels++;
                }
            }
        }
        //Ensure the worker is processing the queue and that the UI update task is running
        worker.StartProcessing();
        _ = StartGraphAnalyses([repository], removeStaleFirst: false);
        BeginRun();
        _ = Task.Run(()=>ProcessQueueAsync());

        LogProcessStart("StyleCheckingService", $"Background style checking ({repository.Name} models)");
        OnProgressChanged?.Invoke(false);
    }

    /// <inheritdoc/>
    public void StartBackgroundCheckingForRepositories(IReadOnlyList<Repository> repositories)
    {
        CancelExistingWorkers();
        _stopRequested = false;

        bool anyWorkerStarted = false;

        foreach (var repository in repositories)
        {
            if (SkipBecauseReferenceOnly(repository))
                continue;

            repository.StyleSettings ??= new StyleCheckingSettings();

            if (!repository.StyleSettings.HasAnyStyleRuleEnabled)
            {
                LogProcessStart("StyleCheckingService", $"Skipping style checking for {repository.Name} — no rules enabled");
                continue;
            }

            ResetStyleRulesChecked(repository);
            EnsureTrimmedForChecking(ModelIdsFor(repository));

            var spellChecker = GetSpellCheckerIfNeeded(repository);
            var worker = new StyleCheckingWorker(_libraryDataService.CombinedGraph, repository.StyleSettings,
                repository.Name, spellChecker, repository.Id);
            worker.OnFindingFound += FindingsFound;
            worker.OnProgressChanged += ProgressChanged;
            worker.OnWorkCompleted += WorkerCompletedChecks;
            lock (_workerLock)
            {
                _workers.Add(worker);
            }

            foreach (var library in _libraryDataService.Libraries)
            {
                if (library.RepositoryId == repository.Id)
                {
                    foreach (var model in library.ModelIds)
                    {
                        worker.AddToQueue(model);
                    }
                }
            }

            worker.StartProcessing();
            LogProcessStart("StyleCheckingService", $"Background style checking ({repository.Name} models)");
            anyWorkerStarted = true;
        }

        // Coverage for everything the workers will not reach: a repository with no rules enabled has
        // no worker at all, and a library loaded for reference belongs to no repository. Those classes
        // are still on the Metrics tab, and measuring them there means the user waits for it — the
        // point of measuring during checking is that this step already runs for minutes.
        //
        // Queued rather than started. Run alongside the workers it would measure the classes they are
        // about to measure anyway — parsing every one of them a second time, on threads the workers
        // want — which turned ten seconds of work into a minute of wall clock. It runs when they have
        // finished, over whatever is left.
        _coverageSweepPending = true;

        if (anyWorkerStarted)
        {
            OnProgressChanged?.Invoke(false);
            // Whole-graph analyses run alongside the per-model workers and deliver through the same
            // finding buffer. Registered before the flush loop starts so completion waits for them.
            _ = StartGraphAnalyses(repositories, removeStaleFirst: false);
            BeginRun();
            _ = Task.Run(() => ProcessQueueAsync());
        }
        else
        {
            // No worker to wait for, but the sweep still has to happen: nothing has rules, and those
            // classes are on the Metrics tab all the same.
            BeginRun();
            _ = Task.Run(ProcessQueueAsync);
        }
    }

    /// <summary>
    /// Measures the coverage of every class no check has reached, as part of this run so the progress
    /// dialog covers it. Returns null when there is nothing to do — every class already measured, which
    /// is the state after a run that checked them all.
    ///
    /// <para>It reads the same facts the checked classes carry, so what the Metrics tab shows does not
    /// depend on which classes happened to have rules enabled.</para>
    /// </summary>
    private void RunCoverageSweep()
    {
        // Taken after the workers have finished, so it is the classes no check reached and not the
        // whole library: everything a worker checked measured itself while it had the parse tree.
        // Reference-only repositories are excluded here as they are from checking: their coverage is
        // a vendor's achievement or debt, and measuring tens of thousands of their classes is the
        // largest thing this sweep could be asked to do for no one's benefit.
        var referenceOnly = ReferenceOnlyScope.ModelIds(_libraryDataService, _repositoryService);

        // What each class is measured for is its repository's business: the dimensions it tracks are
        // the ones the Metrics tab will show for it, and every other one is a tree walk for a row
        // nobody asked for. A class belonging to no repository is checked by no rules at all, so it
        // is not measured either — the same reason its findings never appear.
        var masks = new Dictionary<string, CoverageDimension>(StringComparer.Ordinal);
        foreach (var repository in _repositoryService.Repositories)
        {
            if (repository.IsReferenceOnly || repository.StyleSettings is not { } settings)
                continue;
            var tracked = CoverageDimensions.TrackedFor(settings);
            if (tracked == CoverageDimension.None)
                continue;
            // CoverageDimensions.ForClass, not a local copy of what it does: the per-class narrowing
            // has to match the one the Metrics report applies, and when it was written out here as
            // well the two drifted the moment either changed.
            foreach (var id in ModelIdsFor(repository))
                masks[id] = CoverageDimensions.ForClass(tracked, settings, id);
        }

        var pending = _libraryDataService.GetAllModels()
            .Where(m => !m.IsExternalStub && !m.IsParseFailurePlaceholder && !referenceOnly.Contains(m.Id))
            .Select(m => (Model: m, Mask: masks.GetValueOrDefault(m.Id)))
            .Where(x => x.Mask != CoverageDimension.None
                        && (x.Model.Definition.Coverage is not { } facts
                            || (x.Mask & ~facts.Measured) != CoverageDimension.None))
            .ToList();

        if (pending.Count == 0)
            return;

        try
        {
            var measurer = new CoverageMeasurer(_libraryDataService.CombinedGraph);
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
            };

            LogProcessStart("StyleCheckingService", $"Measuring coverage for {pending.Count} class(es)");
            Parallel.ForEach(pending, options, entry =>
            {
                if (_stopRequested)
                    return;
                measurer.Measure(entry.Model, entry.Mask);
            });
            LogProcessEnd("StyleCheckingService", $"Measuring coverage for {pending.Count} class(es)");
        }
        catch (Exception ex)
        {
            // Coverage is a report, not a gate: a failure here must not fail the check it rode in on.
            Error("StyleCheckingService", "Coverage measurement failed", ex);
        }
    }

    // The rule ids owned by the whole-graph analyzers. Used to clear stale graph findings before an
    // incremental re-run (they can attach to any model in the repo, not just the ones edited).
    private static readonly HashSet<string> GraphRuleIds =
        GraphAnalysisRunner.BuiltIn.SelectMany(a => a.RuleIds).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Runs the whole-graph analyses (package.order, uses hygiene, unused classes/members, shadowing)
    /// per repository and buffers their findings for delivery. Dependency-requiring analyzers only
    /// produce findings once dependency analysis has populated the graph edges (detected here);
    /// package.order needs none. When <paramref name="removeStaleFirst"/> is set (incremental re-check),
    /// prior graph findings for each repository are cleared before fresh ones are emitted, because a
    /// graph finding can sit on a model the edit did not touch (e.g. a package.order finding on the
    /// package node) and so would not be removed by the caller's per-model cleanup.
    /// </summary>
    /// <inheritdoc/>
    public Task RunGraphAnalysesForRepositoriesAsync(IReadOnlyList<Repository> repositories)
        => StartGraphAnalyses(repositories, removeStaleFirst: true);

    /// <summary>
    /// Brings the packages about to be checked into the trimmed representation every checking surface
    /// uses (the CLI does this in <c>CheckPipeline</c>, MCP in <c>StyleTools</c>).
    ///
    /// Startup trims once, but a file reload — the Refresh button, a VCS operation, a revert, saving
    /// an edit — replaces the node with the full source read back from disk. Without re-trimming here,
    /// those paths checked a different representation from startup and the CLI and reported a
    /// different number of findings. Already-trimmed packages are skipped, so this is cheap to repeat.
    /// </summary>
    private void EnsureTrimmedForChecking(IReadOnlySet<string>? modelIds = null)
    {
        try
        {
            PackageCodeTrimmer.TrimStandaloneChildren(_libraryDataService.CombinedGraph, modelIds);
        }
        catch (Exception ex)
        {
            // Trimming is a representation tidy-up; failing it must not stop the check running.
            Error("StyleCheckingService", "Trimming package source before checking failed", ex);
        }
    }

    /// <summary>
    /// Starts a graph-analysis pass in the background and registers it with the completion signal.
    /// Every entry point that starts checking goes through here, so a single-repository check
    /// (Apply in repository settings, adding a repository) produces the same rules as a
    /// whole-project check — previously only the multi-repository path ran the graph analyzers,
    /// which is why the two reported different totals for the same library and settings.
    /// </summary>
    /// <returns>The running pass, so a caller that must not proceed without its findings can await
    /// it. Background callers ignore it.</returns>
    private Task StartGraphAnalyses(IReadOnlyList<Repository> repositories, bool removeStaleFirst)
    {
        // The one place the whole-graph analyses are started, and therefore the one place to say that
        // a reference-only repository is not analysed either. Every caller used to hand the list
        // through unfiltered — including the one entry point that carefully skipped reference-only
        // repositories for the per-model workers — so "it is not style-checked" held for the rules
        // that run per class and not for the six that run over the graph.
        var checkable = repositories.Where(r => !r.IsReferenceOnly).ToList();
        if (checkable.Count == 0)
            return Task.CompletedTask;

        Interlocked.Increment(ref _graphAnalysesRunning);
        return Task.Run(async () =>
        {
            try
            {
                await RunGraphAnalysesAsync(checkable, removeStaleFirst);
            }
            finally
            {
                Interlocked.Decrement(ref _graphAnalysesRunning);
            }
        });
    }

    /// <summary>
    /// Ensures the dependency edges the graph analyzers need are present, then runs the analyses.
    ///
    /// The ordering is the point. <c>UnusedClassAnalyzer</c> and <c>UsesHygieneAnalyzer</c> are
    /// skipped outright when the edges are missing, so running this concurrently with dependency
    /// analysis — as the startup path used to — made the finding count depend on which task won a
    /// race. Awaiting <see cref="ILibraryDataService.EnsureDependenciesAnalyzedAsync"/> both fixes
    /// the ordering and covers the paths that never ran dependency analysis at all.
    /// </summary>
    private async Task RunGraphAnalysesAsync(IReadOnlyList<Repository> repositories, bool removeStaleFirst)
    {
        var generation = Volatile.Read(ref _runGeneration);
        var repositoryGenerations = repositories.Select(r => (r.Id, Generation: GenerationFor(r.Id))).ToList();

        if (repositories.Any(r => r.StyleSettings is not null
                && GraphAnalysisRunner.RequiresDependencyAnalysis(r.StyleSettings)))
        {
            try
            {
                await _libraryDataService.EnsureDependenciesAnalyzedAsync(
                    msg => LogProcessStart("StyleCheckingService", msg));
            }
            catch (Exception ex)
            {
                // Fall through and run the analyzers that don't need edges rather than losing them all.
                Error("StyleCheckingService", "Dependency analysis for graph analyses failed", ex);
            }
        }

        // A newer run superseded this one while we waited — its own pass will deliver the findings.
        if (Volatile.Read(ref _runGeneration) != generation)
            return;

        // The same, one repository at a time: applying settings to one repository re-starts it alone,
        // and this pass must stop speaking for it without dropping the repositories it still covers.
        var current = repositories
            .Where((_, i) => GenerationFor(repositoryGenerations[i].Id) == repositoryGenerations[i].Generation)
            .ToList();
        if (current.Count == 0)
            return;

        RunGraphAnalyses(current, removeStaleFirst);
    }

    private void RunGraphAnalyses(IReadOnlyList<Repository> repositories, bool removeStaleFirst = false)
    {
        var graph = _libraryDataService.CombinedGraph;
        var emitted = false;

        // Per repository, not around the loop. A failure here used to be caught several frames up,
        // logged, and returned from - which lost every graph finding for every repository in the
        // project, with nothing on the Issues list to say a whole class of rules had not run. The
        // analyzers themselves now report their own failures (GraphAnalysisRunner), so what is left
        // to catch is this repository's model list or its settings; that costs this repository and
        // says so.
        foreach (var repository in repositories)
        {
            try
            {
                emitted |= RunGraphAnalysesFor(repository, graph, removeStaleFirst);
            }
            catch (Exception ex)
            {
                Error("StyleCheckingService", $"Graph analyses for {repository.Name} failed", ex);
                _codeReviewService.AddLogMessages([
                    CheckFailure.Message(
                        repository.Name, ex,
                        what: $"The whole-library analyses for {repository.Name}",
                        discriminator: repository.Id)
                ]);
                emitted = true;
            }
        }

        if (emitted)
            FlushPendingFindings();
    }

    /// <summary>Runs the graph analyses for one repository. True if it emitted anything.</summary>
    private bool RunGraphAnalysesFor(Repository repository, DirectedGraph graph, bool removeStaleFirst)
    {
        var settings = repository.StyleSettings;
        if (settings is null)
            return false;
        // Nothing to do unless a graph rule is enabled for this repository.
        if (!GraphAnalysisRunner.BuiltIn.Any(a => a.RuleIds.Any(settings.IsRuleEnabled)))
            return false;

        var models = _libraryDataService.Libraries
            .Where(l => l.RepositoryId == repository.Id)
            .SelectMany(l => l.ModelIds)
            .Select(id => graph.GetNode<ModelNode>(id))
            .Where(m => m is not null && !m.IsParseFailurePlaceholder)
            .Cast<ModelNode>()
            .ToList();
        if (models.Count == 0)
            return false;

        if (removeStaleFirst)
        {
            var repoModelIds = models.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            _codeReviewService.RemoveLogMessagesByPredicate(m =>
                m.RuleId is not null && GraphRuleIds.Contains(m.RuleId) && repoModelIds.Contains(m.ModelName));
        }

        // Whether the edges exist is answered by the graph itself (DirectedGraph.DependenciesAnalyzed),
        // not inferred from whether some model happens to have edges — that inference read true for a
        // partly-built graph and changed the finding count between runs.
        var context = new GraphAnalysisContext(graph, settings, models);
        var findings = GraphAnalysisRunner.Run(context);
        if (findings.Count == 0)
            return false;

        FindingsFound(this, findings.Select(f => f.ToLogMessage()).ToList());
        return true;
    }

    /// <summary>
    /// Returns the spell checker if spell checking is enabled in the given settings,
    /// ensuring it is created if needed with the correct language dictionaries.
    /// Public so the deferred combined dependency+style pass can build the same spell-checking
    /// context the background workers use, keeping finding counts consistent between the two paths.
    /// </summary>
    public SpellChecker? GetSpellCheckerIfNeeded(Repository repository)
    {
        var settings = repository.StyleSettings;
        if (settings is null || !(settings.SpellCheckDescription || settings.SpellCheckDocumentation))
            return null;

        // Keyed on the working copy, which is where .mlqt/dictionary.txt lives.
        return EnsureSpellChecker(repository.LocalPath, settings.SpellCheckLanguages);
    }

    /// <summary>The ids of every model in the repository's libraries.</summary>
    private IReadOnlySet<string> ModelIdsFor(Repository repository) =>
        _libraryDataService.Libraries
            .Where(l => l.RepositoryId == repository.Id)
            .SelectMany(l => l.ModelIds)
            .ToHashSet(StringComparer.Ordinal);

    private void ResetStyleRulesChecked(Repository repository)
    {
        foreach (var library in _libraryDataService.Libraries)
        {
            if (library.RepositoryId == repository.Id)
            {
                foreach (var modelId in library.ModelIds)
                {
                    var node = _libraryDataService.CombinedGraph.GetNode<ModelNode>(modelId);
                    if (node != null)
                        node.Definition.StyleRulesChecked = false;
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task CheckModelsAsync(IEnumerable<string> modelIds, DirectedGraph graph)
    {
        // Cancel running workers but preserve already-delivered findings.
        // The caller is responsible for removing old findings for the targeted
        // models via CodeReviewService.RemoveLogMessagesForModels before calling.
        CancelRunningWorkers();
        _stopRequested = false;

        // Distinct: the same class queued twice is checked twice, because the workers run in
        // parallel and both entries can pass the already-checked guard before either sets it. The
        // result is a class's findings reported twice over.
        //
        // Only the user's own classes: one of a reference library or a read-only one arrives here
        // whenever a reload reaches it, and with no repository it was queued with no rules on - which
        // still parsed it and could still report its parse errors. Checking needs the source of a
        // library the user works on (ReferenceOnlyScope.IsUsersClass).
        var isUsers = ReferenceOnlyScope.IsUsersClass(_libraryDataService, _repositoryService);
        var modelIdList = modelIds.Distinct(StringComparer.Ordinal).Where(isUsers).ToList();
        if (modelIdList.Count == 0)
            return;

        EnsureTrimmedForChecking(modelIdList.ToHashSet(StringComparer.Ordinal));

        // Reset the StyleRulesChecked flag for these models so they get re-checked
        foreach (var modelId in modelIdList)
        {
            var node = graph.GetNode<ModelNode>(modelId);
            if (node != null)
            {
                node.Definition.StyleRulesChecked = false;
            }
        }

        // Group models by repository so each gets the correct style settings
        var modelsByRepo = new Dictionary<string, List<string>>();
        foreach (var modelId in modelIdList)
        {
            var library = _libraryDataService.GetOwningLibrary(modelId);
            var repoId = library?.RepositoryId ?? "";
            if (!modelsByRepo.TryGetValue(repoId, out var list))
            {
                list = [];
                modelsByRepo[repoId] = list;
            }
            list.Add(modelId);
        }

        // Create a worker for each repository's affected models
        foreach (var kvp in modelsByRepo)
        {
            var repoId = kvp.Key;
            var repoModelIds = kvp.Value;

            // Get the style settings for this repository
            StyleCheckingSettings settings;
            var repo = _repositoryService.Repositories.FirstOrDefault(r => r.Id == repoId);

            // A reference-only repository's classes arrive here whenever a reload reaches them from
            // somebody else's change — a library checked out inside another repository's tree, whose
            // monitor and VCS pipeline are the other repository's (B330). The full run and the graph
            // analyses below skip such a repository; this entry point did not, and ran the vendor's
            // own per-class rules over them (B404).
            if (repo is not null && SkipBecauseReferenceOnly(repo))
                continue;

            if (repo?.StyleSettings != null)
            {
                settings = repo.StyleSettings;
            }
            else
            {
                // Classes outside every repository — a library loaded only for reference. Nothing has
                // set rules for them, so nothing is checked. NothingEnabled, not a fresh object: a
                // fresh object means "the defaults", which meant SingleFilePackage on from B241 until
                // every rule went off by default (2026-10-29), and would again if a rule ever
                // defaulted on.
                settings = StyleCheckingSettings.NothingEnabled();
            }

            var workerName = repo?.Name ?? "unknown";

            // No repository means no word list to apply — the classes are not in one, so there is
            // nowhere their accepted spellings could have been stored.
            var spellChecker = repo is not null ? GetSpellCheckerIfNeeded(repo) : null;
            var worker = new StyleCheckingWorker(graph, settings, workerName, spellChecker, repoId);
            worker.OnFindingFound += FindingsFound;
            worker.OnProgressChanged += ProgressChanged;
            worker.OnWorkCompleted += WorkerCompletedChecks;
            lock (_workerLock)
            {
                _workers.Add(worker);
            }

            foreach (var modelId in repoModelIds)
            {
                worker.AddToQueue(modelId);
            }

            worker.StartProcessing();
        }

        // Whole-graph analyses are repository-wide, not per-model, so re-run them for every repository
        // touched by this incremental check — otherwise their findings (package.order, uses hygiene,
        // unused, shadowing) would reflect the pre-edit graph until the next full load. Stale graph
        // findings are cleared per repo inside the run. Fire-and-forget, alongside the per-model workers.
        var affectedRepos = modelsByRepo.Keys
            .Select(id => _repositoryService.Repositories.FirstOrDefault(r => r.Id == id))
            .Where(r => r is not null)
            .Cast<Repository>()
            .ToList();
        if (affectedRepos.Count > 0)
            _ = StartGraphAnalyses(affectedRepos, removeStaleFirst: true);

        LogProcessStart("StyleCheckingService", $"Style checking {modelIdList.Count} model(s)");
        OnProgressChanged?.Invoke(false);

        // Start the flush loop (fire-and-forget). Must NOT be awaited because
        // FlushPendingFindings fires OnFindingsFound which calls InvokeAsync
        // to marshal to the render thread — awaiting would deadlock if the caller
        // is already on the render thread.
        BeginRun();
        _ = Task.Run(ProcessQueueAsync);
    }

    private async Task ProcessQueueAsync()
    {
        if (_isRunning)
            return;
        _isRunning = true;

        try
        {
            // Keep flushing while there are active workers, in-flight graph analyses, or pending
            // findings. Graph analyses are included so completion is not signalled before their
            // findings land — otherwise the total the UI shows on completion grows afterwards.
            while (!_stopRequested)
            {
                bool hasWorkers;
                lock (_workerLock)
                {
                    hasWorkers = _workers.Count > 0;
                }

                if (!hasWorkers && Volatile.Read(ref _graphAnalysesRunning) == 0)
                    break;

                await Task.Delay(500); // Batch updates every 500ms
                FlushPendingFindings();
            }
            // Final flush when done
            FlushPendingFindings();

            // The parse errors, read now that the check has parsed. A class nothing had parsed
            // records its errors when the check first does, and the caller read them before starting
            // it - so they reached the list only if something unrelated read again (B390). Every
            // class, not only this run's: they are derived from the graph, and reading them for all
            // costs one pass over it, once per run.
            try
            {
                ParserErrorReporter.Refresh(_codeReviewService, _libraryDataService.GetAllModels().ToList(),
                    ReferenceOnlyScope.IsUsersClass(_libraryDataService, _repositoryService));
            }
            catch (Exception ex)
            {
                // A library replaced mid-read, say. The errors read before the run are still listed.
                Error("StyleCheckingService", "Reading parse errors after the check failed", ex);
            }

            // The workers have finished, so what is left unmeasured is what no check reached. Inside
            // the run, so the progress dialog covers it and completion still means everything is done.
            if (Interlocked.Exchange(ref _coverageSweepPending, false))
                RunCoverageSweep();
        }
        finally
        {
            _isRunning = false;
            LogProcessEnd("StyleCheckingService", "All background style checking completed");

            // Observers first, waiters last. Releasing the wait before announcing completion let a
            // caller that awaited the run resume and look at state the run had not finished telling
            // anyone about — including the completion it was waiting for.
            OnProgressChanged?.Invoke(true);
            EndRun();
        }
    }

    private void FindingsFound(object? sender, List<LogMessage> findings)
    {
        if (findings.Count > 0)
        {
            lock (_pendingFindingsLock)
            {
                _pendingFindings.AddRange(findings);
            }
        }
    }

    private void ProgressChanged()
    {
        // Throttle progress updates to at most once per second to reduce UI overhead
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastProgressTicks);
        if (now - last >= 1000)
        {
            Interlocked.Exchange(ref _lastProgressTicks, now);
            OnProgressChanged?.Invoke(false);
        }
    }

    /// <summary>
    /// Fires OnProgressChanged(allComplete: true) if there are no active workers.
    /// Called when a repository is skipped to ensure the UI knows processing is done.
    /// </summary>
    private void SignalCompleteIfNoWorkers()
    {
        bool hasWorkers;
        lock (_workerLock)
        {
            hasWorkers = _workers.Count > 0;
        }
        if (!hasWorkers)
        {
            OnProgressChanged?.Invoke(true);
        }
    }

    private void WorkerCompletedChecks(object? sender, string repositoryName)
    {
        if (sender != null) {
            var worker = (StyleCheckingWorker)sender;
            lock (_workerLock) {
                _workers.Remove(worker);
            }
            // Flush any remaining findings from this worker
            FlushPendingFindings();
            LogProcessEnd("StyleCheckingService", $"Background style checking completed for ({repositoryName})");
        }
    }

    private void FlushPendingFindings()
    {
        List<LogMessage> findingsToProcess;

        lock (_pendingFindingsLock)
        {
            if (_pendingFindings.Count == 0)
                return;

            findingsToProcess = new List<LogMessage>(_pendingFindings);
            _pendingFindings.Clear();
        }

        OnFindingsFound?.Invoke(findingsToProcess);
    }
}
