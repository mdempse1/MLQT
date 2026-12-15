using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Server;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services.Interfaces;
using ModelicaParser.SpellChecking;

namespace MLQT.McpServer.Tools;

/// <summary>
/// Two tools of the consolidated set (B503): <c>mlqt_check</c>, every check of a class, a library or
/// source text in one call, and <c>mlqt_dependencies</c>, every question about what uses what. Each is a
/// facade over the current tools it replaces, which it calls rather than repeats.
/// </summary>
[Obfuscation]
[McpServerToolType]
public sealed class AnalysisFacadeTools
{
    /// <summary>The checks <c>mlqt_check</c> runs; <c>style</c> is the default.</summary>
    internal static readonly IReadOnlyList<string> Checks = ["style", "spelling", "references", "resources"];

    /// <summary>The most flagged words <c>mlqt_check</c> looks up suggestions for, in the order found.</summary>
    internal const int MaxSuggestedWords = 25;

    private readonly SessionState _session;
    private readonly StyleTools _style;
    private readonly SpellingTools _spelling;
    private readonly ViewTools _views;
    private readonly ResourceTools _resources;
    private readonly DependencyTools _dependencies;
    private readonly VcsTools _vcs;

    public AnalysisFacadeTools(ILibraryDataService libraries, IRepositoryService repositories,
        IExternalResourceService resources, ICodeReviewService codeReview, ICustomDictionaryService customDictionary,
        IDictionaryManagerService dictionaryManager, IImpactAnalysisService impact, SessionState session,
        IBaselineStatusService? baselineStatus = null)
    {
        _session = session;
        _style = new StyleTools(libraries, codeReview, repositories, customDictionary, dictionaryManager, session, baselineStatus);
        _spelling = new SpellingTools(libraries, repositories, customDictionary, dictionaryManager, resources, session);
        _views = new ViewTools(libraries, repositories);
        _resources = new ResourceTools(libraries, resources, session, repositories);
        _dependencies = new DependencyTools(libraries, impact, resources, session);
        _vcs = new VcsTools(libraries, repositories, impact, session);
    }

