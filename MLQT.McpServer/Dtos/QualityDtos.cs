using System.ComponentModel;
using ModelicaGraph;
using ModelicaParser.StyleRules;

namespace MLQT.McpServer.Dtos;

/// <summary>
/// The set of style/spell rules to apply, exposed as a flat object of on/off toggles plus the
/// spell-check dictionary languages.
///
/// <para><b>Every toggle is optional.</b> A rule you do not mention is left exactly as it was when
/// saving with <c>mlqt_style_settings</c> — so enabling one rule does not switch off the rest — and
/// counts as off for a one-off run through a check tool, which starts from a blank settings object.
/// Read the current values with <c>mlqt_style_settings</c>, change what you want, and pass back
/// either the whole object or just the keys you are changing.</para>
///
/// <para>The nested naming-convention configuration is not exposed here and is preserved untouched
/// when you save.</para>
/// </summary>
public sealed class StyleSettingsInput
{
    public bool? ImportStatementsFirst { get; set; }
    public bool? ComponentsBeforeClasses { get; set; }
    public bool? DeclarationOrder { get; set; }
    public bool? OneOfEachSection { get; set; }
    public bool? DontMixEquationAndAlgorithm { get; set; }
    public bool? DontMixConnections { get; set; }
    public bool? InitialEQAlgoFirst { get; set; }
    public bool? InitialEQAlgoLast { get; set; }
    public bool? ClassHasDescription { get; set; }
    public bool? ClassHasDocumentationInfo { get; set; }
    public bool? ClassHasDocumentationRevisions { get; set; }
    public bool? ClassHasIcon { get; set; }
    public bool? ParameterHasDescription { get; set; }
    public bool? ConstantHasDescription { get; set; }
    public bool? FollowNamingConvention { get; set; }
    public bool? SpellCheckDescription { get; set; }
    public bool? SpellCheckDocumentation { get; set; }
    /// <summary>The name is older than this server and is kept because it is what each repository's
    /// .mlqt/settings.json stores; the description is what stops an agent reading it as a type check.</summary>
    [Description("Checks modelica:// links to classes, written in strings such as Documentation HTML, and reports " +
                 "each one naming a class MLQT can tell is not there; a link into a library that is not loaded is " +
                 "not reported. It does NOT check type references: a component " +
                 "type or extends base that does not resolve (e.g. a misspelt 'Modelica.Blocks.Sources.Sinee') " +
                 "is found by mlqt_check's references check, which checks a whole library in one call.")]
    public bool? ValidateModelReferences { get; set; }

    // Wave-1 analyses (Phase 6). Structure/uses/unused-class are graph analyses; they only produce
    // findings from mlqt_check after mlqt_dependencies has run (except package.order).
    public bool? CheckDuplicateDeclarations { get; set; }
    public bool? CheckDuplicateImports { get; set; }
    public bool? CheckMissingUnits { get; set; }
    public bool? CheckUnusedImports { get; set; }
    public bool? CheckPackageOrder { get; set; }
    public bool? CheckSingleFilePackage { get; set; }
    public bool? CheckWithinClause { get; set; }
    public bool? CheckUsesUndeclared { get; set; }
    public bool? CheckUsesDeclaredUnused { get; set; }
    public bool? CheckUnusedClass { get; set; }
    public bool? CheckUnusedPublicClass { get; set; }
    public bool? CheckShadowing { get; set; }
    public bool? CheckUnusedMembers { get; set; }

