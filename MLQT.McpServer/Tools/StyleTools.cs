using System.Reflection;
using System.Collections.Concurrent;
using System.ComponentModel;
using ModelContextProtocol.Server;
using ModelicaGraph;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;
using ModelicaParser.StyleRules;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services.Checking;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Tools;

/// <summary>
/// Style/quality checking, settings, and finding retrieval. Style checking is opt-in (nothing runs at
/// load). Rule settings are per-repository: they come from each repo's .mlqt/settings.json (loaded
/// by mlqt_load), and mlqt_style_settings writes changes back there.
/// </summary>
[Obfuscation]
[McpServerToolType]
public sealed class StyleTools
{
    /// <summary>How many findings a check returns inline, out of however many it stored.</summary>
    /// <remarks>
    /// Internal, with <see cref="MaxFindingLimit"/>, because mlqt_get_guidance quotes both numbers to tell
    /// an agent how to read a result it cannot see the whole of — and a number written out in prose
    /// beside the constant it describes is one that goes stale silently. A test holds the two together.
    /// </remarks>
    internal const int MaxReturnedFindings = 200;

    /// <summary>The largest page mlqt_list_findings will return; a bigger limit is clamped, not refused.</summary>
    internal const int MaxFindingLimit = 1000;

    /// <summary>
    /// Which findings a check or a listing shows against the baseline: every one, only those the
    /// baseline does not hold, or those plus accepted debt in classes the working copy changed.
    /// </summary>
    internal static readonly IReadOnlyList<string> BaselineViews = ["all", "new", "changed"];

    private readonly ILibraryDataService _libraries;
    private readonly ICodeReviewService _codeReview;
    private readonly IRepositoryService _repositories;
    private readonly ICustomDictionaryService _customDictionary;
    private readonly IDictionaryManagerService _dictionaryManager;
    private readonly SessionState _session;
    private readonly IBaselineStatusService? _baselineStatus;

    public StyleTools(
        ILibraryDataService libraries,
        ICodeReviewService codeReview,
        IRepositoryService repositories,
        ICustomDictionaryService customDictionary,
        IDictionaryManagerService dictionaryManager,
        SessionState session,
        IBaselineStatusService? baselineStatus = null)
    {
        _libraries = libraries;
        _codeReview = codeReview;
        _repositories = repositories;
        _customDictionary = customDictionary;
        _dictionaryManager = dictionaryManager;
        _session = session;
        _baselineStatus = baselineStatus;
    }

    internal object GetStyleSettings(
        string? repositoryId = null)
    {
        var (repo, error) = ResolveRepo(repositoryId, requireRepo: false);
        if (error is not null)
            return error;

        var settings = repo?.StyleSettings ?? new StyleCheckingSettings();
        var source = repo is not null ? "repository .mlqt/settings.json" : "built-in defaults (no repository loaded)";
        // Said in words: after a restart MLQT is empty, and defaults with every rule off read as the
        // repository's settings to an agent that does not notice the source.
        var note = repo is not null ? null
            : "No repository is loaded, so these are MLQT's built-in defaults, not your repository's settings. " +
              "MLQT starts empty after a restart: load the library with mlqt_load, and its .mlqt/settings.json " +
              "is read again. Changing settings needs a loaded repository.";
        return new StyleSettingsResult(repo?.Id, repo?.Name, source, note, StyleSettingsInput.From(settings),
            AcceptedSpellings(repo?.LocalPath));
    }