    [McpServerTool(Name = "mlqt_check", ReadOnly = true, OpenWorld = false)]
    [Description("Check Modelica code: one class (classId), a library (libraryId, or nothing for every one " +
                 "loaded; reference and read-only libraries are never checked), or source text that is not in a file (source). checks picks what to run, default " +
                 "['style']: 'style' (the repository's style rules), 'spelling' (descriptions and documentation, " +
                 "with suggestions for each word flagged), 'references' (type names that do not resolve) and " +
                 "'resources' (files the target refers to that are missing). Each check answers as its " +
                 "own tool would; one that does not apply to the target says so in its place. settings " +
                 "overrides the style rules for this call only. limit and offset page references and resources. " +
                 "Where the repository has a committed baseline, each style finding has a status (New, " +
                 "TouchedDebt, AcceptedDebt); baseline 'new' returns only what the baseline does not hold, " +
                 "which is what your change introduced. For style, ruleId and classPrefix narrow the findings, " +
                 "and summary=true counts them by rule and by class instead - start there on a library. " +
                 "The checks share maxCharacters (default 30000) in order, each part saying where it was cut; each " +
                 "gets at least 2000, so a reply holding several can run up to 2000 a check past it. " +
                 "This is a style and static check, not a compile check - the simulator does that.")]
    public async Task<object> Check(
        [Description("Optional: one class by full id.")] string? classId = null,
        [Description("Optional: one library by name or id. With no target at all, every library loaded except read-only and reference ones, which are never checked.")] string? libraryId = null,
        [Description("Optional: Modelica source text to check instead of a loaded class.")] string? source = null,
        [Description("Which checks, e.g. ['style', 'spelling']. Default ['style'].")] IReadOnlyList<string>? checks = null,
        [Description("Optional: style rules to use for this call, in the shape mlqt_style_settings returns.")]
        StyleSettingsInput? settings = null,
        [Description("For references and resources: most results (default 100).")] int limit = 100,
        [Description("For references and resources: results to skip (default 0).")] int offset = 0,
        [Description("For style: " + StyleTools.BaselineParameter)] string baseline = "all",
        [Description("For style: " + StyleTools.RuleIdParameter)] string? ruleId = null,
        [Description("For style: " + StyleTools.ClassPrefixParameter)] string? classPrefix = null,
        [Description("For style: " + StyleTools.SummaryParameter)] bool summary = false,
        [Description(ReplyBudget.Parameter + " Every check in the reply shares it, in the order style, spelling " +
                     "and its suggestions, references, resources; each gets at least 2000.")] int? maxCharacters = null,
        CancellationToken cancellationToken = default)
    {
        var targets = new[] { classId, libraryId, source }.Count(t => !string.IsNullOrWhiteSpace(t));
        if (targets > 1)
            return new ToolError("Give one of classId, libraryId or source, not several.");
        var wanted = (checks is { Count: > 0 } ? checks : ["style"])
            .Select(c => c.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.FirstOrDefault(c => !Checks.Contains(c)) is { } unknown)
            return new ToolError($"'{unknown}' is not a check. Checks: {string.Join(", ", Checks)}.");
        if (StyleTools.BaselineView(baseline).Error is { } badView)
            return badView;

        var hasClass = !string.IsNullOrWhiteSpace(classId);
        var hasSource = !string.IsNullOrWhiteSpace(source);

        object? style = null, spelling = null, references = null, resources = null;
        IReadOnlyList<SpellSuggestionsResult>? suggestions = null;
        // One budget for the whole reply, spent in the order the parts come: style, spelling, its
        // suggestions, references, resources. Each part gets what those before it left, and at least
        // MinCharacters, so a part is never empty for want of room. A style and spelling check of a library
        // was 102,193 characters, the two halves each near the client's limit.
        var budget = ReplyBudget.Of(maxCharacters);
        var used = 0;
        int Left() => Math.Max(budget - used, ReplyBudget.MinCharacters);
        void Spend<T>(IReadOnlyList<T> items) => used += ReplyBudget.SizeOf(items);

        var query = new FindingQuery(ruleId, classPrefix, summary, budget);
        if (wanted.Contains("style"))
        {
            style = hasClass ? _style.CheckClass(classId!, settings, baseline, query)
                : hasSource ? _style.CheckStyle(source!, settings, query)
                : await _style.CheckLibrary(libraryId, settings, baseline, query, cancellationToken);
            if (style is CheckResult checkedStyle)
                Spend(checkedStyle.Findings);
        }
        // Between the checks too: each one is whole, and a cancelled call has no one to answer.
        if (wanted.Contains("spelling"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The call's languages reach the spelling check as they reach the style rules (B529).
            var languages = settings?.SpellCheckLanguages;
            spelling = hasClass || hasSource
                ? _spelling.SpellCheck(classId, source, languages)
                : _spelling.SpellCheckLibrary(libraryId, languages);
            if (spelling is SpellCheckResult spelt)
            {
                var left = Left();
                var shown = ReplyBudget.Take(spelt.Findings, left);
                if (shown.Count < spelt.Findings.Count)
                    spelt = spelt with
                    {
                        Findings = shown,
                        Truncated = true,
                        Note = string.Join(" ", new[] { spelt.Note,
                            ReplyBudget.CutNote(shown.Count, spelt.Findings.Count, left, hasClass || hasSource
                                ? "Mend these and check again for the rest."
                                : "Check one class at a time for the rest.") }.OfType<string>()),
                    };
                spelling = spelt;
                Spend(spelt.Findings);

                // Suggestions for the words shown only, and no more of them than there is room for.
                var suggested = Suggest(spelt, languages);
                suggestions = ReplyBudget.Take(suggested, Left());
                Spend(suggestions);
            }
        }
        if (wanted.Contains("references"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            references = hasSource
                ? new ToolError("References are checked in loaded classes, not in source text; give classId or libraryId.")
                : _views.ValidateClassReferences(classId, libraryId, limit, offset);
            if (references is ReferenceValidationResult checkedReferences)
            {
                var left = Left();
                var shown = ReplyBudget.Take(checkedReferences.Unresolved, left);
                if (shown.Count < checkedReferences.Unresolved.Count)
                    references = checkedReferences with
                    {
                        Unresolved = shown,
                        Count = shown.Count,
                        Note = string.Join(" ", new[] { checkedReferences.Note, ReplyBudget.CutNote(shown.Count,
                            checkedReferences.Unresolved.Count, left,
                            $"The next page starts at offset {checkedReferences.Offset + shown.Count}.") }.OfType<string>()),
                    };
                Spend(shown);
            }
        }
        if (wanted.Contains("resources"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The target is checked before the analysis, which can be slow, so a refusal costs nothing.
            resources = hasSource
                ? new ToolError("Resources are checked in loaded classes, not in source text; give classId or libraryId.")
                : _resources.Scope(classId, libraryId).Refused
                  ?? await AnalyseFirstAsync(cancellationToken)
                  ?? _resources.ResourceWarningsOf(classId, libraryId, limit, offset);
            if (resources is ResourceWarningsResult checkedResources)
            {
                var left = Left();
                var shown = ReplyBudget.Take(checkedResources.Warnings, left);
                if (shown.Count < checkedResources.Warnings.Count)
                    resources = checkedResources with
                    {
                        Warnings = shown,
                        Count = shown.Count,
                        Note = ReplyBudget.CutNote(shown.Count, checkedResources.Warnings.Count, left,
                            $"The next page starts at offset {checkedResources.Offset + shown.Count}."),
                    };
            }
        }

        return new CheckFacadeResult(style, spelling, suggestions, references, resources);
    }

    // Suggestions for each word flagged, so fixing one needs no call per word - judged with the
    // repository of the first class that flagged it, whose languages and accepted words flagged it.
    private IReadOnlyList<SpellSuggestionsResult> Suggest(SpellCheckResult result, IReadOnlyList<string>? languages) =>
        result.Findings
            .Select(f => (Word: SpellingMessage.WordFrom(f.Summary), ClassId: f.ModelName))
            .Where(f => f.Word is not null)
            .DistinctBy(f => f.Word, StringComparer.Ordinal)
            .Take(MaxSuggestedWords)
            .Select(f => _spelling.SuggestionsForFinding(f.Word!, f.ClassId, languages))
            .ToList();

    [McpServerTool(Name = "mlqt_dependencies", ReadOnly = true, OpenWorld = false)]
    [Description("What uses what among the loaded Modelica classes. Give one target. classIds with direction " +
                 "'uses' (what each class refers to) or 'used_by' (what refers to it); transitive=true with " +
                 "'used_by' is everything affected by changing them, through every level. repositoryId: the " +
                 "classes a working copy's changes touch (against revision if given), or with transitive=true " +
                 "everything those changes affect. resourcePath: the classes that refer to a file. It runs the " +
                 "dependency analysis first when the session has not.")]
    public async Task<object> Dependencies(
        [Description("Optional: classes by full id.")] IReadOnlyList<string>? classIds = null,
        [Description("For classIds: 'uses' (default) or 'used_by'.")] string direction = "uses",
        [Description("Follow every level, for 'used_by' and for repositoryId. Default false.")] bool transitive = false,
        [Description("Optional: a repository by name or id, for its working copy's changes.")] string? repositoryId = null,
        [Description("For repositoryId: compare against this revision instead of the working copy's base.")]
        string? revision = null,
        [Description("Optional: a file's resolved path, for the classes that refer to it.")] string? resourcePath = null,
        [Description("For transitive answers: most classes (default 100).")] int limit = 100,
        [Description("For transitive answers: classes to skip (default 0).")] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var hasClasses = classIds is { Count: > 0 };
        var targets = (hasClasses ? 1 : 0) + (string.IsNullOrWhiteSpace(repositoryId) ? 0 : 1) +
                      (string.IsNullOrWhiteSpace(resourcePath) ? 0 : 1);
        if (targets != 1)
            return new ToolError("Give exactly one target: classIds, repositoryId or resourcePath.");
        var way = direction?.Trim().ToLowerInvariant();
        if (way is not ("uses" or "used_by"))
            return new ToolError($"direction must be 'uses' or 'used_by', not '{direction}'.");
        if (hasClasses && transitive && way == "uses")
            return new ToolError("transitive is for 'used_by': what changing these classes affects. For what a " +
                                 "class uses, ask with direction 'uses' for each level.");

        if (await AnalyseFirstAsync(cancellationToken) is { } notAnalysed)
            return notAnalysed;

        if (!string.IsNullOrWhiteSpace(resourcePath))
            return _resources.FindResourceUsages(resourcePath);
        if (!string.IsNullOrWhiteSpace(repositoryId))
            return transitive
                ? _vcs.AnalyzeChangeImpact(repositoryId, revision, limit, offset)
                : _vcs.GetChangedClasses(repositoryId, revision);
        if (transitive)
            return _dependencies.AnalyzeImpact([.. classIds!], limit, offset);
        return new DependenciesFacadeResult(way, classIds!
            .Select(id => new ClassDependencies(id, way == "uses" ? _dependencies.GetDependencies(id) : _dependencies.FindUsages(id)))
            .ToList());
    }

    /// <summary>Runs what the session lacks of the dependency and resource analysis; null once both have
    /// run, else its error.</summary>
    private Task<ToolError?> AnalyseFirstAsync(CancellationToken cancellationToken) =>
        _dependencies.EnsureAnalyzedAsync(cancellationToken);
}