    [Description("Reports each name used where nothing of that name is declared: variables, called functions, " +
                 "types, bases, imports, members after a dot and modification targets. Only reports what cannot be " +
                 "declared anywhere, so a base or library that is not loaded silences it rather than causing findings.")]
    public bool? CheckUndeclaredNames { get; set; }
    [Description("Reports code that parses only because MLQT also accepts what Dymola accepts beyond the Modelica 3.7 " +
                 "grammar, such as a class annotation before the elements, ':=' in a modification, or an escape MLS does not define.")]
    public bool? CheckGrammarConformance { get; set; }
    [Description("Reports a file or directory the code refers to that does not exist: loadResource, modelica:// URIs, " +
                 "loadSelector parameters, external Include headers and Include/Library/Source directory annotations. " +
                 "A reference into a library that is not loaded is never reported.")]
    public bool? CheckMissingResources { get; set; }
    [Description("Reports a resource referred to by an absolute file-system path rather than a modelica:// URI or a " +
                 "relative path, since it exists only on the machine it was written on.")]
    public bool? CheckAbsoluteResourcePaths { get; set; }
    [Description("Reports packages under the same parent that depend on each other in a cycle - Components " +
                 "using Interfaces while Interfaces uses Components - with one route round it and the class " +
                 "that makes each step. Classes referring to each other are not reported.")]
    public bool? CheckDependencyCycles { get; set; }
    [Description("Reports a connect joining two connectors of different structure - a Pin to a HeatPort, or members " +
                 "that differ - only where both ports resolve and neither connector is encrypted, expandable or replaceable.")]
    public bool? CheckIncompatibleConnections { get; set; }
    [Description("Reports the same two ports connected twice in a class, either way round, under the same for/if/when branches.")]
    public bool? CheckDuplicateConnections { get; set; }
    [Description("Reports a connect argument that reaches further into a component than m.c - " +
                 "connect(b.y, aero.controlBus.driverBus.x) - which MLS §9.1 forbids and Dymola refuses.")]
    public bool? CheckDeepConnectorReferences { get; set; }
    [Description("Reports a use of a class its library marks obsolete (annotation(obsolete=...)), or of one inside " +
                 "an obsolete package, quoting the library's message. Uses from inside an obsolete class are not reported.")]
    public bool? CheckObsoleteClasses { get; set; }
    [Description("Reports a connection line drawn through a component it does not connect to - judged by what the " +
                 "icon draws; a component MLQT cannot see is not judged. The layout view's routeFaults is the same report.")]
    public bool? CheckLinesThroughComponents { get; set; }
    [Description("Reports a connection line drawn along the line of a connection it is not joined to, a base class's included.")]
    public bool? CheckLinesAlongOtherLines { get; set; }
    [Description("Reports a connection line whose end is more than one unit off the connector it connects, as drawn.")]
    public bool? CheckLineEndsOffConnectors { get; set; }
    [Description("Reports a connection line segment that is neither horizontal nor vertical.")]
    public bool? CheckDiagonalLines { get; set; }
    [Description("Reports a component placed beyond the diagram's coordinate system. A connector of the class is not judged.")]
    public bool? CheckComponentsOutsideDiagram { get; set; }
    [Description("Reports two components placed over each other on the diagram, one a base class places included.")]
    public bool? CheckComponentOverlaps { get; set; }
    [Description("For checkLinesAlongOtherLines: true accepts lines to different signals of one expandable bus " +
                 "sharing their last stretch into it, a house style; false, the default, reports them, each signal " +
                 "being its own connection. A shared run anywhere else is reported either way. Leave out to keep it.")]
    public bool? BusLinesMayGather { get; set; }

    [Description("The tools whose own built-in functions and flags checkUndeclaredNames accepts as declared: " +
                 "\"Dymola\" (classDirectory(), Advanced.* and Hidden.* flags, Dymola_AST_*), \"OpenModelica\" " +
                 "(the OpenModelica package), both, or [] for neither, which is the default. Leave out to keep the current list.")]
    public IReadOnlyList<string>? AcceptedToolBuiltIns { get; set; }

