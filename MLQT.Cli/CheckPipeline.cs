using ModelicaGraph;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;
using MLQT.Services;
using MLQT.Services.Checking;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;

namespace MLQT.Cli;

/// <summary>Outcome of loading + checking a library: sorted findings and the model→file map.</summary>
internal sealed record LoadResult(
    int ExitCode,
    IReadOnlyList<Finding> Findings,
    IReadOnlyDictionary<string, string> ModelToFile,
    IReadOnlyDictionary<string, ClassLocation> Locations,
    int ModelsChecked,
    DirectedGraph? Graph = null,
    IReadOnlyList<ModelNode>? Models = null,
    StyleCheckingSettings? Settings = null,
    IReadOnlyList<string>? DependencyLibraries = null,
    CheckTimings? Timings = null,
    IReadOnlyList<string>? DependenciesLoadedFromSource = null)
{
    public bool Ok => ExitCode == ExitCodes.Ok;
    public static LoadResult Failed(int code) =>
        new(code, [], new Dictionary<string, string>(), new Dictionary<string, ClassLocation>(), 0);
}

/// <summary>
/// Which models a run should apply the rules to, or why it cannot be decided.
/// </summary>
/// <param name="Only">The models to check, or null for every model loaded.</param>
/// <param name="Error">Set when the selection failed, which stops the run rather than checking the
/// wrong set — a diff that cannot be taken must not read as "nothing changed".</param>
internal readonly record struct ModelSelection(IReadOnlySet<string>? Only, string? Error = null)
{
    public static readonly ModelSelection All = new(null);
    public static ModelSelection Failed(string error) => new(null, error);
}

/// <summary>Shared load + check pipeline used by both `check` and the `baseline` commands.</summary>
internal static class CheckPipeline
{
    /// <summary>
    /// Records an encrypted library that has been loaded, and says so when it turned out to carry
    /// nothing. A library shipping no documentation contributes no classes, and saying so is the
    /// difference between a user understanding why a reference is still unresolved and assuming the
    /// check covered it.
    /// </summary>
    /// <param name="loadedNames">Collects the library's <b>bare name</b>. This list is recorded in
    /// the baseline and compared name-by-name to detect a check running against a different set of
    /// dependencies than the baseline was taken with, so nothing variable — a class count, a path —
    /// may be folded into it: that would report drift every time the vendor reissued the library.</param>
    /// <param name="loadedFromSource">Collects the name of an encrypted library that was not loaded
    /// because readable source for it is (B268). It contributes nothing, so naming it as loaded would be
    /// untrue — but it is not missing either, and baseline drift is told so.</param>
    private static void ReportEncrypted(
        LoadedLibrary library, List<string> loadedNames, List<string> loadedFromSource, TextWriter stderr)
    {
        // First: its index is empty and it read no documentation, which is exactly what a library
        // shipping none looks like, and the warning below would be false.
        if (library.SupersededBy is not null)
        {
            loadedFromSource.Add(library.Name);
            return;
        }

        // Only when the vendor shipped nothing readable. Asked of the documentation count, not of
        // the index: a library whose documentation was read but whose classes all turned out to be
        // loaded already adds no nodes either, and warning about that told people to go looking for
        // a problem they did not have.
        if (library.DocumentedClassCount is null or 0)
        {
            stderr.WriteLine(
                $"warning: encrypted library '{library.Name}' ships no usable documentation, so its " +
                "classes cannot be recovered; references into it stay unresolved");
            return;
        }

        // No per-library note on success: with a tool's library folder loaded that is fifty lines of
        // scrollback saying nothing actionable. The libraries that loaded are named once in the
        // reference-resolution summary, and the ones that could not are warned about individually.
        loadedNames.Add(library.Name);
    }

    /// <summary>
    /// Warns when the settings select a spell-check language this machine has no dictionary for.
    /// </summary>
    private static void WarnAboutMissingDictionaries(
        StyleCheckingSettings settings, IDictionaryManagerService dictionaryManager, TextWriter stderr)
    {
        if (!settings.SpellCheckDescription && !settings.SpellCheckDocumentation)
            return;

        if (DictionaryAvailability.WarningFor(settings.SpellCheckLanguages, dictionaryManager) is { } warning)
            stderr.WriteLine($"warning: {warning}");
    }