    /// <summary>
    /// Change a repository's settings, its accepted spellings, or both. A word accepted here is accepted
    /// in every class of the repository - the desktop app and <c>mlqt check</c> read the same committed
    /// <c>.mlqt/dictionary.txt</c> - where <c>accept_spelling</c> accepts it in one class and those nested
    /// in it. Without this an agent could only accept a word class by class, so words accepted for one
    /// library (driveability, halfshaft) had to be accepted again for the next, and generated documentation
    /// full of file extensions, symbols and authors' names gave 189 findings.
    /// </summary>
    internal async Task<object> SetStyleSettings(
        StyleSettingsInput? settings,
        string? repositoryId = null,
        IReadOnlyList<string>? acceptSpellings = null,
        IReadOnlyList<string>? removeSpellings = null)
    {
        acceptSpellings ??= [];
        removeSpellings ??= [];
        if (settings is null && acceptSpellings.Count == 0 && removeSpellings.Count == 0)
            return new ToolError("Provide a 'settings' object, acceptSpellings or removeSpellings. Call mlqt_style_settings " +
                                 "with none of them to see the current settings and accepted words.");

        // One word each: the list is a dictionary, and a phrase in it would accept nothing.
        var notWords = acceptSpellings.Concat(removeSpellings)
            .Where(w => string.IsNullOrWhiteSpace(w) || w.Trim().Any(char.IsWhiteSpace))
            .ToList();
        if (notWords.Count > 0)
            return new ToolError("Each accepted spelling is one word, with no spaces: " +
                                 string.Join(", ", notWords.Select(w => $"'{w}'")) + ". Nothing was changed.");

        // Each language as the code of the dictionary it names, or a refusal before anything is
        // written. Saved as given, en-GB and en_UK loaded no dictionary and every word of every
        // description was reported, while the only clue said no dictionary was installed (B529).
        if (settings?.SpellCheckLanguages is { Count: > 0 } languages)
        {
            var resolved = languages.Select(l => (Asked: l, Code: DictionaryAvailability.Resolve(l ?? "", _dictionaryManager))).ToList();
            var unknown = resolved.Where(r => r.Code is null).Select(r => $"'{r.Asked}'").ToList();
            if (unknown.Count > 0)
                return new ToolError($"No spell-check dictionary matches {string.Join(", ", unknown)}. The dictionaries " +
                                     $"here are {DictionaryAvailability.AvailableCodes(_dictionaryManager)}: en_GB is British " +
                                     "English, en_US American. Another language must be imported as a Hunspell dictionary " +
                                     "in the desktop app first. Nothing was changed.");
            settings.SpellCheckLanguages = resolved.Select(r => r.Code!).Distinct().ToList();
        }

        var (repo, error) = ResolveRepo(repositoryId, requireRepo: true);
        if (error is not null)
            return error;

        repo!.StyleSettings ??= new StyleCheckingSettings();
        var notes = new List<string>();
        if (settings is not null)
        {
            settings.ApplyTo(repo.StyleSettings);
            await _repositories.ApplyRepositorySettingsAsync(repo.Id);
            if (repo.IsSettingsReadOnly)
                notes.Add("Could not write .mlqt/settings.json (read-only); the change applies to this session only.");
        }

        if (acceptSpellings.Count > 0 || removeSpellings.Count > 0)
        {
            try
            {
                foreach (var word in acceptSpellings)
                    await _customDictionary.AddWordAsync(repo.LocalPath, word.Trim());
                foreach (var word in removeSpellings)
                    await _customDictionary.RemoveWordAsync(repo.LocalPath, word.Trim());
                notes.Add("Spelling findings already listed come from earlier checks: run mlqt_check with spelling " +
                          "again to see them cleared.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Say what did happen: the settings may already be written, and the agent should not set
                // them again thinking the whole call failed.
                var settingsDone = settings is null ? ""
                    : repo.IsSettingsReadOnly ? " The settings were changed for this session only (settings.json is read-only)."
                    : " The settings were changed and written to .mlqt/settings.json.";
                return new ToolError($"Could not write '{_customDictionary.PathFor(repo.LocalPath)}': {ex.Message}. " +
                                     "Words listed before the one that failed were saved; it and those after it were not. " +
                                     $"Read the list back with mlqt_style_settings.{settingsDone}");
            }
        }

        bool? persisted = settings is null ? null : !repo.IsSettingsReadOnly;
        return new SetStyleSettingsResult(
            repo.Id, repo.Name, persisted,
            persisted == true ? System.IO.Path.Combine(repo.LocalPath, ".mlqt", "settings.json") : null,
            notes.Count > 0 ? string.Join(" ", notes) : null,
            StyleSettingsInput.From(repo.StyleSettings),
            AcceptedSpellings(repo.LocalPath),
            _customDictionary.PathFor(repo.LocalPath));
    }

    private IReadOnlyList<string> AcceptedSpellings(string? repositoryRoot) =>
        [.. _customDictionary.WordsFor(repositoryRoot).Order(StringComparer.OrdinalIgnoreCase)];

    internal object CheckStyle(
        string source,
        StyleSettingsInput? settings = null,
        FindingQuery? query = null)
    {
        if (string.IsNullOrWhiteSpace(source))
            return new ToolError("source must be non-empty Modelica code.");

        // A snippet belongs to no class, so the only sensible scope is the one loaded repository — and
        // then it is that repository's accepted words as well as its rules. Taking the rules and not
        // the words reports a term the team has accepted as a misspelling; see mlqt_check's spelling check, which
        // answers this the same way.
        var repository = SingleRepository();
        // All-off with neither, as the description says - which a blank settings object is not once a
        // rule is on by default (B322).
        var effective = settings?.ToSettings() ?? repository?.StyleSettings ?? StyleCheckingSettings.NothingEnabled();
        var context = StyleCheckContext.BuildStateless(
            effective, _customDictionary, _dictionaryManager, repository?.LocalPath);
        var findings = StyleCheckRunner.RunStateless(source, effective, context);
        // Text in no file is in no baseline.
        return ToCheckResult(findings, modelsChecked: 1, baseline: null, view: null,
            rulesNote: NoRuleNote(effective, passed: settings is not null, repository), query: query, recorded: false);
    }

    internal object CheckClass(
        string classId,
        StyleSettingsInput? settings = null,
        string? baseline = null,
        FindingQuery? query = null)
    {
        var (view, badView) = BaselineView(baseline);
        if (badView is not null)
            return badView;

        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (CheckScope.RefuseClass(_libraries, _repositories, classId) is { } notTheUsers)
            return notTheUsers;
        var effective = settings?.ToSettings() ?? RepoSettingsForClass(classId);
        // A class that failed to parse still has something worth returning: the parse error itself.
        // Refusing outright left the caller unable to tell "no findings" from "never looked".
        if (node.IsParseFailurePlaceholder)
        {
            var parseOnly = ParserErrorReporter.ToLogMessages([node]);
            _codeReview.RemoveLogMessagesForModels([classId]);
            _codeReview.AddLogMessages(parseOnly);
            var parseBaseline = CurrentBaseline();
            return ToCheckResult(parseOnly, modelsChecked: 0, parseBaseline, view,
                BaselineWarnings(parseBaseline, [([classId], effective)]), query: query);
        }

        var context = StyleCheckContext.Build(
            effective, _libraries.CombinedGraph, _customDictionary, _dictionaryManager,
            DictionaryScope.RootForModel(_libraries, _repositories, classId));
        var findings = StyleCheckRunner.Run(node, effective, context);

        // Parse errors are not style rules and are reported whatever the settings say — a class that
        // only partly parsed makes every rule result below it unreliable.
        findings.AddRange(ParserErrorReporter.ToLogMessages([node]));

        _codeReview.RemoveLogMessagesForModels([classId]);
        _codeReview.AddLogMessages(findings);

        var snapshot = CurrentBaseline();
        return ToCheckResult(findings, modelsChecked: 1, snapshot, view,
            BaselineWarnings(snapshot, [([classId], effective)]), UnformattedLayoutNote,
            NoRuleNote(effective, passed: settings is not null, RepositoryOf(_libraries.GetOwningLibrary(classId))), query);
    }

    /// <summary>
    /// <see cref="RepositorySettings.NoRuleEnabled"/> for one set of settings, or null when a rule is on.
    /// </summary>
    private static string? NoRuleNote(StyleCheckingSettings effective, bool passed, Repository? repository) =>
        effective.HasAnyStyleRuleEnabled ? null : NoRuleMessage(passed, repository);

    private static string NoRuleMessage(bool passed, Repository? repository) =>
        passed ? RepositorySettings.NoRuleEnabled("the settings passed", inRepository: true)
        : repository is not null
            ? RepositorySettings.NoRuleEnabled($"the .mlqt/settings.json of repository '{repository.Name}'", inRepository: true)
            : RepositorySettings.NoRuleEnabled("the settings used, because the code is in no repository", inRepository: false);

    /// <summary>
    /// The same over a check of several libraries, each with its own repository's settings: the
    /// libraries checked with no rule on, named with where their settings came from - all of them, or
    /// the ones that were, beside libraries whose findings mean something.
    /// </summary>
    private string? NoRuleNote(IReadOnlyList<LoadedLibrary> checkedLibraries, IReadOnlyList<LoadedLibrary> withNoRule, bool passed)
    {
        if (withNoRule.Count == 0)
            return null;
        if (passed || checkedLibraries.Count == 1)
            return NoRuleMessage(passed, RepositoryOf(withNoRule[0]));

        var named = string.Join(", ", withNoRule.Select(l => RepositoryOf(l) is { } repository
            ? $"'{l.Name}' (repository '{repository.Name}')"
            : $"'{l.Name}' (in no repository)"));
        var what = withNoRule.Count == checkedLibraries.Count ? "this check" : "the check of those libraries";
        return RepositorySettings.NoRuleEnabled($"the settings of {named}",
            inRepository: withNoRule.All(l => RepositoryOf(l) is not null), what);
    }

    private Repository? RepositoryOf(LoadedLibrary? library) =>
        library?.RepositoryId is { } id ? _repositories.GetRepository(id) : null;

    internal async Task<object> CheckLibrary(
        string? libraryId = null,
        StyleSettingsInput? settings = null,
        string? baseline = null,
        FindingQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        var (view, badView) = BaselineView(baseline);
        if (badView is not null)
            return badView;
        if (ToolDiagnostics.RequireLibrary(_libraries, "checking a library") is { } noLib)
            return noLib;

        // Before the packages are trimmed: it scans working copies, and other calls see trimmed
        // package source for as long as this one takes.
        var snapshot = CurrentBaseline();
        var scopes = new List<(IEnumerable<string> ModelIds, StyleCheckingSettings Settings)>();

        List<LoadedLibrary> targets;
        if (libraryId is not null)
        {
            var (library, error) = EntityResolver.ResolveLibrary(_libraries, libraryId);
            if (error is not null)
                return error;
            if (CheckScope.RefuseLibrary(library!, _repositories) is { } notTheUsers)
                return notTheUsers;
            targets = [library!];
        }
        else
        {
            // The user's own libraries: a reference or read-only library is loaded so references
            // resolve, and is checked by no surface - named, it is refused above.
            targets = ReferenceOnlyScope.UsersLibraries(_libraries, _repositories).ToList();
            if (targets.Count == 0)
                return ToolDiagnostics.NoUsersLibrary("check");
        }

        var graph = _libraries.CombinedGraph;
        var explicitSettings = settings?.ToSettings();
        var all = new ConcurrentBag<LogMessage>();
        var checkedIds = new List<string>();
        // Two different questions, and conflating them is how the count came to disagree with the
        // CLI's. `checkable` is "was there anything here to read at all", which is what decides
        // whether this call can say anything; `modelsChecked` is what the caller is told, and leaves
        // out the classes an ExcludedLibraries pattern puts out of scope.
        var checkable = 0;
        var modelsChecked = 0;
        var checkedLibraries = new List<LoadedLibrary>();
        var withNoRule = new List<LoadedLibrary>();

        // Style-check the trimmed representation (packages without their standalone children, which have
        // their own nodes) so the count matches the GUI and CLI — via the shared PackageCodeTrimmer so the
        // rule can't drift. The trim mutates stored source, so snapshot the affected packages first and
        // restore them in the finally: this session's edit/query tools rely on the full original source.
        var targetModelIds = targets.SelectMany(l => l.ModelIds).ToHashSet(StringComparer.Ordinal);
        var packageSnapshots = graph.ModelNodes
            .Where(m => m.ClassType == "package" && targetModelIds.Contains(m.Id))
            .ToDictionary(m => m.Id, m => m.TakeSourceSnapshot(), StringComparer.Ordinal);
        ModelicaGraph.PackageCodeTrimmer.TrimStandaloneChildren(graph, targetModelIds);

        try
        {
            // Auto-run dependency analysis when an enabled rule needs cross-model edges (e.g. unused-class),
            // so the count matches the GUI and CLI, which both do this. Skipped when already analysed or when
            // no such rule is enabled, keeping a plain style-check cheap.
            if (!_session.DependenciesAnalyzed &&
                targets.Any(l => GraphAnalysisRunner.RequiresDependencyAnalysis(explicitSettings ?? RepoSettingsForLibrary(l))))
            {
                // With the library roots, so modelica:// URIs resolve against every loaded library —
                // the argument the CLI passes here and GraphRefresh passes on the edit path. Left out,
                // this one call built the resource edges from unresolved URIs, so whether a resource
                // resolved depended on whether mlqt_dependencies or mlqt_check ran first.
                await GraphBuilder.AnalyzeDependenciesAsync(graph, GraphRefresh.BuildLibraryInfos(_libraries),
                    cancellationToken: cancellationToken);
                _session.DependenciesAnalyzed = true;
            }

            // A cancelled check stops between classes and throws before anything below records a
            // finding: the findings of the last whole check stand, and the finally restores the source.
            foreach (var library in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Placeholders (files that failed to parse) are included: LibraryCheckSession skips
                // them for the per-class rules but needs them to report the parse failure. Excluding
                // them here meant the worst case — a file MLQT could not read — was reported as
                // nothing at all.
                var models = library.ModelIds
                    .Select(id => _libraries.GetModelById(id))
                    .Where(m => m is not null)!
                    .Cast<ModelNode>()
                    .ToList();
                if (models.Count == 0)
                    continue;

                // Each library is checked with its own repository settings unless an override was passed.
                var effective = explicitSettings ?? RepoSettingsForLibrary(library);
                scopes.Add((library.ModelIds, effective));
                checkedLibraries.Add(library);
                if (!effective.HasAnyStyleRuleEnabled)
                    withNoRule.Add(library);
                // Classes an ExcludedLibraries pattern takes out of scope are not checked, so they are
                // not counted as checked either — the CLI subtracts them for the reason it gives at
                // its own count: a mistyped library name then shows up as an unexpected number rather
                // than as a quiet pass. Counted here, MSL reported 7,833 classes against the CLI's
                // 6,677 for the identical run, the 1,156 being exactly what the settings excluded.
                // A class rebuilt from documentation is not checked (LibraryCheckSession drops it), so
                // it is not counted as checked either.
                var parseable = models.Count(m => !m.IsParseFailurePlaceholder && !m.IsExternalStub);
                checkable += parseable;
                modelsChecked += parseable - models.Count(
                    m => !m.IsParseFailurePlaceholder && !m.IsExternalStub && effective.IsLibraryExcluded(m.Id));
                checkedIds.AddRange(models.Select(m => m.Id));

                // Go through the same LibraryCheckSession facade the CLI uses so the per-class checks and
                // the whole-graph analyses (package.order, uses hygiene, unused classes) can't drift between
                // the tools. Dependency-requiring analyses only run if mlqt_dependencies ran first.
                // Whether the edges are present is read off the graph itself rather than the session
                // flag, so this can't disagree with what the GUI and CLI see for the same library.
                //
                // repositoryRoot is the repository the library came out of, because that is where its
                // accepted spellings live. Omitted, every word in .mlqt/dictionary.txt came back as a
                // misspelling and mlqt_check reported thousands of findings the GUI and CLI do not
                // (B166): over MSL, 21,249 against their 18,193, the whole of the difference being
                // MLQT.Spelling.Description and MLQT.Spelling.Documentation. The settings were read
                // from the repository all along — taking those and not the words is the same mistake
                // mlqt_check's spelling check had, and DictionaryScope is the one answer both now go through.
                var findings = LibraryCheckSession.Check(
                    graph, models, effective, _customDictionary, _dictionaryManager,
                    honorSuppressions: true,
                    repositoryRoot: DictionaryScope.RootForLibrary(_repositories, library),
                    cancellationToken: cancellationToken);
                foreach (var finding in findings)
                    // Finding.ToLogMessage renders a style finding's severity as "Style error/warning/
                    // info"; a parse diagnostic has to keep the bare Error/Fatal and its "Parser"
                    // source, so a style re-run cannot clear it.
                    all.Add(RuleIds.IsParseDiagnostic(finding.RuleId)
                        ? ParserErrorReporter.ToLogMessage(finding)
                        : finding.ToLogMessage());
            }

            if (checkable == 0)
                return new ToolError("No checkable classes are loaded (all failed to parse, or none present).");

            cancellationToken.ThrowIfCancellationRequested();
            var reported = all.ToList();
            _codeReview.RemoveLogMessagesForModels(checkedIds);
            _codeReview.AddLogMessages(reported);

            return ToCheckResult(reported, modelsChecked, snapshot, view, BaselineWarnings(snapshot, scopes),
                UnformattedLayoutNote, NoRuleNote(checkedLibraries, withNoRule, explicitSettings is not null), query);
        }
        finally
        {
            // Restore the full package source so edit/query tools keep working on the real files.
            foreach (var kv in packageSnapshots)
            {
                var node = graph.GetNode<ModelNode>(kv.Key);
                if (node is null)
                    continue;

                node.RestoreSource(kv.Value);

                // With one deliberate exception. The findings just recorded were measured against the
                // TRIMMED source, so their line numbers do not describe the text now on the node —
                // and mlqt_list_findings maps them at read time. Reporting them at the class declaration
                // is ClassLocation's own answer for that ("pointing at the right class is always
                // true; pointing at the wrong line looks precise and is not"), so the flag stays
                // down until a reload replaces the node.
                node.SourceMatchesFile = false;
            }
        }
    }

    [McpServerTool(Name = "mlqt_list_findings", ReadOnly = true, OpenWorld = false)]
    [Description("List findings currently known for the loaded Modelica libraries: parse errors (available " +
                "immediately after loading) plus style/spell findings from any check that has been run " +
                "(mlqt_check). Filter by severity, source ('Parser' or 'StyleChecking'), " +
                "or a specific class id, and page with limit/offset. Each item carries two line numbers: " +
                "'line' is the line in 'filePath' - use that pair to edit the file - and 'modelLine' is " +
                "the line within the class's own source, counted with its annotations - mlqt_get_class's source " +
                "view numbers the same lines only with includeAnnotations=true. " +
                "Where the repository has a committed baseline (.mlqt/baseline.json), each item's 'status' says " +
                "whether it is New, TouchedDebt (accepted debt in a class the working copy changed) or " +
                "AcceptedDebt; baseline 'new' lists only the New ones. ruleId and classPrefix narrow to one rule " +
                "(or the start of a rule id, 'MLQT.Diagram.') and one class or package; summary=true counts the " +
                "findings by rule and by class instead of listing them, which is where to start on a library. " +
                "A page is cut to maxCharacters (default 30000) and says so; page on with offset.")]
    public object ListFindings(
        [Description("Filter by severity substring (case-insensitive). A style finding carries the " +
                     "severity its rule is configured with, as 'Style error', 'Style warning' or " +
                     "'Style info'; a parse diagnostic is a bare 'Error' or 'Fatal'. So 'error' " +
                     "matches both kinds, and 'Style error' matches only the configured rules.")]
        string? severity = null,
        [Description("Filter by source, e.g. 'Parser' or 'StyleChecking'.")] string? source = null,
        [Description("Filter to a single class id.")] string? classId = null,
        [Description("Include parse errors from loading (default true).")] bool includeParseErrors = true,
        [Description("Max items to return (default 100, max 1000).")] int limit = 100,
        [Description("Items to skip for pagination (default 0).")] int offset = 0,
        [Description(BaselineParameter)] string baseline = "all",
        [Description(RuleIdParameter)] string? ruleId = null,
        [Description(ClassPrefixParameter)] string? classPrefix = null,
        [Description(SummaryParameter)] bool summary = false,
        [Description(ReplyBudget.Parameter)] int? maxCharacters = null)
    {
        var (view, badView) = BaselineView(baseline);
        if (badView is not null)
            return badView;
        // Asked about one class with nothing loaded: name the library that class is in.
        if (classId is not null && _libraries.Libraries.Count == 0)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (ToolDiagnostics.RequireLibrary(_libraries, "listing findings") is { } noLib)
            return noLib;

        limit = Math.Clamp(limit, 1, MaxFindingLimit);
        offset = Math.Max(offset, 0);

        var snapshot = CurrentBaseline();
        // With its status as the enum, which the filter reads: the item carries it as text.
        var findings = new List<(FindingItem Item, FindingStatus? Status)>();

        if (includeParseErrors)
        {
            // Derived from the graph, through the same converter the GUI and CLI use, so a parse
            // error reads identically on all three and carries a class-relative line like every
            // other finding. Reading ParserErrors here directly used to give it the *file* line,
            // which then sat next to filePath in one array with style findings counted from the
            // class - one field, two conventions.
            // The user's classes only, as the desktop app lists them: a library loaded for reference
            // is not checked, and its parse errors are not the user's to fix.
            var isUsers = ReferenceOnlyScope.IsUsersClass(_libraries, _repositories);
            foreach (var finding in ParserErrorReporter.ToFindings(_libraries.GetAllModels().Where(m => isUsers(m.Id))))
            {
                var status = snapshot?.StatusOf(ParserErrorReporter.ToLogMessage(finding));
                findings.Add((Item(
                    finding.ModelId, "parse",
                    finding.RuleId == RuleIds.ParseFailure ? "FatalParseError" : "SyntaxError",
                    finding.LineNumber, finding.Message, string.Empty, ParserErrorReporter.SourceName,
                    finding.RuleId, status), status));
            }
        }

        foreach (var m in _codeReview.LogMessages)
        {
            // Parse errors are taken from the graph above whether or not a check has run, and a
            // check records them here as well - so reporting both returned every parse error twice
            // once mlqt_check had been called.
            if (string.Equals(m.Source, ParserErrorReporter.SourceName, StringComparison.Ordinal))
                continue;

            var status = snapshot?.StatusOf(m);
            findings.Add((Item(
                m.ModelName, "style", m.Severity, m.LineNumber, m.Summary, m.Details,
                string.IsNullOrEmpty(m.Source) ? LogMessage.StyleCheckingSource : m.Source,
                m.RuleId, status), status));
        }

        IEnumerable<FindingItem> filtered = findings
            .Where(f => Shows(view, f.Status))
            .Select(f => f.Item);
        if (!string.IsNullOrWhiteSpace(severity))
            filtered = filtered.Where(i => i.Severity.Contains(severity, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(source))
            filtered = filtered.Where(i => i.Source.Contains(source, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(classId))
            filtered = filtered.Where(i => string.Equals(i.ModelId, classId, StringComparison.Ordinal));
        var query = new FindingQuery(ruleId, classPrefix, summary, ReplyBudget.Of(maxCharacters));
        filtered = filtered.Where(i => query.Keeps(i.RuleId, i.ModelId));

        var list = filtered
            .OrderBy(i => i.ModelId, StringComparer.Ordinal)
            .ThenBy(i => i.Line)
            .ToList();

        // Over every finding the filters kept, as Total is, so each page says the same.
        var layoutNote = UnformattedLayoutNote(list.Select(i => (i.ModelId, i.RuleId)));
        if (summary)
            return new FindingsResult(list.Count, 0, 0, [], BaselineWarnings(snapshot, []), layoutNote,
                FindingQuery.Count(list.Select(i => (i.RuleId, i.ModelId)), query.MaxCharacters));

        var wanted = list.Skip(offset).Take(limit).ToList();
        var page = ReplyBudget.Take(wanted, query.MaxCharacters);
        var cut = ReplyBudget.CutNote(page.Count, wanted.Count, query.MaxCharacters,
            $"The next page starts at offset {offset + page.Count}.");
        var note = string.Join(" ", new[] { layoutNote, cut }.OfType<string>());
        return new FindingsResult(list.Count, offset, page.Count, page, BaselineWarnings(snapshot, []),
            note.Length == 0 ? null : note);
    }

    internal const string RuleIdParameter =
        "Optional: only findings of this rule, or of every rule whose id starts with this ('MLQT.Diagram.').";

    internal const string ClassPrefixParameter =
        "Optional: only findings in this class and the classes inside it ('MyLib.Chassis').";

    internal const string SummaryParameter =
        "Count the findings by rule and by class instead of listing them. Default false.";

    // ----- settings resolution helpers -----

    private (Repository? repo, ToolError? error) ResolveRepo(string? repositoryId, bool requireRepo)
    {
        if (repositoryId is not null)
            return EntityResolver.ResolveRepository(_repositories, repositoryId);

        var repos = _repositories.Repositories;
        if (repos.Count == 1)
            return (repos[0], null);
        if (repos.Count == 0)
            return requireRepo
                ? (null, new ToolError("No repository is loaded. Per-repository style settings require a " +
                    "repository - load its working copy with mlqt_load. A library loaded by its own folder has no " +
                    ".mlqt/settings.json."))
                : (null, null);

        return (null, new ToolError(
            "Multiple repositories are loaded — specify repositoryId. Repositories: " +
            string.Join(", ", repos.Select(r => $"'{r.Name}' (id {r.Id})")) + "."));
    }

    private StyleCheckingSettings RepoSettingsForClass(string classId)
        => RepositorySettings.ForClass(_libraries, _repositories, classId) ?? new StyleCheckingSettings();

    private StyleCheckingSettings RepoSettingsForLibrary(LoadedLibrary library)
        => RepositorySettings.ForLibrary(_repositories, library) ?? new StyleCheckingSettings();

    /// <summary>
    /// The one loaded repository, or null when there is not exactly one — the scope a stateless
    /// snippet check falls back to.
    /// </summary>
    /// <remarks>
    /// Returns the repository rather than just its settings, because a caller needs both halves of it
    /// and taking them from different places is what B166 was: the rules came from the repository and
    /// the accepted spellings did not, so a word the team had accepted was reported as a misspelling.
    /// </remarks>
    private Repository? SingleRepository()
        => _repositories.Repositories.Count == 1 ? _repositories.Repositories[0] : null;

    /// <summary>
    /// One finding, with its class-relative line mapped to the line in the file it sits in. A caller
    /// given a path and a line will edit that line, so the two have to be counted from the same place.
    /// </summary>
    private FindingItem Item(
        string modelId, string category, string severity, int modelLine,
        string summary, string details, string source, string? ruleId, FindingStatus? status)
    {
        var location = ClassFileLocation.Of(_libraries.CombinedGraph, _libraries.GetModelById(modelId));

        return new FindingItem(
            modelId, category, severity,
            location?.FileLine(modelLine) ?? modelLine, modelLine,
            summary, details, source, location?.FilePath, ruleId, status is { } known ? WireNames.Of(known) : null);
    }

    /// <summary>The description of the <c>baseline</c> parameter, the same on every tool that takes it.</summary>
    internal const string BaselineParameter =
        "Against the repository's committed baseline (.mlqt/baseline.json): 'all' (default) every finding, " +
        "each with its status; 'new' only findings the baseline does not hold - what a change introduced; " +
        "'changed' those plus accepted debt in classes the working copy has changed. With no baseline, " +
        "every finding is shown and none has a status.";

    /// <summary>
    /// The view asked for - trimmed, any case, 'all' when none is given - or an error naming the views.
    /// The one reading of the parameter, for every tool that takes it.
    /// </summary>
    internal static (string View, ToolError? Error) BaselineView(string? view)
    {
        var normal = string.IsNullOrWhiteSpace(view) ? "all" : view.Trim().ToLowerInvariant();
        return BaselineViews.Contains(normal)
            ? (normal, null)
            : (normal, new ToolError($"'{view}' is not a baseline view. Views: {string.Join(", ", BaselineViews)}."));
    }

    /// <summary>
    /// Whether a view shows a finding of this status. One with no status - no baseline holds its
    /// class - is shown by every view: "cannot be classified" is not "already accepted", which is the
    /// desktop app's rule too (<see cref="BaselineStatusSnapshot.IsChangedFromBaseline"/>).
    /// </summary>
    private static bool Shows(string view, FindingStatus? status) => view switch
    {
        "new" => status is null or FindingStatus.New,
        "changed" => status is not FindingStatus.AcceptedDebt,
        _ => true,
    };

    /// <summary>
    /// The baseline classification as it stands now, or null when no loaded repository has a baseline
    /// file. Refreshed for each call rather than read from the last refresh: the caller has usually
    /// just written the files, and which classes are pending commit is half the answer. The
    /// classification is the desktop app's, so the two cannot disagree about a finding.
    /// </summary>
    /// <remarks>
    /// The working-copy status is kept for five minutes and cleared by the file monitor, which this
    /// server never starts. Without clearing it here, a class edited after the first check read as
    /// untouched debt until the five minutes were up. Only a repository with a baseline is cleared and
    /// re-read: for one without, the status changes nothing, and reading it is a scan of its whole
    /// working copy on every call.
    /// </remarks>
    private BaselineStatusSnapshot? CurrentBaseline()
    {
        if (_baselineStatus is null)
            return null;

        var withBaseline = _repositories.Repositories
            .Where(r => !string.IsNullOrEmpty(r.LocalPath) && File.Exists(Baseline.CommittedPath(r.LocalPath)))
            .ToList();
        if (withBaseline.Count == 0)
            return null;

        foreach (var repository in withBaseline)
            _repositories.InvalidateWorkingCopyCache(repository.Id);
        _baselineStatus.Refresh();
        return _baselineStatus.Snapshot;
    }

    /// <summary>
    /// What a caller must know before trusting the statuses: a baseline that could not be read, whose
    /// classes then have none, and a baseline taken with different rules, under which a rule enabled
    /// since reports the debt it had all along as New - and an agent told to fix "what your change
    /// introduced" goes after findings it did not cause. The CLI warns of both on stderr.
    /// </summary>
    private IReadOnlyList<string>? BaselineWarnings(
        BaselineStatusSnapshot? snapshot, IEnumerable<(IEnumerable<string> ModelIds, StyleCheckingSettings Settings)> scopes)
    {
        if (snapshot is null)
            return null;

        var warnings = snapshot.UnreadableBaselines
            .Select(u => $"Could not read the baseline {u}. Its classes have no status, and 'new' shows every one of their findings.")
            .ToList();

        var loaded = _libraries.Libraries.Select(l => l.Name).ToList();
        var judged = new HashSet<Baseline>(ReferenceEqualityComparer.Instance);
        foreach (var (modelIds, settings) in scopes)
        {
            foreach (var baseline in modelIds.Select(snapshot.BaselineFor).OfType<Baseline>())
            {
                if (!judged.Add(baseline))
                    continue;
                // What else happens to be loaded says nothing about the baseline, so only libraries it
                // was taken with and are missing now count.
                var drift = baseline.DriftFrom(settings, loaded) with { DependenciesAdded = [] };
                if (drift.HasDrifted)
                    warnings.Add("The baseline was taken with a different configuration (" +
                                 string.Join("; ", drift.Describe()) + "). Findings of a rule enabled since " +
                                 "are reported as New although they were there before.");
            }
        }

        return warnings.Count == 0 ? null : warnings;
    }

    /// <summary>
    /// A note for the findings that are layout rules the formatter maintains, on classes whose writes
    /// are not formatted: that mlqt_format fixes them, and why writing did not. Null when there are none.
    /// </summary>
    /// <remarks>
    /// The point an agent decides what to do about them. One that had read "edits format themselves",
    /// in a repository whose settings left ApplyFormattingRules off - the default - wrote class after
    /// class with imports after extends and took the findings for something MLQT would put right.
    /// </remarks>
    /// <param name="findings">The findings the result reports - after its baseline view and filters,
    /// before paging - so the count the note gives is a count of what the caller was told about.</param>
    private string? UnformattedLayoutNote(IEnumerable<(string ClassId, string? RuleId)> findings)
    {
        var whyByClass = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Why(string classId)
        {
            if (!whyByClass.TryGetValue(classId, out var why))
                whyByClass[classId] = why = RepositorySettings.WhyWritesAreNotFormatted(
                    RepositorySettings.ForClass(_libraries, _repositories, classId));
            return why;
        }

        var unformatted = findings
            .Where(f => FormatterFixes(f.RuleId) && !string.IsNullOrEmpty(f.ClassId) && Why(f.ClassId) is not null)
            .ToList();
        if (unformatted.Count == 0)
            return null;

        var rules = string.Join(", ", unformatted.Select(f => f.RuleId).Distinct().Order(StringComparer.Ordinal));
        var reasons = string.Join("; ", unformatted.Select(f => Why(f.ClassId)).Distinct());
        return $"{unformatted.Count} finding(s) are layout rules the formatter fixes ({rules}). Classes written " +
               $"here are not formatted as they are written - {reasons} - so call mlqt_format on the class " +
               "or its library rather than editing the layout by hand.";
    }

    /// <summary>
    /// Whether the formatter puts right what <paramref name="ruleId"/> reports: a rule whose severity
    /// follows the formatter, or one governed by such a rule. MLQT.Style.ExtendsAtTop is the second
    /// kind - "imports first, extends next" seen from the other end, with no flag of its own - and
    /// asked only the first, the note said nothing about a class whose one finding was an extends
    /// clause below a component.
    /// </summary>
    private static bool FormatterFixes(string? ruleId) =>
        ruleId is not null
        && (RuleCatalog.SeverityFollowsFormatter(ruleId)
            || RuleCatalog.GovernorOf(ruleId) is { } governor && RuleCatalog.SeverityFollowsFormatter(governor));

    private string? UnformattedLayoutNote(IEnumerable<LogMessage> findings) =>
        UnformattedLayoutNote(findings.Select(f => (f.ModelName, (string?)f.RuleId)));

    /// <param name="noteFor">Works out the result's note from the findings its view keeps, so a note
    /// never counts findings the view left out.</param>
    /// <param name="rulesNote">That the settings checked with turned no rule on, said first.</param>
    private static CheckResult ToCheckResult(
        IReadOnlyList<LogMessage> findings, int modelsChecked, BaselineStatusSnapshot? baseline, string? view,
        IReadOnlyList<string>? warnings = null, Func<IEnumerable<LogMessage>, string?>? noteFor = null,
        string? rulesNote = null, FindingQuery? query = null, bool recorded = true)
    {
        query ??= FindingQuery.Default;
        // The rule and class filters first, so everything in the reply - findingCount, the counts and the
        // baseline's - is about what was asked; the view then says which of those are shown.
        var classified = findings
            .Where(f => query.Keeps(f.RuleId, f.ModelName))
            .Select(f => (Finding: f, Status: baseline?.StatusOf(f))).ToList();
        // Filtered before the cap, so a library carrying thousands of accepted findings still returns
        // the few new ones rather than the first 200 of its debt.
        var kept = classified.Where(c => Shows(view ?? "all", c.Status)).ToList();
        var capped = query.Summary ? [] : kept
            .Take(MaxReturnedFindings)
            .Select(c => new StyleFindingDto(c.Finding.ModelName, c.Finding.Severity, c.Finding.LineNumber,
                c.Finding.Summary, c.Finding.Details,
                string.IsNullOrEmpty(c.Finding.Source) ? LogMessage.StyleCheckingSource : c.Finding.Source,
                c.Finding.RuleId, c.Status is { } status ? WireNames.Of(status) : null))
            .ToList();
        // Then cut to the reply's budget: 200 findings of a diagram rule were 99,248 characters.
        var shown = ReplyBudget.Take(capped, query.MaxCharacters);
        // A check of text is recorded nowhere, so mlqt_list_findings has nothing of it to page through.
        var cut = ReplyBudget.CutNote(shown.Count, capped.Count, query.MaxCharacters, recorded
            ? "Read the rest with mlqt_list_findings and the same ruleId and classPrefix, or ask for summary=true first."
            : "A check of text is not recorded: narrow it with ruleId, or ask for summary=true, to see the rest.");
        var counts = query.Summary ? FindingQuery.Count(kept.Select(c => (c.Finding.RuleId, c.Finding.ModelName)), query.MaxCharacters) : null;

        var summary = baseline is not { HasBaseline: true }
            ? null
            : new BaselineSummary(
                classified.Count(c => c.Status is FindingStatus.New),
                classified.Count(c => c.Status is FindingStatus.TouchedDebt),
                classified.Count(c => c.Status is FindingStatus.AcceptedDebt),
                classified.Count(c => c.Status is null),
                classified.Count - kept.Count);
        var note = string.Join(" ", new[] { rulesNote, noteFor?.Invoke(kept.Select(c => c.Finding)), cut }.OfType<string>());
        return new CheckResult(modelsChecked, kept.Count, shown, !query.Summary && kept.Count > shown.Count, summary, warnings,
            note.Length == 0 ? null : note, counts);
    }
}