    /// <summary>Spell-check dictionary language codes, e.g. ["en_US", "en_GB"]. Bundled codes are
    /// en_US and en_GB; other codes must have been imported as Hunspell dictionaries. When null or
    /// empty on save, the existing languages are kept.</summary>
    [Description("Spell-check dictionaries by code: \"en_GB\" (British English), \"en_US\" (American), or " +
                 "both, the default. Another language must have been imported as a Hunspell dictionary. A code " +
                 "that matches no dictionary is refused rather than saved.")]
    public IReadOnlyList<string>? SpellCheckLanguages { get; set; }

    /// <summary>
    /// One toggle, bound to the rule it sets. <see cref="ApplyTo"/> and <see cref="From"/> both walk
    /// this list rather than repeating the property names, so a rule cannot be readable and not
    /// writable (or the reverse), and <c>StyleSettingsCoverageTests</c> holds the list to
    /// <see cref="RuleCatalog.Configurable"/> — a rule added to the catalog with no entry here would
    /// otherwise be documented, gateable from CI and invisible to an agent, with nothing failing.
    /// </summary>
    private sealed record Toggle(
        string RuleId, Func<StyleSettingsInput, bool?> Read, Action<StyleSettingsInput, bool> Write);

    private static readonly Toggle[] _toggles =
    [
        new(RuleIds.ImportStatementsFirst, i => i.ImportStatementsFirst, (i, v) => i.ImportStatementsFirst = v),
        new(RuleIds.ComponentsBeforeClasses, i => i.ComponentsBeforeClasses, (i, v) => i.ComponentsBeforeClasses = v),
        new(RuleIds.DeclarationOrder, i => i.DeclarationOrder, (i, v) => i.DeclarationOrder = v),
        new(RuleIds.OneOfEachSection, i => i.OneOfEachSection, (i, v) => i.OneOfEachSection = v),
        new(RuleIds.DontMixEquationAndAlgorithm, i => i.DontMixEquationAndAlgorithm, (i, v) => i.DontMixEquationAndAlgorithm = v),
        new(RuleIds.DontMixConnections, i => i.DontMixConnections, (i, v) => i.DontMixConnections = v),
        new(RuleIds.InitialEqAlgoFirst, i => i.InitialEQAlgoFirst, (i, v) => i.InitialEQAlgoFirst = v),
        new(RuleIds.InitialEqAlgoLast, i => i.InitialEQAlgoLast, (i, v) => i.InitialEQAlgoLast = v),
        new(RuleIds.ClassDescription, i => i.ClassHasDescription, (i, v) => i.ClassHasDescription = v),
        new(RuleIds.ClassDocumentationInfo, i => i.ClassHasDocumentationInfo, (i, v) => i.ClassHasDocumentationInfo = v),
        new(RuleIds.ClassDocumentationRevisions, i => i.ClassHasDocumentationRevisions, (i, v) => i.ClassHasDocumentationRevisions = v),
        new(RuleIds.ClassIcon, i => i.ClassHasIcon, (i, v) => i.ClassHasIcon = v),
        new(RuleIds.ParameterDescription, i => i.ParameterHasDescription, (i, v) => i.ParameterHasDescription = v),
        new(RuleIds.ConstantDescription, i => i.ConstantHasDescription, (i, v) => i.ConstantHasDescription = v),
        new(RuleIds.NamingConvention, i => i.FollowNamingConvention, (i, v) => i.FollowNamingConvention = v),
        new(RuleIds.SpellingDescription, i => i.SpellCheckDescription, (i, v) => i.SpellCheckDescription = v),
        new(RuleIds.SpellingDocumentation, i => i.SpellCheckDocumentation, (i, v) => i.SpellCheckDocumentation = v),
        new(RuleIds.ModelReferences, i => i.ValidateModelReferences, (i, v) => i.ValidateModelReferences = v),
        new(RuleIds.DuplicateDeclaration, i => i.CheckDuplicateDeclarations, (i, v) => i.CheckDuplicateDeclarations = v),
        new(RuleIds.DuplicateImport, i => i.CheckDuplicateImports, (i, v) => i.CheckDuplicateImports = v),
        new(RuleIds.MissingUnit, i => i.CheckMissingUnits, (i, v) => i.CheckMissingUnits = v),
        new(RuleIds.UnusedImport, i => i.CheckUnusedImports, (i, v) => i.CheckUnusedImports = v),
        new(RuleIds.PackageOrder, i => i.CheckPackageOrder, (i, v) => i.CheckPackageOrder = v),
        new(RuleIds.SingleFilePackage, i => i.CheckSingleFilePackage, (i, v) => i.CheckSingleFilePackage = v),
        new(RuleIds.WithinClause, i => i.CheckWithinClause, (i, v) => i.CheckWithinClause = v),
        new(RuleIds.UsesUndeclared, i => i.CheckUsesUndeclared, (i, v) => i.CheckUsesUndeclared = v),
        new(RuleIds.UsesDeclaredUnused, i => i.CheckUsesDeclaredUnused, (i, v) => i.CheckUsesDeclaredUnused = v),
        new(RuleIds.UnusedClass, i => i.CheckUnusedClass, (i, v) => i.CheckUnusedClass = v),
        new(RuleIds.UnusedPublicClass, i => i.CheckUnusedPublicClass, (i, v) => i.CheckUnusedPublicClass = v),
        new(RuleIds.ShadowingInheritedMember, i => i.CheckShadowing, (i, v) => i.CheckShadowing = v),
        new(RuleIds.UnusedMember, i => i.CheckUnusedMembers, (i, v) => i.CheckUnusedMembers = v),
        new(RuleIds.UndeclaredName, i => i.CheckUndeclaredNames, (i, v) => i.CheckUndeclaredNames = v),
        new(RuleIds.GrammarConformance, i => i.CheckGrammarConformance, (i, v) => i.CheckGrammarConformance = v),
        new(RuleIds.MissingResource, i => i.CheckMissingResources, (i, v) => i.CheckMissingResources = v),
        new(RuleIds.AbsoluteResourcePath, i => i.CheckAbsoluteResourcePaths, (i, v) => i.CheckAbsoluteResourcePaths = v),
        new(RuleIds.DependencyCycle, i => i.CheckDependencyCycles, (i, v) => i.CheckDependencyCycles = v),
        new(RuleIds.IncompatibleConnection, i => i.CheckIncompatibleConnections, (i, v) => i.CheckIncompatibleConnections = v),
        new(RuleIds.DuplicateConnection, i => i.CheckDuplicateConnections, (i, v) => i.CheckDuplicateConnections = v),
        new(RuleIds.DeepConnectorReference, i => i.CheckDeepConnectorReferences, (i, v) => i.CheckDeepConnectorReferences = v),
        new(RuleIds.ObsoleteClass, i => i.CheckObsoleteClasses, (i, v) => i.CheckObsoleteClasses = v),
        new(RuleIds.LineThroughComponent, i => i.CheckLinesThroughComponents, (i, v) => i.CheckLinesThroughComponents = v),
        new(RuleIds.LineAlongAnotherLine, i => i.CheckLinesAlongOtherLines, (i, v) => i.CheckLinesAlongOtherLines = v),
        new(RuleIds.LineEndOffConnector, i => i.CheckLineEndsOffConnectors, (i, v) => i.CheckLineEndsOffConnectors = v),
        new(RuleIds.DiagonalLine, i => i.CheckDiagonalLines, (i, v) => i.CheckDiagonalLines = v),
        new(RuleIds.ComponentOutsideDiagram, i => i.CheckComponentsOutsideDiagram, (i, v) => i.CheckComponentsOutsideDiagram = v),
        new(RuleIds.ComponentOverlap, i => i.CheckComponentOverlaps, (i, v) => i.CheckComponentOverlaps = v),
    ];