    /// <summary>
    /// Says which accepted-spellings file the run is using, and how many words came out of it.
    ///
    /// <para>Named even when there is none. A word list that is not found looks exactly like a word
    /// list that is empty — every accepted term reported as a misspelling — and until this line the
    /// output offered nothing to tell the two apart, or to say which path was tried. That is a bad
    /// way to spend an afternoon when the file is one directory above where the run looked.</para>
    /// </summary>
    private static void ReportDictionary(
        StyleCheckingSettings settings, ICustomDictionaryService customDictionary,
        string dictionaryRoot, TextWriter stderr)
    {
        if (!settings.SpellCheckDescription && !settings.SpellCheckDocumentation)
            return;

        // Full path: the library argument reaches here exactly as it was typed, and a note naming
        // "MyLib\.mlqt\dictionary.txt" is no help to someone working out which directory was tried.
        var path = Path.GetFullPath(customDictionary.PathFor(dictionaryRoot));
        var count = customDictionary.WordsFor(dictionaryRoot).Count;

        stderr.WriteLine(File.Exists(path)
            ? $"note: {Plural.AcceptedSpellings(count)} from {path}"
            : $"note: no accepted spellings; there is no {path}");
    }

    /// <summary>
    /// Reports any dependency loaded at a version the library does not declare, and says whether the
    /// run may continue. False means stop — see the call site for why that is a setup error.
    /// </summary>
    private static bool CheckDependencyVersions(
        DirectedGraph graph, IEnumerable<ModelNode> models, bool allowVersionMismatch, TextWriter stderr)
    {
        var mismatches = UsesVersionChecker.Check(graph, models);
        if (mismatches.Count == 0)
            return true;

        stderr.WriteLine($"{(allowVersionMismatch ? "warning" : "error")}: dependency version mismatch");
        foreach (var mismatch in mismatches)
            stderr.WriteLine($"       {mismatch.Describe()}");

        if (allowVersionMismatch)
        {
            stderr.WriteLine(
                "       Continuing because --allow-version-mismatch was given; findings may not be real.");
            return true;
        }

        stderr.WriteLine(
            "       Checking against the wrong version reports findings that are not real, so " +
            "this check has been stopped.");
        stderr.WriteLine(
            "       Point --dependency at the declared versions, or update the uses(...) " +
            "annotation to match what you have.");
        stderr.WriteLine(
            "       If the difference is deliberate (a conversion(noneFromVersion=...) covers " +
            "it, say), pass --allow-version-mismatch.");
        return false;
    }

    /// <param name="selectModelsToCheck">
    /// Given where each class lives, the models to apply the rules to — or null for all of them.
    ///
    /// <para><b>A callback rather than a parameter, because the answer needs the load.</b> Deciding
    /// which models a change touched means mapping changed files to classes, and nothing knows that
    /// mapping until the library is in the graph. The whole library is still loaded either way: a
    /// class cannot be checked without its base classes, and a type written as <c>SI.Length</c>
    /// cannot be resolved without the library that defines it. What this skips is applying the rules
    /// to models the change did not touch, which on a large library is most of the run (B184).</para>
    /// </param>
    public static async Task<LoadResult> LoadAndCheckAsync(
        string libraryPath, string? configPath, TextWriter stderr, bool honorSuppressions = true,
        IReadOnlyList<string>? dependencyPaths = null, bool allowVersionMismatch = false,
        bool collectCoverage = false,
        Func<IReadOnlyDictionary<string, string>, ModelSelection>? selectModelsToCheck = null)
    {
        var isDir = Directory.Exists(libraryPath);
        var isMoFile = File.Exists(libraryPath) &&
                       libraryPath.EndsWith(".mo", StringComparison.OrdinalIgnoreCase);
        if (!isDir && !isMoFile)
        {
            stderr.WriteLine($"error: library path not found: {libraryPath}");
            return LoadResult.Failed(ExitCodes.Error);
        }

        StyleCheckingSettings settings;
        string dictionaryRoot;
        try
        {
            var resolved = SettingsResolver.Resolve(libraryPath, configPath);
            settings = resolved.Settings;
            dictionaryRoot = resolved.DictionaryRoot;
            stderr.WriteLine($"note: settings from {resolved.Source}");
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"error: {ex.Message}");
            return LoadResult.Failed(ExitCodes.Error);
        }

