using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;
using ModelicaParser.StyleRules;
using ModelicaParser.Visitors;

namespace ModelicaGraph;

public class StyleCheckingSettings
{
    /// <summary>
    /// The form <c>.mlqt/settings.json</c> is written in: indented, with line feeds whatever the
    /// platform, since the file is committed and read on both. Its contract is compiled in
    /// (<see cref="ModelicaGraphJson"/>), so an obfuscated build writes the same names (B502).
    /// </summary>
    private static readonly JsonSerializerOptions SettingsFileOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        TypeInfoResolver = ModelicaGraphJson.Contracts,
    };

    /// <summary>These settings as <c>.mlqt/settings.json</c> holds them.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, SettingsFileOptions);

    /// <summary>
    /// Settings read from the text of a <c>.mlqt/settings.json</c>, or null when the text is the JSON
    /// literal <c>null</c>. Throws <see cref="JsonException"/> on text that is not settings.
    /// </summary>
    public static StyleCheckingSettings? FromJson(string json) =>
        JsonSerializer.Deserialize<StyleCheckingSettings>(json, SettingsFileOptions);

    // Commit message requirements
    public bool CommitRequiresIssueNumber { get; set; } = false;
    public bool IssueNumberAtEnd { get; set; } = false;

    // Code formatting settings (formatter flags — NOT style-check rules; consumed by ModelicaRenderer)
    public bool ApplyFormattingRules { get; set; } = false;

    // ---------------------------------------------------------------------------------------------
    // Per-rule severity map (the source of truth for rule enablement/severity).
    //
    // The named bool properties below are backward-compatible facades over this map: enabling a rule
    // stores its "when enabled" severity (see RuleCatalog), disabling removes it. A rule id absent
    // from the map is disabled, matching the historical default of `= false`.
    //
    // The map is serialized as the authoritative store (Phase 4). The bool facades are kept for
    // backward compatibility: an old `.mlqt/settings.json` (bools only) still loads, and the setters
    // populate the map. Reconciliation is order-independent — enabling a rule only sets its default
    // severity when the map has no entry yet, so an explicit `RuleSeverities` value (e.g. "Error")
    // is never clobbered by a bool facade regardless of JSON property order.
    // ---------------------------------------------------------------------------------------------
    // Populate (merge into) the existing dictionary on deserialize rather than replacing it, so
    // bool-derived entries and explicit map entries combine instead of one clobbering the other.
    //
    // Sorted, because this is written to .mlqt/settings.json and that file is committed. A plain
    // Dictionary enumerates in insertion order until a removal frees a slot, after which the order
    // depends on the sequence of rules the user happened to toggle — so saving a repository whose
    // settings had not changed still produced a diff, with every rule moved and nothing to review.
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public SortedDictionary<string, RuleSeverity> RuleSeverities { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Writes down what is currently implicit: every rule that is on by default and has no entry
    /// gets one, at the severity it is running with.
    ///
    /// <para><b>Called before a repository's settings are saved</b>, because that file is committed
    /// and read by people and by CI. A rule that is on because MLQT says so and is nowhere in the
    /// file is a gate nobody reviewing the repository can see, and it moves under them if a later
    /// version changes its mind about the default. Recording it makes the repository's own answer
    /// explicit and stops it changing by upgrade (B244).</para>
    ///
    /// <para>It only ever adds. A rule switched off is already written as <c>Off</c>, and an
    /// explicit severity is left exactly as it is.</para>
    ///
    /// <para>No rule is on by default since 2026-10-29, so it records nothing; it is kept because it
    /// is the public answer to "make this file the whole answer", and a default-on rule would need it
    /// again.</para>
    /// </summary>
    public void RecordDefaults()
    {
        foreach (var rule in RuleCatalog.Configurable.Where(d => d.EnabledByDefault))
            if (!RuleSeverities.ContainsKey(rule.Id))
                RuleSeverities[rule.Id] = SeverityFor(rule.Id);
    }

    /// <summary>
    /// Settings with <b>every</b> rule off, including any that is on by default.
    ///
    /// <para><c>new StyleCheckingSettings()</c> used to mean this and no longer does: a rule marked
    /// <see cref="RuleDefinition.EnabledByDefault"/> is on in a fresh object, which is the whole
    /// point of the flag. Anything that means "check nothing" — a caller asking for no rules, or a
    /// test whose subject is what happens when none are configured — has to say so, and this is
    /// where it says it.</para>
    /// </summary>
    public static StyleCheckingSettings NothingEnabled()
    {
        var settings = new StyleCheckingSettings();
        foreach (var rule in RuleCatalog.Configurable.Where(d => d.EnabledByDefault))
            settings.SetRuleEnabled(rule.Id, false);
        return settings;
    }

    /// <summary>
    /// The layout the formatter should write with, for these settings.
    ///
    /// <para>The one place the rule switches are translated into renderer options, so the app, the
    /// MCP server and the save path cannot disagree about what "formatted" means for a repository.
    /// <see cref="ApplyFormattingRules"/> is deliberately not consulted: it decides <em>whether</em>
    /// to reformat, which is the caller's question, not what the layout is.</para>
    /// </summary>
    public FormattingOptions ToFormattingOptions() => new(
        OneOfEachSection: OneOfEachSection,
        ImportsFirst: ImportStatementsFirst,
        ComponentsBeforeClasses: ComponentsBeforeClasses,
        DeclarationOrder: DeclarationOrder,
        // The two initial-section rules are mutually exclusive in the settings UI, so this reads
        // "last if the repository asked for last, otherwise first".
        InitialSectionsLast: InitialEQAlgoLast);

    /// <summary>
    /// Resolves the configured severity for a rule id (Off when disabled/absent).
    ///
    /// <para>A <b>governed</b> rule resolves through its governor instead of through its own entry
    /// (see <see cref="RuleDefinition.GovernedBy"/>): <c>MLQT.Style.ExtendsAtTop</c> is the
    /// "imports first, extends next" convention seen from the other end, and answers with whatever
    /// <c>MLQT.Style.ImportStatementsFirst</c> is set to. Before this, its own entry was consulted,
    /// always missing, and always Off — so the checker had to paper over the answer by falling back
    /// to the catalog default, and a settings file that set the id to <c>"Off"</c> was read, accepted,
    /// and ignored. See <see cref="IgnoredRuleKeys"/>, which is how that file gets told.</para>
    /// </summary>
    public RuleSeverity SeverityFor(string ruleId)
    {
        if (RuleCatalog.GovernorOf(ruleId) is { } governor)
            return SeverityFor(governor);

        // A rule whose prerequisite is off does nothing, so it reads as off rather than as enabled
        // and quietly inert. See RuleDefinition.RequiresRule: the ordering rules need
        // OneOfEachSection, because without it the formatter never reorders and they would report an
        // arrangement no one can reach by formatting.
        if (RuleCatalog.RequiredRuleFor(ruleId) is { } prerequisite && !IsRuleEnabled(prerequisite))
            return RuleSeverity.Off;

        // Absent means "not configured", which is off - for every rule since 2026-10-29. A rule
        // marked RuleDefinition.EnabledByDefault (none is now; SingleFilePackage was from B241) is
        // on when absent, and turned off by storing Off rather than removing the key, so an absent
        // key can be read as "never asked" either way.
        if (!RuleSeverities.TryGetValue(ruleId, out var stored))
            return RuleCatalog.IsEnabledByDefault(ruleId)
                ? RuleCatalog.DefaultSeverityFor(ruleId)
                : RuleSeverity.Off;

        if (stored == RuleSeverity.Off)
            return RuleSeverity.Off;

        // A layout rule the formatter maintains is not judged at a level somebody typed: it is a
        // warning while it is advice, and an error once the formatter is rewriting every class on save
        // to satisfy it, because a violation that survives that is not a matter of taste.
        return RuleCatalog.SeverityFollowsFormatter(ruleId)
            ? (ApplyFormattingRules ? RuleSeverity.Error : RuleSeverity.Warning)
            : stored;
    }

    /// <summary>
    /// Keys in <see cref="RuleSeverities"/> that are not doing what the file says, each with the
    /// reason: a rule governed by another, a diagnostic, an id no catalog rule matches (a typo, or a
    /// rule from a newer MLQT), or a rule sitting behind a prerequisite that is off.
    ///
    /// <para>A quality gate configured by a file nobody validates is a gate that can be switched off
    /// by a spelling mistake and never say so. The caller decides what to do about it — the CLI warns
    /// on stderr — but the answer is computed here so every surface asks the same question.</para>
    /// </summary>
    public IReadOnlyList<(string RuleId, string Reason)> IgnoredRuleKeys() =>
        RuleSeverities.Keys
            .Select(id => (RuleId: id, Reason: ReasonIgnored(id)))
            .Where(entry => entry.Reason is not null)
            .OrderBy(entry => entry.RuleId, StringComparer.Ordinal)
            .Select(entry => (entry.RuleId, entry.Reason!))
            .ToList();

    /// <summary>Why this key is not doing what it says, or null when it is.</summary>
    private string? ReasonIgnored(string ruleId)
    {
        if (RuleCatalog.GovernorOf(ruleId) is { } governor)
            return $"'{ruleId}' is governed by '{governor}' and has no setting of its own — set that instead";

        if (RuleIds.IsDiagnostic(ruleId))
            return $"'{ruleId}' is a diagnostic, not a rule: it is always reported and cannot be configured";

        if (!RuleCatalog.IsKnown(ruleId))
            return $"'{ruleId}' is not a known rule id — check the spelling against settings-reference.md";

        if (RuleCatalog.RequiredRuleFor(ruleId) is { } prerequisite && !IsRuleEnabled(prerequisite))
            return $"'{ruleId}' does nothing while '{prerequisite}' is off: the formatter only reorders " +
                   "a class when that rule is on, so this one would report an arrangement it cannot produce";

        return null;
    }

    /// <summary>
    /// Whether these settings would produce a different set of findings from <paramref name="other"/>
    /// — the question a settings dialog asks to decide whether Apply has to re-check.
    ///
    /// <para><b>Here rather than in the dialog</b>, next to the properties it has to keep up with.
    /// Written out there, it compared the severity map and three of the other fields and missed
    /// <see cref="ExcludedLibraries"/>, which the same dialog edits: adding a library to the excluded
    /// list saved the setting, raised nothing, and left its findings on the Code Review list and its
    /// classes in the coverage figures until the project was reloaded. The phase 6 note named this
    /// exact risk for rules — "miss the field and persistence/re-check silently break" — and solved it
    /// for rules by making the list data-driven; this is the same failure on a field that is not a
    /// rule.</para>
    ///
    /// <para>What is deliberately <em>not</em> compared: the commit-message policy and the SVN branch
    /// directory names, neither of which any rule reads. <c>StyleCheckingSettingsComparisonTests</c>
    /// holds every persisted property to one list or the other, so a new one cannot be added to
    /// neither.</para>
    /// </summary>
    public bool ChecksDifferFrom(StyleCheckingSettings other) =>
        !SeveritiesEqual(other) ||
        ApplyFormattingRules != other.ApplyFormattingRules ||
        ComponentsBeforeClasses != other.ComponentsBeforeClasses ||
        DeclarationOrder != other.DeclarationOrder ||
        // Changes which package.order findings are reported, so the answer differs even though no
        // rule was switched on or off.
        PackageOrderMatchesDymola != other.PackageOrderMatchesDymola ||
        BusLinesMayGather != other.BusLinesMayGather ||
        // Which tools' built-ins count as declared, the same kind of modifier.
        !AcceptedToolBuiltIns.Order(StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(other.AcceptedToolBuiltIns.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase) ||
        !NamingConvention.Equals(other.NamingConvention) ||
        !SpellCheckLanguages.SequenceEqual(other.SpellCheckLanguages) ||
        !ExcludedLibraries.SequenceEqual(other.ExcludedLibraries, StringComparer.OrdinalIgnoreCase) ||
        !FormattingExcludedModels.SequenceEqual(other.FormattingExcludedModels, StringComparer.Ordinal);

    /// <summary>
    /// Whether the formatter would lay a class out differently. Narrower than
    /// <see cref="ChecksDifferFrom"/>: only the options that reach
    /// <see cref="ToFormattingOptions"/> count, and a caller also has to decide whether formatting is
    /// switched on at all.
    /// </summary>
    public bool FormattingDiffersFrom(StyleCheckingSettings other) =>
        !ToFormattingOptions().Equals(other.ToFormattingOptions()) ||
        InitialEQAlgoFirst != other.InitialEQAlgoFirst;

    private bool SeveritiesEqual(StyleCheckingSettings other)
    {
        if (RuleSeverities.Count != other.RuleSeverities.Count)
            return false;

        foreach (var (ruleId, severity) in RuleSeverities)
            if (!other.RuleSeverities.TryGetValue(ruleId, out var theirs) || theirs != severity)
                return false;

        return true;
    }

    /// <summary>True if the rule is enabled (severity != Off). Public so a data-driven settings UI
    /// can render a toggle per rule id from the catalog.</summary>
    public bool IsRuleEnabled(string ruleId) => SeverityFor(ruleId) != RuleSeverity.Off;

    /// <summary>
    /// Whether the rule is switched on in this configuration, <b>ignoring</b> whether something else
    /// currently makes it inert.
    ///
    /// <para>This is the question a settings <em>editor</em> asks, and it is not the same as
    /// <see cref="IsRuleEnabled"/>, which answers whether the rule will run. Turning off
    /// <c>OneOfEachSection</c> makes the ordering rules inert, and a dialog binding to the effective
    /// answer would redraw them as unticked — telling the user MLQT had switched four of their
    /// settings off, when it had done nothing of the kind and ticking the prerequisite back on would
    /// bring them all straight back. Showing what is configured, greyed out, is the honest version.</para>
    /// </summary>
    public bool IsRuleSwitchedOn(string ruleId)
    {
        if (RuleCatalog.GovernorOf(ruleId) is { } governor)
            return IsRuleSwitchedOn(governor);

        // An explicit Off is a repository saying no, which only a rule that is on by default ever
        // has to store — but reading it here rather than treating any key as "on" keeps the two
        // answers from disagreeing.
        return RuleSeverities.TryGetValue(ruleId, out var stored)
            ? stored != RuleSeverity.Off
            : RuleCatalog.IsEnabledByDefault(ruleId);
    }

    /// <summary>Enable a rule at its catalog default severity, or disable it. Public so a data-driven
    /// settings UI can bind a toggle to a rule id.</summary>
    public void SetRuleEnabled(string ruleId, bool enabled)
    {
        if (enabled)
        {
            // Don't overwrite an explicit severity (e.g. Error) — only seed the default when absent.
            // This keeps bool/map reconciliation order-independent during deserialization.
            //
            // A stored Off counts as absent here. It is how a rule that is on by default records
            // being switched off, and without this, switching such a rule back on would find a key
            // already there and leave it Off — the same shape as B238, seen from the other side.
            if (!RuleSeverities.TryGetValue(ruleId, out var existing) || existing == RuleSeverity.Off)
                RuleSeverities[ruleId] = RuleCatalog.DefaultSeverityFor(ruleId);
        }
        else
        {
            StoreOffOrRemove(ruleId);
        }
    }

    /// <summary>
    /// Records that a rule is off. For a rule that is off until someone turns it on, that is simply
    /// the absence of a key. For one that is <em>on</em> until someone turns it off, the absence of a
    /// key means the opposite, so the Off has to be written down — otherwise switching it off would
    /// not survive being saved and read back, which is the defect B238 fixed one layer along.
    /// </summary>
    private void StoreOffOrRemove(string ruleId)
    {
        if (RuleCatalog.IsEnabledByDefault(ruleId))
            RuleSeverities[ruleId] = RuleSeverity.Off;
        else
            RuleSeverities.Remove(ruleId);
    }

    /// <summary>Set an explicit severity for a rule. <see cref="RuleSeverity.Off"/> disables it
    /// (removes it from the map). Public so a data-driven settings UI can offer a per-rule
    /// Off/Info/Warning/Error selector rather than a plain on/off toggle.</summary>
    public void SetRuleSeverity(string ruleId, RuleSeverity severity)
    {
        if (severity == RuleSeverity.Off)
            StoreOffOrRemove(ruleId);
        else
            RuleSeverities[ruleId] = severity;
    }

    // ---------------------------------------------------------------------------------------------
    // The four rules with a prerequisite are NOT serialized through their bool facade (B238).
    //
    // A facade's getter answers the effective question — "will this rule run?" — which is what every
    // caller of it wants and is false while the prerequisite is off. Serializing that wrote
    // `"ImportStatementsFirst": false` for a rule the user had switched on, and because the bool
    // setter *removes* the map entry when given false, reading the file back deleted the entry that
    // the RuleSeverities map ahead of it had just restored. So a repository that switched an
    // ordering rule on and then turned OneOfEachSection off lost the ordering rule at the next save,
    // silently, while the settings dialog went on showing it ticked — the dialog binds to
    // IsRuleSwitchedOn precisely so an inert rule still reads as configured.
    //
    // The bool reconciliation was designed to be order-independent and is, for `true`: enabling only
    // seeds a default when the map has no entry. The asymmetry is that disabling removes
    // unconditionally, which is right for a caller saying "turn this off" and wrong for a redundant
    // `false` that only means "not currently in effect".
    //
    // So the legacy JSON name now carries the *configured* value, and the effective facade is out of
    // the JSON surface entirely. Old settings files still load — the name they use is unchanged —
    // and nothing that reads the facade in C# changes meaning.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The configured state of a rule with a prerequisite, under the property name settings files
    /// have always used. See the note above: this is what is written and read, while the facade
    /// beside it stays the effective answer for callers.
    /// </summary>
    private bool Configured(string ruleId) => IsRuleSwitchedOn(ruleId);

    // Code formatting style rules
    [JsonIgnore]
    public bool ImportStatementsFirst
    {
        get => IsRuleEnabled(RuleIds.ImportStatementsFirst);
        set => SetRuleEnabled(RuleIds.ImportStatementsFirst, value);
    }

    [JsonPropertyName(nameof(ImportStatementsFirst))]
    public bool ImportStatementsFirstConfigured
    {
        get => Configured(RuleIds.ImportStatementsFirst);
        set => SetRuleEnabled(RuleIds.ImportStatementsFirst, value);
    }

    // No prerequisite, so effective and configured are the same answer and the facade serializes
    // unchanged. It is the prerequisite of the other three.
    public bool OneOfEachSection
    {
        get => IsRuleEnabled(RuleIds.OneOfEachSection);
        set => SetRuleEnabled(RuleIds.OneOfEachSection, value);
    }

    /// <summary>
    /// Was a plain formatter flag until B181 gave it a rule id. The JSON property name is unchanged,
    /// so a settings file written by an earlier MLQT still loads.
    /// </summary>
    [JsonIgnore]
    public bool ComponentsBeforeClasses
    {
        get => IsRuleEnabled(RuleIds.ComponentsBeforeClasses);
        set => SetRuleEnabled(RuleIds.ComponentsBeforeClasses, value);
    }

    [JsonPropertyName(nameof(ComponentsBeforeClasses))]
    public bool ComponentsBeforeClassesConfigured
    {
        get => Configured(RuleIds.ComponentsBeforeClasses);
        set => SetRuleEnabled(RuleIds.ComponentsBeforeClasses, value);
    }

    /// <summary>
    /// The finer ordering <see cref="ComponentsBeforeClasses"/> is the last boundary of: inputs and
    /// outputs, constants, parameters, variables, components. Separate from it rather than folded
    /// in, so that a repository which had the coarse rule on does not silently acquire a different
    /// set of findings and a baseline full of drift (B252).
    /// </summary>
    [JsonIgnore]
    public bool DeclarationOrder
    {
        get => IsRuleEnabled(RuleIds.DeclarationOrder);
        set => SetRuleEnabled(RuleIds.DeclarationOrder, value);
    }

    [JsonPropertyName(nameof(DeclarationOrder))]
    public bool DeclarationOrderConfigured
    {
        get => Configured(RuleIds.DeclarationOrder);
        set => SetRuleEnabled(RuleIds.DeclarationOrder, value);
    }
    public bool DontMixEquationAndAlgorithm
    {
        get => IsRuleEnabled(RuleIds.DontMixEquationAndAlgorithm);
        set => SetRuleEnabled(RuleIds.DontMixEquationAndAlgorithm, value);
    }
    public bool DontMixConnections
    {
        get => IsRuleEnabled(RuleIds.DontMixConnections);
        set => SetRuleEnabled(RuleIds.DontMixConnections, value);
    }
    [JsonIgnore]
    public bool InitialEQAlgoFirst
    {
        get => IsRuleEnabled(RuleIds.InitialEqAlgoFirst);
        set => SetRuleEnabled(RuleIds.InitialEqAlgoFirst, value);
    }

    [JsonPropertyName(nameof(InitialEQAlgoFirst))]
    public bool InitialEQAlgoFirstConfigured
    {
        get => Configured(RuleIds.InitialEqAlgoFirst);
        set => SetRuleEnabled(RuleIds.InitialEqAlgoFirst, value);
    }

    [JsonIgnore]
    public bool InitialEQAlgoLast
    {
        get => IsRuleEnabled(RuleIds.InitialEqAlgoLast);
        set => SetRuleEnabled(RuleIds.InitialEqAlgoLast, value);
    }

    [JsonPropertyName(nameof(InitialEQAlgoLast))]
    public bool InitialEQAlgoLastConfigured
    {
        get => Configured(RuleIds.InitialEqAlgoLast);
        set => SetRuleEnabled(RuleIds.InitialEqAlgoLast, value);
    }

    // Models excluded from formatting (by fully qualified model ID)
    public List<string> FormattingExcludedModels { get; set; } = new();

    public bool IsModelExcludedFromFormatting(string modelId)
        => FormattingExcludedModels.Contains(modelId, StringComparer.Ordinal);

    /// <summary>
    /// Top-level library names whose classes are not reported on — typically the test-case and example
    /// libraries that sit in the same repository as the libraries under development, where the same
    /// rules are not wanted. Matched case-insensitively against the first segment of a class id, and
    /// <c>*</c> is a wildcard, so <c>"*_Tests"</c> covers <c>Foo_Tests</c> and <c>Bar_Tests</c>.
    ///
    /// An excluded library is still LOADED and still counts as a user of everything it references —
    /// so a test library keeps the classes it exercises from looking unused. Only the reporting is
    /// suppressed. Parse errors are still reported, because they say the file could not be read at
    /// all rather than expressing an opinion about its style.
    /// </summary>
    public List<string> ExcludedLibraries { get; set; } = new();

    // Compiled form of ExcludedLibraries, rebuilt when the list changes. Checking runs this per class,
    // so it must not recompile a regex each time.
    private string[]? _excludedLibrariesSource;
    private Regex[]? _excludedLibraryPatterns;

    /// <summary>
    /// True if the class belongs to an excluded library. <paramref name="modelId"/> is a fully
    /// qualified class id; only its first segment (the library name) is considered.
    /// </summary>
    public bool IsLibraryExcluded(string? modelId)
    {
        if (string.IsNullOrEmpty(modelId) || ExcludedLibraries.Count == 0)
            return false;

        var patterns = EnsureExcludedLibraryPatterns();
        if (patterns.Length == 0)
            return false;

        var library = ModelicaName.RootLibraryOf(modelId);

        foreach (var pattern in patterns)
            if (pattern.IsMatch(library))
                return true;
        return false;
    }

    private Regex[] EnsureExcludedLibraryPatterns()
    {
        // Cheap identity check on the current entries — the settings object is mutated in place by the
        // UI, so a cached compilation has to notice an edit. Done without materialising the list,
        // because this now runs per class per reported scope (CoverageDimensions.ForClass asks it too),
        // and allocating an array to discover nothing has changed is the wrong thing to do tens of
        // thousands of times.
        if (_excludedLibraryPatterns is not null && _excludedLibrariesSource is not null &&
            NamesUnchanged(_excludedLibrariesSource))
            return _excludedLibraryPatterns;

        var current = ExcludedLibraries.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
        _excludedLibrariesSource = current;
        _excludedLibraryPatterns = current
            .Select(name => new Regex(
                "^" + string.Join(".*", name.Trim().Split('*').Select(Regex.Escape)) + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToArray();
        return _excludedLibraryPatterns;
    }

    /// <summary>Whether the non-blank entries of <see cref="ExcludedLibraries"/> are still exactly
    /// <paramref name="compiled"/>, walked in place so the check itself allocates nothing.</summary>
    private bool NamesUnchanged(string[] compiled)
    {
        var next = 0;
        foreach (var name in ExcludedLibraries)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;
            if (next >= compiled.Length || !string.Equals(name, compiled[next], StringComparison.Ordinal))
                return false;
            next++;
        }

        return next == compiled.Length;
    }

    // Style guidelines
    public bool ClassHasDescription
    {
        get => IsRuleEnabled(RuleIds.ClassDescription);
        set => SetRuleEnabled(RuleIds.ClassDescription, value);
    }
    public bool ClassHasDocumentationInfo
    {
        get => IsRuleEnabled(RuleIds.ClassDocumentationInfo);
        set => SetRuleEnabled(RuleIds.ClassDocumentationInfo, value);
    }
    public bool ClassHasDocumentationRevisions
    {
        get => IsRuleEnabled(RuleIds.ClassDocumentationRevisions);
        set => SetRuleEnabled(RuleIds.ClassDocumentationRevisions, value);
    }
    public bool ClassHasIcon
    {
        get => IsRuleEnabled(RuleIds.ClassIcon);
        set => SetRuleEnabled(RuleIds.ClassIcon, value);
    }
    public bool ParameterHasDescription
    {
        get => IsRuleEnabled(RuleIds.ParameterDescription);
        set => SetRuleEnabled(RuleIds.ParameterDescription, value);
    }
    public bool ConstantHasDescription
    {
        get => IsRuleEnabled(RuleIds.ConstantDescription);
        set => SetRuleEnabled(RuleIds.ConstantDescription, value);
    }

    public bool FollowNamingConvention
    {
        get => IsRuleEnabled(RuleIds.NamingConvention);
        set => SetRuleEnabled(RuleIds.NamingConvention, value);
    }
    public NamingConventionSettings NamingConvention { get; set; } = new();

    public bool SpellCheckDescription
    {
        get => IsRuleEnabled(RuleIds.SpellingDescription);
        set => SetRuleEnabled(RuleIds.SpellingDescription, value);
    }
    public bool SpellCheckDocumentation
    {
        get => IsRuleEnabled(RuleIds.SpellingDocumentation);
        set => SetRuleEnabled(RuleIds.SpellingDocumentation, value);
    }

    /// <summary>
    /// Language codes for spell checking dictionaries (e.g. "en_US", "en_GB").
    /// Includes both bundled and imported dictionaries.
    /// When empty, defaults to all bundled dictionaries.
    /// </summary>
    public List<string> SpellCheckLanguages { get; set; } = ["en_US", "en_GB"];

    // Reference validation
    public bool ValidateModelReferences
    {
        get => IsRuleEnabled(RuleIds.ModelReferences);
        set => SetRuleEnabled(RuleIds.ModelReferences, value);
    }

    // Wave-1 analyses (Phase 6)
    public bool CheckDuplicateDeclarations
    {
        get => IsRuleEnabled(RuleIds.DuplicateDeclaration);
        set => SetRuleEnabled(RuleIds.DuplicateDeclaration, value);
    }
    public bool CheckDuplicateImports
    {
        get => IsRuleEnabled(RuleIds.DuplicateImport);
        set => SetRuleEnabled(RuleIds.DuplicateImport, value);
    }
    public bool CheckMissingUnits
    {
        get => IsRuleEnabled(RuleIds.MissingUnit);
        set => SetRuleEnabled(RuleIds.MissingUnit, value);
    }
    public bool CheckUnusedImports
    {
        get => IsRuleEnabled(RuleIds.UnusedImport);
        set => SetRuleEnabled(RuleIds.UnusedImport, value);
    }
    public bool CheckPackageOrder
    {
        get => IsRuleEnabled(RuleIds.PackageOrder);
        set => SetRuleEnabled(RuleIds.PackageOrder, value);
    }
    /// <summary>
    /// Not serialized, unlike the other facades: a bool cannot say "not configured", and while this
    /// rule was on by default (B241 to 2026-10-29) that was the difference between a file saying
    /// nothing and a file saying yes. Writing it out added a key to every settings file that was
    /// merely read and written back. The severity map is the only store for this rule, which is
    /// what it should be, and serializing it now would add the key to every file again.
    /// </summary>
    [JsonIgnore]
    public bool CheckSingleFilePackage
    {
        get => IsRuleEnabled(RuleIds.SingleFilePackage);
        set => SetRuleEnabled(RuleIds.SingleFilePackage, value);
    }

    /// <summary>
    /// Narrow <c>MLQT.Structure.PackageOrder</c> to what Dymola's own loader would warn about: a
    /// child class stored where Dymola looks for it and missing from package.order (B195).
    ///
    /// <para>A modifier on a rule rather than a rule of its own, because it does not decide whether
    /// anything is checked — it decides which of one rule's findings are reported. Off means MLQT's
    /// full answer, which is the larger one: Dymola never descends into a directory that is not a
    /// package, so a class stored somewhere it does not look produces no warning from it at all, and
    /// it says nothing about a package.order entry naming something that is not there.</para>
    ///
    /// <para>The use for it is a repository whose agreed standard is "no warnings on load in
    /// Dymola". Turning it on makes MLQT's gate the same gate rather than a stricter one that fails
    /// a build over something the tool of record accepts.</para>
    /// </summary>
    public bool PackageOrderMatchesDymola { get; set; } = false;
    public bool CheckUsesUndeclared
    {
        get => IsRuleEnabled(RuleIds.UsesUndeclared);
        set => SetRuleEnabled(RuleIds.UsesUndeclared, value);
    }
    public bool CheckUsesDeclaredUnused
    {
        get => IsRuleEnabled(RuleIds.UsesDeclaredUnused);
        set => SetRuleEnabled(RuleIds.UsesDeclaredUnused, value);
    }
    public bool CheckUnusedClass
    {
        get => IsRuleEnabled(RuleIds.UnusedClass);
        set => SetRuleEnabled(RuleIds.UnusedClass, value);
    }
    public bool CheckUnusedPublicClass
    {
        get => IsRuleEnabled(RuleIds.UnusedPublicClass);
        set => SetRuleEnabled(RuleIds.UnusedPublicClass, value);
    }
    public bool CheckShadowing
    {
        get => IsRuleEnabled(RuleIds.ShadowingInheritedMember);
        set => SetRuleEnabled(RuleIds.ShadowingInheritedMember, value);
    }
    public bool CheckUnusedMembers
    {
        get => IsRuleEnabled(RuleIds.UnusedMember);
        set => SetRuleEnabled(RuleIds.UnusedMember, value);
    }
    public bool CheckUndeclaredNames
    {
        get => IsRuleEnabled(RuleIds.UndeclaredName);
        set => SetRuleEnabled(RuleIds.UndeclaredName, value);
    }
    public bool CheckMissingResources
    {
        get => IsRuleEnabled(RuleIds.MissingResource);
        set => SetRuleEnabled(RuleIds.MissingResource, value);
    }
    public bool CheckAbsoluteResourcePaths
    {
        get => IsRuleEnabled(RuleIds.AbsoluteResourcePath);
        set => SetRuleEnabled(RuleIds.AbsoluteResourcePath, value);
    }
    public bool CheckDependencyCycles
    {
        get => IsRuleEnabled(RuleIds.DependencyCycle);
        set => SetRuleEnabled(RuleIds.DependencyCycle, value);
    }
    public bool CheckIncompatibleConnections
    {
        get => IsRuleEnabled(RuleIds.IncompatibleConnection);
        set => SetRuleEnabled(RuleIds.IncompatibleConnection, value);
    }
    public bool CheckDuplicateConnections
    {
        get => IsRuleEnabled(RuleIds.DuplicateConnection);
        set => SetRuleEnabled(RuleIds.DuplicateConnection, value);
    }
    public bool CheckDeepConnectorReferences
    {
        get => IsRuleEnabled(RuleIds.DeepConnectorReference);
        set => SetRuleEnabled(RuleIds.DeepConnectorReference, value);
    }
    public bool CheckObsoleteClasses
    {
        get => IsRuleEnabled(RuleIds.ObsoleteClass);
        set => SetRuleEnabled(RuleIds.ObsoleteClass, value);
    }
    public bool CheckLinesThroughComponents
    {
        get => IsRuleEnabled(RuleIds.LineThroughComponent);
        set => SetRuleEnabled(RuleIds.LineThroughComponent, value);
    }
    public bool CheckLinesAlongOtherLines
    {
        get => IsRuleEnabled(RuleIds.LineAlongAnotherLine);
        set => SetRuleEnabled(RuleIds.LineAlongAnotherLine, value);
    }
    public bool CheckLineEndsOffConnectors
    {
        get => IsRuleEnabled(RuleIds.LineEndOffConnector);
        set => SetRuleEnabled(RuleIds.LineEndOffConnector, value);
    }
    public bool CheckDiagonalLines
    {
        get => IsRuleEnabled(RuleIds.DiagonalLine);
        set => SetRuleEnabled(RuleIds.DiagonalLine, value);
    }

    /// <summary>
    /// Accept lines to different signals of one expandable connector sharing their way into it, as
    /// signals gathered into a bus - a house style some libraries draw every bus in - rather than
    /// report them as <c>MLQT.Diagram.LineAlongAnotherLine</c>. Off, the default, each signal is its
    /// own connection, and lines that look like one are reported, as the MCP server's router never draws
    /// them. A shared run anywhere but the last stretch into the bus is reported either way.
    ///
    /// <para>A modifier on the rule, as <see cref="PackageOrderMatchesDymola"/> is on its own. The MCP
    /// server's layout view and a plain <c>route_connections</c> read it too, so a class drawn in the
    /// style is neither reported nor re-routed there.</para>
    /// </summary>
    public bool BusLinesMayGather { get; set; } = false;

    public bool CheckComponentsOutsideDiagram
    {
        get => IsRuleEnabled(RuleIds.ComponentOutsideDiagram);
        set => SetRuleEnabled(RuleIds.ComponentOutsideDiagram, value);
    }
    public bool CheckComponentOverlaps
    {
        get => IsRuleEnabled(RuleIds.ComponentOverlap);
        set => SetRuleEnabled(RuleIds.ComponentOverlap, value);
    }

    /// <summary>
    /// The tools whose own built-in functions and flags <c>MLQT.Reference.Undeclared</c> accepts as
    /// declared - any of <see cref="ToolBuiltIns.Tools"/>. Empty, the default, accepts none: a call of
    /// Dymola's <c>classDirectory()</c> or a read of an <c>Advanced.</c> flag is reported, because the
    /// code works in Dymola and in no other tool. A library written for one tool lists it here.
    ///
    /// <para>A modifier on the rule, as <see cref="PackageOrderMatchesDymola"/> is on its own: it
    /// decides which of one rule's findings are reported, not whether anything is checked.</para>
    /// </summary>
    public List<string> AcceptedToolBuiltIns { get; set; } = new();
    public bool CheckGrammarConformance
    {
        get => IsRuleEnabled(RuleIds.GrammarConformance);
        set => SetRuleEnabled(RuleIds.GrammarConformance, value);
    }

    /// <summary>
    /// SVN branch directory names used when listing branches, extracting the current branch,
    /// and creating new branches. The first entry is treated as the trunk equivalent.
    /// Defaults to standard SVN layout: trunk, branches, tags.
    /// </summary>
    public List<string> SvnBranchDirectories { get; set; } = ["trunk", "branches", "tags"];

    /// <summary>
    /// Whether anything is enabled beyond the rules that are on without being asked for.
    ///
    /// <para>The question the CLI asked before telling a user their report was thinner than it
    /// looked, while one rule was on by default. Since every rule defaults to off (2026-10-29) it is
    /// <see cref="HasAnyStyleRuleEnabled"/> and nothing calls it; it stays, marked, because it is
    /// shipped API another project may build against.</para>
    /// </summary>
    [Obsolete("Every rule defaults to off, so this is HasAnyStyleRuleEnabled. Use that.")]
    public bool HasAnyRuleEnabledBeyondTheDefaults =>
        RuleCatalog.Configurable.Any(d => !d.EnabledByDefault && IsRuleEnabled(d.Id));

    /// <summary>
    /// True when at least one rule will actually run. Asks <see cref="SeverityFor"/> rather than
    /// reading the stored values, because the two can disagree: a rule whose prerequisite is off is
    /// in the map and does nothing, and a settings file holding only those would otherwise announce
    /// that rules are enabled and then report nothing, which is the least debuggable outcome there is.
    /// </summary>
    public bool HasAnyStyleRuleEnabled =>
        RuleSeverities.Keys.Any(IsRuleEnabled)
        // ...and the rules that are on without a key, which no repository has to mention.
        || RuleCatalog.Configurable.Any(d => d.EnabledByDefault && IsRuleEnabled(d.Id));

    /// <summary>
    /// Stamps each finding with the severity these settings resolve for its rule, in place.
    ///
    /// <para>Visitors and analyzers emit at the record's default level, because a rule should not
    /// have to know how it is configured. This is where configuration is applied, and it is one
    /// method because it was two: the per-class checker and the graph-analysis runner each had their
    /// own copy of the loop, and the copies had already diverged over whether a diagnostic is exempt.
    /// It is — a parse error is not configurable, so there is nothing in the map to stamp it
    /// from.</para>
    ///
    /// <para>A resolved severity of <see cref="RuleSeverity.Off"/> falls back to the rule's catalog
    /// default rather than being written down: the finding exists only because its rule ran, so
    /// "disabled" would be a contradiction, and recording it would lose a real finding behind a level
    /// that means it should not be reported. It is a net, not a mechanism — the one case that used to
    /// need it, a governed rule with no entry of its own, now resolves through its governor.</para>
    /// </summary>
    public void StampSeverities(IList<Finding> findings)
    {
        for (int i = 0; i < findings.Count; i++)
        {
            if (RuleIds.IsDiagnostic(findings[i].RuleId))
                continue;

            var severity = SeverityFor(findings[i].RuleId);
            if (severity == RuleSeverity.Off)
                severity = RuleCatalog.DefaultSeverityFor(findings[i].RuleId);

            findings[i] = findings[i] with { Severity = severity };
        }
    }
}