    /// <summary>The rules this input can set, for the test that holds it to <see cref="RuleCatalog"/>.</summary>
    public static IReadOnlyList<string> SettableRuleIds { get; } = _toggles.Select(t => t.RuleId).ToList();

    /// <summary>
    /// Copies the toggles that were supplied onto an existing settings object, leaving everything
    /// else — the rules not mentioned, the naming convention, SVN branch dirs, excluded models,
    /// commit rules — untouched. This is the merge used when persisting.
    ///
    /// <para>A null toggle means "not mentioned", not "off". This is load-bearing: the settings
    /// object here is a repository's own, read from and written back to a committed
    /// <c>.mlqt/settings.json</c>, so treating an absent key as <c>false</c> turned enabling one rule
    /// into switching off every other one.</para>
    /// </summary>
    public void ApplyTo(StyleCheckingSettings s)
    {
        foreach (var toggle in _toggles)
        {
            if (toggle.Read(this) is { } enabled)
                s.SetRuleEnabled(toggle.RuleId, enabled);
        }

        if (SpellCheckLanguages is { Count: > 0 })
            s.SpellCheckLanguages = SpellCheckLanguages.ToList();

        // Empty is a value here - "accept no tool's built-ins" - so only null leaves it alone.
        if (AcceptedToolBuiltIns is not null)
            s.AcceptedToolBuiltIns = AcceptedToolBuiltIns.ToList();

        if (BusLinesMayGather is { } gather)
            s.BusLinesMayGather = gather;
    }