        // Every rule is off until a library's settings switch it on (decided 2026-10-29), so a
        // library with no settings produces no findings - which reads like a clean bill of health
        // unless this says why. (While one rule was on by default there was a third note, for a run
        // of only that rule.)
        if (!settings.HasAnyStyleRuleEnabled)
            stderr.WriteLine(
                "note: no style rules are enabled; no findings will be produced. "
                + "See settings-reference.md to choose the rules you want.");

        // A settings file that names a rule it cannot set is a gate configured by a spelling mistake.
        // It loads without complaint either way, so the only thing standing between a typo and a rule
        // silently never running is this line.
        foreach (var (_, reason) in settings.IgnoredRuleKeys())
            stderr.WriteLine($"warning: {reason}");
        if (settings.ExcludedLibraries.Count > 0)
            stderr.WriteLine($"note: excluding {string.Join(", ", settings.ExcludedLibraries)} from the checks");

        // Load every library in the repository (matching the UI: one .mlqt/settings.json at the
        // repository root applies to all libraries found under it).
        var libraryPaths = LibraryDiscovery.DiscoverLibraryPaths(libraryPath);
        if (libraryPaths.Count == 0)
        {
            stderr.WriteLine(
                $"error: no Modelica libraries found under {libraryPath} " +
                "(expected a package.mo, sub-package directories, or .mo files)");
            return LoadResult.Failed(ExitCodes.Error);
        }

        var libraryData = new LibraryDataService();
        var models = new List<ModelNode>();
        var seenModelIds = new HashSet<string>(StringComparer.Ordinal);
        var referenceLibraries = new List<string>();
        var loadedFromSource = new List<string>();
        var encrypted = new List<string>();
        foreach (var path in libraryPaths)
        {
            LoadedLibrary library;
            try
            {
                library = await libraryData.AddLibraryFromPathAsync(path);
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"warning: failed to load '{path}': {ex.Message}");
                continue;
            }

            // An encrypted library found inside the repository is loaded for reference but never
            // checked. There is no source in it to have an opinion about — only classes rebuilt
            // from the vendor's documentation — so reporting on it would be reporting on our own
            // reconstruction. Asked as IsReadOnly - "may this be touched?" - not by where it came
            // from: SourceType only says that, and a read-only library of another kind must be
            // refused the same way.
            if (library.IsReadOnly)
            {
                ReportEncrypted(library, referenceLibraries, loadedFromSource, stderr);
                encrypted.Add(library.Name);
                continue;
            }