    /// <summary>A fresh, full settings object from this input (default naming/SVN config). Rules the
    /// input does not mention stay off, which is what a one-off check of an explicit rule set means —
    /// <b>including a rule that is on by default</b>. <c>new StyleCheckingSettings()</c> stopped meaning
    /// "nothing on" when B241 made <c>SingleFilePackage</c> default-on, and every explicit rule set then
    /// ran it as well (B322); <see cref="StyleCheckingSettings.NothingEnabled"/> is what says it.</summary>
    public StyleCheckingSettings ToSettings()
    {
        var s = StyleCheckingSettings.NothingEnabled();
        ApplyTo(s);
        return s;
    }

    /// <summary>
    /// The settings as an input object, every toggle populated.
    ///
    /// <para>A rule reports whether it is <em>switched on</em>, not whether it would currently run:
    /// the ordering rules are inert while <c>OneOfEachSection</c> is off, and reporting those as
    /// <c>false</c> would mean a read-modify-write round trip through <c>mlqt_style_settings</c>
    /// silently discarded them. Same distinction, and the same reason, as the settings dialog's —
    /// see <see cref="StyleCheckingSettings.IsRuleSwitchedOn"/>.</para>
    /// </summary>
    public static StyleSettingsInput From(StyleCheckingSettings s)
    {
        var input = new StyleSettingsInput
        {
            SpellCheckLanguages = s.SpellCheckLanguages?.ToList(),
            AcceptedToolBuiltIns = s.AcceptedToolBuiltIns.ToList(),
            BusLinesMayGather = s.BusLinesMayGather,
        };

        foreach (var toggle in _toggles)
            toggle.Write(input, s.IsRuleSwitchedOn(toggle.RuleId));

        return input;
    }
}

/// <param name="AcceptedSpellings">The words the repository's spell check accepts everywhere in it, from
/// its <c>.mlqt/dictionary.txt</c> - empty with no repository, which has no such list.</param>
/// <param name="Note">With no repository loaded, that these are the built-in defaults and not the
/// repository's settings - an agent after a restart took them for its own, which they look like.</param>
public sealed record StyleSettingsResult(
    string? RepositoryId,
    string? Repository,
    string Source,
    string? Note,
    StyleSettingsInput Settings,
    IReadOnlyList<string> AcceptedSpellings);

/// <param name="Persisted">Whether the settings were written to <c>.mlqt/settings.json</c>; null when the
/// call changed only spellings, and wrote no settings.</param>
/// <param name="Path">The settings file written, or null when none was.</param>
/// <param name="AcceptedSpellings">The repository's accepted words once the change is made.</param>
/// <param name="DictionaryPath">Where they are kept: the committed <c>.mlqt/dictionary.txt</c>.</param>
public sealed record SetStyleSettingsResult(
    string RepositoryId,
    string Repository,
    bool? Persisted,
    string? Path,
    string? Note,
    StyleSettingsInput Settings,
    IReadOnlyList<string> AcceptedSpellings,
    string DictionaryPath);

/// <summary>
/// One finding of a check. <see cref="Status"/> is where it stands against the repository's committed
/// baseline - <c>New</c>, <c>TouchedDebt</c> (accepted debt in a class the working copy changed) or
/// <c>AcceptedDebt</c> - and null when there is no baseline to compare it with.
/// </summary>
public sealed record StyleFindingDto(
    string ModelName,
    string Severity,
    int Line,
    string Summary,
    string Details,
    string Source,
    string? RuleId = null,
    string? Status = null);

/// <summary>
/// A check's findings. With a baseline, <see cref="FindingCount"/> and <see cref="Findings"/> are the
/// ones the requested view shows - the whole count is in <see cref="Baseline"/> - and
/// <see cref="BaselineWarnings"/> says what makes the statuses less than they look: a baseline that
/// could not be read, or one taken with different rules.
/// </summary>
/// <param name="Note">Set when some findings are layout rules the formatter fixes, on classes whose
/// writes are not formatted - so mlqt_format, not a hand edit, is what fixes them.</param>
/// <param name="Counts">With summary=true: the findings counted by rule and by class, in place of the
/// findings themselves.</param>
public sealed record CheckResult(
    int ModelsChecked,
    int FindingCount,
    IReadOnlyList<StyleFindingDto> Findings,
    bool Truncated,
    BaselineSummary? Baseline = null,
    IReadOnlyList<string>? BaselineWarnings = null,
    string? Note = null,
    FindingCounts? Counts = null);

/// <summary>Findings counted by rule id and by class, most first: what a library-wide check is worth
/// reading before any one finding.</summary>
/// <param name="ClassesNotShown">Classes with findings left out of <c>ByClass</c> to keep the reply to its
/// character budget - those with the fewest; narrow with classPrefix to see them.</param>
public sealed record FindingCounts(
    IReadOnlyList<FindingTally> ByRule,
    IReadOnlyList<FindingTally> ByClass,
    int ClassesNotShown = 0);

/// <summary>One rule id or class, and how many findings it has.</summary>
public sealed record FindingTally(string Name, int Count);

/// <summary>
/// Every finding of a check counted by where it stands against the baseline, and how many the view
/// asked for left out - of the findings a ruleId and classPrefix kept, where the call gave them, as
/// findingCount is. <see cref="Unclassified"/> are findings of classes whose repository has no
/// baseline, which every view shows. Null on a result when no loaded repository has a baseline.
/// </summary>
public sealed record BaselineSummary(
    int New,
    int TouchedDebt,
    int AcceptedDebt,
    int Unclassified,
    int NotShown);

/// <summary>
/// One finding, with both line numbers it has. <see cref="Line"/> is the line in
/// <see cref="FilePath"/> — the pair to use when editing the file. <see cref="ModelLine"/> is the
/// same finding's line within the class's own source, annotations included - the numbering
/// mlqt_get_class's source view has only with includeAnnotations=true.
///
/// <para>They are separate fields because they are different numbers: a class nested a thousand
/// lines down a <c>package.mo</c> has findings whose two lines are a thousand apart. The names match
/// the CLI's JSON report (<c>Line</c>, <c>ModelLine</c>, <c>File</c>) so the two surfaces cannot be
/// read as meaning different things.</para>
///
/// <para><see cref="Status"/> is the same classification as <see cref="StyleFindingDto.Status"/>.</para>
/// </summary>
public sealed record FindingItem(
    string ModelId,
    string Category,
    string Severity,
    int Line,
    int ModelLine,
    string Summary,
    string Details,
    string Source,
    string? FilePath,
    string? RuleId = null,
    string? Status = null);