            foreach (var id in library.ModelIds)
            {
                if (!seenModelIds.Add(id))
                    continue;
                var model = libraryData.GetModelById(id);
                // Placeholders (files that failed to parse outright) are included deliberately.
                // LibraryCheckSession skips them for the per-class rules and the graph analyses, but it
                // needs to see them to report the parse failure — filtering them here is what used to
                // make the worst case, a file MLQT could not read at all, the one thing CI never heard
                // about.
                if (model is not null)
                    models.Add(model);
            }
        }

        // Checking needs Modelica source, and an encrypted library has none. A path holding only
        // encrypted libraries therefore has nothing to check, and answering with "0 classes checked"
        // and exit code 0 would pass a gate on code nobody looked at (decided 2026-12-06).
        if (models.Count == 0 && encrypted.Count > 0)
        {
            stderr.WriteLine(
                $"error: nothing to check under {libraryPath}: {string.Join(", ", encrypted)} " +
                $"{(encrypted.Count == 1 ? "is an encrypted library" : "are encrypted libraries")}, with no " +
                "Modelica source to check. Point mlqt check at a library's source; pass an encrypted library " +
                "with --dependency to resolve references into it.");
            return LoadResult.Failed(ExitCodes.Error);
        }

        // Dependencies are loaded into the SAME graph so references resolve — an inherited icon from
        // Modelica.Icons.*, a modelica:// link into MSL, a type the code extends — but they are kept
        // out of `models`, which is the reported set. Their own findings are not the user's problem.
        //
        // A dependency that is another readable copy of a library being checked is not loaded at all,
        // nor a second copy of one dependency: both copies would share class ids in the one graph, and
        // the copy loaded last would be the one checked - which made `--dependency` on a tool's library
        // folder check the tool's MSL instead of the checkout it was pointed at. The library being
        // checked outranks every dependency, and an earlier dependency a later one
        // (LibraryPrecedence.ReadableCopyOutranking).
        var readableCopies = libraryData.Libraries
            .Where(l => !l.IsReadOnly)
            .Select(l => (l.Name, l.SourcePath, IsReferenceOnly: false, Order: 0))
            .ToList();
        var dependencyLibraries = new List<string>();
        foreach (var dependency in dependencyPaths ?? [])
        {
            if (!Directory.Exists(dependency) && !File.Exists(dependency))
            {
                stderr.WriteLine($"error: dependency path not found: {dependency}");
                return LoadResult.Failed(ExitCodes.Error);
            }

            foreach (var path in LibraryDiscovery.DiscoverLibraryPaths(dependency))
            {
                if (!EncryptedLibraryDetector.IsEncryptedLibraryRoot(path)
                    && LibraryDiscovery.ReadLibraryName(path) is { } name)
                {
                    var copy = (name, path, IsReferenceOnly: true, Order: readableCopies.Count);
                    if (LibraryPrecedence.ReadableCopyOutranking(copy, readableCopies) is { } winner)
                    {
                        stderr.WriteLine($"note: not loading dependency '{name}' at {path}: the copy at {winner} is used");
                        continue;
                    }

                    readableCopies.Add(copy);
                }

                try
                {
                    var library = await libraryData.AddLibraryFromPathAsync(path);
                    if (library.IsReadOnly)
                        ReportEncrypted(library, dependencyLibraries, loadedFromSource, stderr);
                    else
                        dependencyLibraries.Add(library.Name);
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"warning: failed to load dependency '{path}': {ex.Message}");
                }
            }
        }

        dependencyLibraries.AddRange(referenceLibraries);
        if (dependencyLibraries.Count > 0)
            stderr.WriteLine(
                $"note: loaded {string.Join(", ", dependencyLibraries)} for reference resolution " +
                "(not reported on)");

        var graph = libraryData.CombinedGraph;

        // A dependency on the machine that is not the version the library targets resolves references
        // against classes that may have moved, been renamed or changed signature between versions. The
        // result is not a slightly-off check but a pile of findings that are not real, so stop rather
        // than hand back numbers nobody should act on. Exit code 2 (setup error), not 1 (gate failed):
        // in CI the two mean different things — fix your invocation vs fix your code.
        //
        // Asked as soon as the libraries are loaded and before anything is analysed or checked, which
        // is where every other "this invocation cannot work" answer is given: the versions come off
        // the loaded nodes, so nothing below is needed to know it, and on a large library running the
        // whole check first meant spending minutes to report that the command was wrong.
        if (!CheckDependencyVersions(graph, models, allowVersionMismatch, stderr))
            return LoadResult.Failed(ExitCodes.Error);

        // Some graph analyses (uses hygiene, unused classes) rely on cross-model dependency edges,
        // which the load path does not populate. Run dependency analysis once, only when such a rule
        // is enabled, so a plain style-check run doesn't pay for it.
        var needsDependencyAnalysis =
            ModelicaGraph.Analysis.GraphAnalysisRunner.RequiresDependencyAnalysis(settings);

        // Match the GUI: trim each package's inline standalone children out of its stored source before
        // checking (they have their own nodes), so the CLI checks the same representation the app does
        // and reports the same findings with the same line numbers.
        //
        // Trimming rewrites a package's stored source, so it is worth doing exactly for the packages
        // whose source will be read again — and no others. The reported models always qualify. Every
        // other loaded package qualifies only if dependency analysis is going to parse it, in which
        // case trimming pays for itself several times over by shrinking what that parse sees; when no
        // analysis needs the edges, trimming a tool's whole library folder is pure cost for an
        // output that cannot change.
        PackageCodeTrimmer.TrimStandaloneChildren(
            graph,
            needsDependencyAnalysis ? null : models.Select(m => m.Id).ToHashSet(StringComparer.Ordinal));

        if (needsDependencyAnalysis)
        {
            stderr.WriteLine("note: running dependency analysis (required by an enabled rule)…");
            // Pass the library roots so modelica:// URIs resolve against every loaded library, not
            // just the one under check.
            await ModelicaGraph.GraphBuilder.AnalyzeDependenciesAsync(graph, libraryData.GetLibraryInfos());
        }

        var customDictionary = new CustomDictionaryService();
        var dictionaryManager = new DictionaryManagerService();

        // Whether the edges are present is read off the graph itself, so this can't disagree with what
        // the GUI and MCP see for the same library.
        // Language dictionaries are installed per machine, not committed with the library, so a CI
        // runner can easily lack one the settings ask for. Hunspell would then quietly fall back and
        // spell-check, say, French prose against an English dictionary — a wrong answer that looks
        // like a real finding. Say so instead.
        WarnAboutMissingDictionaries(settings, dictionaryManager, stderr);
        ReportDictionary(settings, customDictionary, dictionaryRoot, stderr);

        // The accepted spellings come from the repository the library is in, so CI reads the same list
        // a developer's app does — see SettingsResolver.DictionaryRootFor for how it is located.
        // Where each class lives. Needed before the check now, because deciding which models to
        // check is a question about files (B184) — it was computed after, when nothing asked.
        var locations = ClassLocation.ForGraph(graph);
        var modelToFile = locations.ToDictionary(kv => kv.Key, kv => kv.Value.FilePath, StringComparer.Ordinal);

        var toCheck = models;
        if (selectModelsToCheck is not null)
        {
            var selection = selectModelsToCheck(modelToFile);
            if (selection.Error is { } error)
            {
                stderr.WriteLine($"error: {error}");
                return LoadResult.Failed(ExitCodes.Error);
            }

            if (selection.Only is { } only)
                toCheck = models.Where(m => only.Contains(m.Id)).ToList();
        }

        var timings = new CheckTimings();
        var findings = LibraryCheckSession
            .Check(graph, toCheck, settings, customDictionary, dictionaryManager, honorSuppressions,
                   dependenciesAnalyzed: null, repositoryRoot: dictionaryRoot,
                   collectCoverage: collectCoverage, timings: timings)
            .OrderBy(f => f.ModelId, StringComparer.Ordinal)
            .ThenBy(f => f.LineNumber)
            .ThenBy(f => f.RuleId, StringComparer.Ordinal)
            .ThenBy(f => f.ElementPath ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        // Report the number of classes actually checked: excludes unparseable placeholders and any
        // library the settings exclude. Excluded classes are counted out loud rather than silently, so
        // a mistyped library name shows up as an unexpected number rather than as a quiet pass.
        // From what was checked, not from what was loaded — a `--changed-from` run loads the whole
        // library and checks a handful of it, and reporting the whole count would make a narrowed
        // run indistinguishable from a full one (B184).
        var checkable = toCheck.Where(m => !m.IsParseFailurePlaceholder).ToList();
        var excluded = checkable.Count(m => settings.IsLibraryExcluded(m.Id));
        if (excluded > 0)
            stderr.WriteLine($"note: {excluded} class(es) skipped as excluded libraries");
        var modelsChecked = checkable.Count - excluded;
        // The graph and model list are carried out so `--metrics` can compute coverage over exactly
        // the set that was checked, without loading the library a second time.
        return new LoadResult(
            ExitCodes.Ok, findings, modelToFile, locations, modelsChecked, graph, models, settings,
            dependencyLibraries, timings, loadedFromSource);
    }
}