/// <param name="Note">As <see cref="CheckResult.Note"/>, over every finding the filters kept.</param>
/// <param name="Counts">As <see cref="CheckResult.Counts"/>.</param>
public sealed record FindingsResult(
    int Total,
    int Offset,
    int Count,
    IReadOnlyList<FindingItem> Items,
    IReadOnlyList<string>? BaselineWarnings = null,
    string? Note = null,
    FindingCounts? Counts = null);

/// <param name="Note">That no layout option was on, so the format reordered nothing; null otherwise.</param>
public sealed record FormatCodeResult(
    string Source,
    string? Note = null);

/// <param name="Note">As <see cref="FormatCodeResult.Note"/>.</param>
public sealed record FormatClassResult(
    string Id,
    bool PreviewOnly,
    bool Changed,
    string? FilePath,
    string Source,
    string? Note = null);

public sealed record SpellSuggestionsResult(
    string Word,
    bool IsCorrect,
    IReadOnlyList<string> Suggestions,
    string? Note = null);

/// <summary>
/// The misspellings found, plus a note when this machine has no dictionary for a language the
/// settings ask for — in which case the results are not the ones the settings describe. The CLI
/// warns about the same gap on stderr; an agent gets it here.
/// <para><see cref="Findings"/> holds at most as many as a style check shows; <see cref="FindingCount"/>
/// is how many there were, and <see cref="Truncated"/> says some were left out. A library's spelling
/// is not recorded, so mlqt_list_findings cannot page it: check one class for the rest.</para>
/// </summary>
public sealed record SpellCheckResult(
    IReadOnlyList<StyleFindingDto> Findings,
    string? Note = null,
    int FindingCount = 0,
    bool Truncated = false);

public sealed record UpdateClassSourceResult(
    string ClassId,
    string? FilePath,
    bool PreviewOnly,
    bool Changed,
    int AffectedModelCount,
    string? NewFileContent);

public sealed record CreateClassResult(
    string NewClassId,
    string FilePath,
    string Storage,
    bool PreviewOnly,
    bool Created,
    string? NewFileContent,
    string? ListedInPackageOrder = null);

public sealed record DeleteClassResult(
    string DeletedClassId,
    string FilePath,
    string Storage,
    bool PreviewOnly,
    bool Deleted,
    bool DependenciesChecked,
    IReadOnlyList<string> DanglingReferences,
    string? Note);

public sealed record MoveClassResult(
    string OldClassId,
    string NewClassId,
    string Storage,
    bool PreviewOnly,
    bool Moved,
    int ReferencesRequalified,
    int FilesChanged,
    IReadOnlyList<string> BrokenReferencesInMovedClass,
    string Note);

public sealed record StructureEditResult(
    string ClassId,
    string FilePath,
    bool PreviewOnly,
    bool Changed,
    int AffectedModelCount,
    string? NewFileContent,
    string? Note);

public sealed record RenameFileChange(
    string FilePath,
    int Replacements,
    string? NewContent);

/// <summary>What mlqt_refactor_class's rename_component changed, or would change.</summary>
public sealed record RenameComponentResult(
    string ClassId,
    string OldName,
    string NewName,
    bool PreviewOnly,
    bool Changed,
    int FilesChanged,
    int TotalReplacements,
    IReadOnlyList<RenameFileChange> Changes,
    string Note);

public sealed record RenameClassResult(
    string OldClassId,
    string NewClassId,
    bool PreviewOnly,
    bool Changed,
    int FilesChanged,
    int TotalReplacements,
    IReadOnlyList<RenameFileChange> Changes,
    string Note);

public sealed record CorrectSpellingResult(
    string ClassId,
    string? FilePath,
    int Replacements,
    bool Changed,
    bool PreviewOnly,
    string? Source);
