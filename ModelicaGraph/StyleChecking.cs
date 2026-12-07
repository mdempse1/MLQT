using System.Collections.Concurrent;
using System.Diagnostics;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;
using ModelicaParser.SpellChecking;
using ModelicaParser.StyleRules;
using ModelicaParser.Visitors;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;

namespace ModelicaGraph;

/// <summary>
/// Helper class for ModelicaSyntaxVisitor containing formatting and analysis functions.
/// </summary>
public static class StyleChecking
{
    private static readonly IReadOnlySet<string> NoInheritedNames = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Applies the style checks to a model and returns the results as legacy
    /// <see cref="LogMessage"/>s. Thin projection over <see cref="RunStyleCheckingFindings"/> kept
    /// for existing consumers (GUI, MCP) — new code should prefer the structured findings.
    /// </summary>
    /// <param name="_currentModel">The model to check</param>
    /// <param name="settings">Style checking settings</param>
    /// <param name="fullModelId">The fully qualified model ID (e.g., "MyPackage.MySubPackage.MyModel")</param>
    public static List<LogMessage> RunStyleChecking(
        ModelDefinition _currentModel,
        StyleCheckingSettings settings,
        string fullModelId = "",
        IReadOnlySet<string>? knownModelIds = null,
        SpellChecker? spellChecker = null,
        IReadOnlySet<string>? knownModelNames = null,
        bool isExcludedFromFormatting = false,
        Func<string, string, bool>? baseClassHasIcon = null,
        NamingConventionConfig? namingConfig = null,
        Func<string, IReadOnlySet<string>>? inheritedElementNames = null,
        Func<string, string, (bool IsRealDerived, bool TypeHasUnit)>? unitLookup = null,
        Func<string, string, bool>? isSimpleType = null)
        => RunStyleCheckingFindings(_currentModel, settings, fullModelId, knownModelIds, spellChecker,
                knownModelNames, isExcludedFromFormatting, baseClassHasIcon, namingConfig: namingConfig,
                inheritedElementNames: inheritedElementNames, unitLookup: unitLookup,
                isSimpleType: isSimpleType)
            .Select(f => f.ToLogMessage())
            .ToList();

    /// <summary>
    /// Runs one rule's visitor over the class and collects what it found, timing it by name.
    /// </summary>
    /// <remarks>
    /// <para>Fifteen call sites did this in three lines each. Folding them together removes the
    /// duplication and is what makes the per-rule timing possible at all: backlog B128 measured the
    /// per-class visitors at 86% of a check, which is true and useless - it does not say which rule
    /// to look at. Named per visitor, it does.</para>
    ///
    /// <para>The timing is two <see cref="Stopwatch.GetTimestamp"/> reads whether or not anybody is
    /// collecting; against a visitor walking a parse tree that is not measurable.</para>
    /// </remarks>
    private static void RunRule(
        VisitorWithModelNameTracking visitor,
        modelicaParser.Stored_definitionContext parsedCode,
        List<Finding> findings,
        CheckTimings? timings)
    {
        // Discounts shared lazy work - resolving a class's inherited element names - which runs
        // inside whichever rule reaches the class first. Without that, the rule that happened to be
        // first reads as the expensive one and the real cost hides behind it (B128).
        var nestedBefore = CheckTimings.NestedTicks;
        var started = Stopwatch.GetTimestamp();

        visitor.VisitStored_definition(parsedCode);
        findings.AddRange(visitor.Findings);

        var elapsed = Stopwatch.GetTimestamp() - started - (CheckTimings.NestedTicks - nestedBefore);
        timings?.Add(CheckTimings.Phase.RulePrefix + visitor.GetType().Name, elapsed);
    }

    /// <summary>
    /// Applies the style checks to a model and returns structured <see cref="Finding"/>s carrying
    /// rule id, severity, element identity, and a reformat-stable fingerprint. Foundation entry
    /// point for the CI pipeline, baseline/ratchet, and dashboard.
    /// </summary>
    /// <param name="_currentModel">The model to check</param>
    /// <param name="settings">Style checking settings</param>
    /// <param name="fullModelId">The fully qualified model ID (e.g., "MyPackage.MySubPackage.MyModel")</param>
    public static List<Finding> RunStyleCheckingFindings(
        ModelDefinition _currentModel,
        StyleCheckingSettings settings,
        string fullModelId = "",
        IReadOnlySet<string>? knownModelIds = null,
        SpellChecker? spellChecker = null,
        IReadOnlySet<string>? knownModelNames = null,
        bool isExcludedFromFormatting = false,
        Func<string, string, bool>? baseClassHasIcon = null,
        bool honorSuppressions = true,
        NamingConventionConfig? namingConfig = null,
        Func<string, IReadOnlySet<string>>? inheritedElementNames = null,
        Func<string, string, (bool IsRealDerived, bool TypeHasUnit)>? unitLookup = null,
        CheckTimings? timings = null,
        Func<string, string, bool>? isSimpleType = null,
        Func<string, IReadOnlyList<SuppressionSet>>? enclosingSuppressions = null,
        Func<string, ClassReferenceTarget>? classReferenceTarget = null)
    {
        List<Finding> findings = new();
        _currentModel.StyleRulesChecked = true;

        // Skip parsing entirely if no style rules are enabled
        if (!settings.HasAnyStyleRuleEnabled)
            return findings;

        // A library the user excluded (typically a test-case or example library sharing the repository)
        // is loaded and still counts as a user of what it references, but nothing in it is reported.
        // The check lives here, in the per-class primitive, so every surface inherits it: the GUI's
        // worker and its combined deferred pass, the CLI, and MCP all funnel through this method.
        if (settings.IsLibraryExcluded(fullModelId))
            return findings;

        var parseStarted = Stopwatch.GetTimestamp();
        var parsedCode = _currentModel.EnsureParsed();
        timings?.Add(CheckTimings.Phase.Parse, Stopwatch.GetTimestamp() - parseStarted);

        if (parsedCode == null)
            return findings;

        // The package the class sits in, for when its own source carries no within clause.
        var basePackage = ModelicaName.EnclosingPackageOf(fullModelId);

        if (settings.ParameterHasDescription || settings.ConstantHasDescription)
        {
            RunRule(
                new PublicParametersAndConstantsHaveDescription(settings.ParameterHasDescription, settings.ConstantHasDescription, basePackage),
                parsedCode, findings, timings);
        }
        // Skip formatting-related style rules for models excluded from formatting
        if (!isExcludedFromFormatting)
        {
            if (settings.ImportStatementsFirst)
            {
                RunRule(
                    new ImportStatementsFirst(settings.ImportStatementsFirst, basePackage),
                    parsedCode, findings, timings);

                RunRule(new ExtendsClausesAtTop(basePackage), parsedCode, findings, timings);
            }
            // Its own switch, unlike ExtendsAtTop above: that one is governed by imports-first and
            // runs whenever it does, while this is a separate convention that happens to share the
            // prerequisite. SeverityFor resolves the chain, so asking IsRuleEnabled here is enough.
            if (settings.ComponentsBeforeClasses)
            {
                RunRule(new ComponentsBeforeClasses(basePackage), parsedCode, findings, timings);
            }
            // The finer order inside the group the rule above puts ahead of nested classes. Its own
            // switch, and its own visitor: the two report different things about the same section,
            // and a repository that had only the coarse rule on must not silently acquire the other
            // one's findings (B252).
            if (settings.DeclarationOrder)
            {
                RunRule(new DeclarationOrder(basePackage, isSimpleType), parsedCode, findings, timings);
            }
            if (settings.InitialEQAlgoFirst || settings.InitialEQAlgoLast)
            {
                RunRule(
                    new InitialEquationFirst(settings.InitialEQAlgoFirst, settings.InitialEQAlgoLast, basePackage),
                    parsedCode, findings, timings);
            }
            if (settings.OneOfEachSection || settings.DontMixEquationAndAlgorithm)
            {
                RunRule(
                    new OneOfEachSection(settings.OneOfEachSection, !settings.DontMixEquationAndAlgorithm, basePackage),
                    parsedCode, findings, timings);
            }
            if (settings.DontMixConnections)
            {
                RunRule(new MixConnectionsAndEquations(basePackage), parsedCode, findings, timings);
            }
        }
        if (settings.ClassHasDescription)
        {
            RunRule(new CheckClassDescriptionStrings(basePackage), parsedCode, findings, timings);
        }
        if (settings.ClassHasDocumentationInfo || settings.ClassHasDocumentationRevisions || settings.ClassHasIcon)
        {
            RunRule(
                new CheckClassAnnotations(
                settings.ClassHasDocumentationInfo, settings.ClassHasDocumentationRevisions,
                settings.ClassHasIcon, basePackage, baseClassHasIcon),
                parsedCode, findings, timings);
        }
        // The graph's three-state verdict when the caller has one (CreateClassReferenceLookup, which
        // the shared pipeline passes); the bare set of loaded ids otherwise, which can only say found
        // or missing and reports a link into a library that is not loaded.
        if (settings.ValidateModelReferences && classReferenceTarget != null)
        {
            RunRule(CheckModelReferences.WithVerdict(classReferenceTarget, basePackage), parsedCode, findings, timings);
        }
        else if (settings.ValidateModelReferences && knownModelIds != null)
        {
            RunRule(new CheckModelReferences(knownModelIds, basePackage), parsedCode, findings, timings);
        }
        if (settings.SpellCheckDescription && spellChecker != null)
        {
            RunRule(
                new SpellCheckDescriptions(spellChecker, knownModelNames, basePackage, inheritedElementNames),
                parsedCode, findings, timings);
        }
        if (settings.SpellCheckDocumentation && spellChecker != null)
        {
            RunRule(
                new SpellCheckDocumentation(spellChecker, knownModelNames, basePackage, inheritedElementNames),
                parsedCode, findings, timings);
        }
        if (settings.FollowNamingConvention)
        {
            // Derived from the settings, so it is the same for every class in a run. Callers that
            // check more than one class build it once and pass it in — see StyleCheckContext. The
            // fallback keeps the single-class callers (a snippet, a test) working unchanged.
            var config = namingConfig ?? settings.NamingConvention.ToConfig();
            RunRule(new FollowNamingConvention(config, basePackage), parsedCode, findings, timings);
        }
        if (settings.CheckDuplicateDeclarations || settings.CheckDuplicateImports)
        {
            RunRule(
                new DuplicateDeclarations(settings.CheckDuplicateDeclarations, settings.CheckDuplicateImports, basePackage),
                parsedCode, findings, timings);
        }
        if (settings.CheckMissingUnits)
        {
            RunRule(new MissingUnits(basePackage, unitLookup), parsedCode, findings, timings);
        }
        if (settings.CheckGrammarConformance)
        {
            RunRule(new GrammarConformance(basePackage), parsedCode, findings, timings);
        }
        // MLQT.Unused.Import is not here: an import is visible to every class lexically nested below
        // it, which in a library means other files entirely, so it is decided by UnusedImportAnalyzer
        // over the graph rather than by looking at the declaring class on its own.
        // Nor is MLQT.Reference.Undeclared: whether a name is declared depends on the classes the
        // lookup passes through, so UndeclaredNameAnalyzer decides it over the graph.

        var tailStarted = Stopwatch.GetTimestamp();

        // Visitors emit at the record's default level; configuration is applied here. Shared with
        // the graph analyses (see StyleCheckingSettings.StampSeverities) so the two cannot disagree
        // about what a configured severity means.
        settings.StampSeverities(findings);

        // Drop findings the author has intentionally waived via __MLQT annotations. Read through
        // ClassSuppressions so the coverage measurer and the graph analyses, which want the same
        // answer about the same class in the same run, find it done rather than walking again.
        // A class-level suppress on an enclosing package waives the rule here too; with no graph to
        // find those packages in (a snippet), only what is nested in this class's own tree is.
        if (honorSuppressions && findings.Count > 0)
        {
            var suppressions = ClassSuppressions.For(_currentModel, fullModelId);
            if (!suppressions.IsEmpty)
                findings = findings.Where(f => !suppressions.IsSuppressed(f)).ToList();

            if (findings.Count > 0 && enclosingSuppressions?.Invoke(fullModelId) is { Count: > 0 } enclosing)
                findings = findings.Where(f => !enclosing.Any(s => s.IsSuppressed(f))).ToList();
        }

        // Collapse exact-duplicate findings. Some visitors emit the same finding more than once — e.g. a
        // word misspelled repeatedly in one documentation block, or a section flagged per occurrence — so
        // the same (rule, element, discriminator, line) can appear twice. Each distinct issue counts once.
        if (findings.Count > 1)
        {
            var seen = new HashSet<(string, string, string?, string?, int)>();
            findings = findings
                .Where(f => seen.Add((f.RuleId, f.ModelId, f.ElementPath, f.Discriminator, f.LineNumber)))
                .ToList();
        }

        timings?.Add(CheckTimings.Phase.RulesTail, Stopwatch.GetTimestamp() - tailStarted);
        return findings;
    }

    /// <summary>
    /// Creates the type lookup the missing-unit rule needs: for a type as written in a class, whether
    /// it is a Real-derived quantity and whether its type chain fixes a unit. Returns null if the
    /// graph is null, leaving the rule to judge plain <c>Real</c> only.
    ///
    /// <para>The same <see cref="UnitResolver"/> the Unit coverage dimension uses, with the same
    /// per-class import scope, so the rule and the dashboard cannot disagree about what counts as a
    /// quantity or as united. A library's SI types resolve once and are then cached: the alias chains
    /// are shallow but they are asked about for every declaration in the library.</para>
    /// </summary>
    public static Func<string, string, (bool IsRealDerived, bool TypeHasUnit)>? CreateUnitLookup(
        DirectedGraph? graph)
    {
        if (graph == null) return null;

        var unitCache = new ConcurrentDictionary<string, UnitAttributes>(StringComparer.Ordinal);
        var importsByModel = new ConcurrentDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        // Memoised on the question, not only on the answer (B174). `unitCache` is keyed by the id of
        // the class a type resolved *to*, so it can hold nothing for a type that does not resolve —
        // and resolving is the expensive half: a miss walks the class's imports, then every
        // enclosing scope, then the whole extends chain. A library writing `SI.Temperature` in a
        // hundred classes paid for that a hundred times, and one writing a type it cannot see paid
        // for it on every component.
        //
        // Measured over the Modelica Standard Library with the rule on: `MissingUnits` 425.1s of
        // thread-time before, 295.4s after, with the 5,250 findings identical. Keyed by the class as
        // well as the type because the same name means different things in different scopes.
        var byRequest = new ConcurrentDictionary<(string ModelId, string TypeName), (bool, bool)>();

        // And the class's extends chain, which is where the time actually went. Collecting it reads
        // each ancestor's interface, parsing it if nobody is holding its tree — so a class with
        // twenty unresolved type names re-parsed its whole ancestry twenty times. Measured over MSL:
        // 295.4s of thread-time in the rule before this, 129.7s after, findings identical.
        //
        // Scoped to the lookup, and so to the run that built it: the graph is reloaded after a
        // formatting pass or a VCS operation, and a chain remembered across that would be stale.
        var ancestors = new TypeResolver.AncestorCache();

        return (modelId, typeName) => byRequest.GetOrAdd((modelId, typeName), key =>
        {
            var imports = importsByModel.GetOrAdd(key.ModelId, id => ImportsOf(graph, id));
            return UnitResolver.Resolve(graph, key.ModelId, key.TypeName, imports, unitCache, ancestors);
        });
    }

    /// <summary>
    /// Creates the verdict <c>MLQT.Reference.ModelReferences</c> asks of each <c>modelica://</c> link
    /// to a class: found (declared or inherited), missing, or something MLQT cannot see - a library
    /// that is not loaded, a class with a base it cannot read - which is not reported. Null when there
    /// is no graph. One per check, shared across classes; see <c>Analysis.ClassReferences</c>.
    /// </summary>
    public static Func<string, ClassReferenceTarget>? CreateClassReferenceLookup(DirectedGraph? graph)
    {
        if (graph == null) return null;
        var references = new Analysis.ClassReferences(graph);
        return references.TargetOf;
    }

    /// <summary>
    /// Creates a lookup saying whether a declared type resolves to a simple type rather than to a
    /// structured class — which is what tells a variable from a component, and the one part of
    /// <see cref="DeclarationKind"/> the grammar cannot answer. Null when there is no graph, leaving
    /// only the predefined types recognised.
    ///
    /// <para>A Modelica <c>type</c> is exactly the restricted class for a derived simple type, so
    /// the question is what the name resolves to and what kind of class that is. <c>SI.Length</c> is
    /// <c>type Length = Real(...)</c> and is a variable; <c>Resistor</c> is a <c>model</c> and is a
    /// component. A name that resolves to nothing is a component, which is the same answer a caller
    /// with no graph gets — so a library that will not load does not have its declarations
    /// rearranged on a guess.</para>
    ///
    /// <para>Memoised on the question rather than the answer, for <see cref="CreateUnitLookup"/>'s
    /// reason: resolving is the expensive half, and a library writing <c>SI.Temperature</c> in a
    /// hundred classes would otherwise pay for it a hundred times.</para>
    ///
    /// <para><b>The formatter is given this same lookup</b>, so the order it writes and the order
    /// the rule asks for cannot come apart.</para>
    /// </summary>
    public static Func<string, string, bool>? CreateSimpleTypeLookup(DirectedGraph? graph)
    {
        if (graph == null) return null;

        var importsByModel = new ConcurrentDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var byRequest = new ConcurrentDictionary<(string ModelId, string TypeName), bool>();

        return (modelId, typeName) => byRequest.GetOrAdd((modelId, typeName), key =>
        {
            // Complex too, though it is a class rather than a predefined type: it has always been
            // ordered as a variable here, and changing that would have Format All move every
            // Complex declaration in a library into the components group.
            if (TypeResolver.IsPredefined(key.TypeName) || key.TypeName.TrimStart('.').Trim() == "Complex")
                return true;

            var imports = importsByModel.GetOrAdd(key.ModelId, id => ImportsOf(graph, id));
            var resolved = TypeResolver.Resolve(graph, key.ModelId, key.TypeName, imports);
            return resolved?.ClassType == "type";
        });
    }

    /// <summary>The import clauses of a class, which decide what a short type name means in it.</summary>
    private static IReadOnlyList<string> ImportsOf(DirectedGraph graph, string modelId)
    {
        // Borrowed: usually the class under check, whose tree the checker is holding and must keep,
        // but the answer is memoised per class so a tree parsed here is not wanted afterwards.
        // See ModelDefinition.Borrow.
        return graph.GetNode<ModelNode>(modelId)?.Definition.Borrow<IReadOnlyList<string>>(
            tree => ClassInterfaceExtractor.Extract(tree).Elements
                .Where(e => e.Kind == ClassElementKind.Import)
                .Select(e => e.Name)
                .ToList(),
            [])
            ?? [];
    }

    /// <summary>
    /// Creates a lookup giving the element names a class inherits — the components and nested classes
    /// declared anywhere up its <c>extends</c> chain — and the public components of each of its
    /// components' types, one level down, for use as spell-check context words. The name, and the
    /// <c>inheritedElementNames</c> parameter it is passed as, are the shipped ones, from before it gave
    /// the fields too: renaming them would break what builds on this assembly.
    /// Returns null if the graph is null, in which case only a class's own declarations are known.
    ///
    /// <para>Descriptions and documentation routinely name inherited members ("Temperature at
    /// port_a"), and port_a is declared in a base class two packages away. Without the chain those
    /// names are unknown words, so a library built on shared base classes reports a spelling finding
    /// for every one of them.</para>
    ///
    /// <para>Answered once per class and cached: the class is checked by both spell-check visitors,
    /// and resolving the chain parses each base class it reaches.</para>
    /// </summary>
    public static Func<string, IReadOnlySet<string>>? CreateInheritedElementNamesCallback(
        DirectedGraph? graph, CheckTimings? timings = null)
    {
        if (graph == null) return null;

        // Shared across the parallel per-class checks, hence concurrent.
        var inheritedNames = new ConcurrentDictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

        // And so is the interface of each class the walk passes through: a base class near the root of
        // a library is on the chain of hundreds of others, and re-deriving it means re-parsing it.
        var interfaces = new ClassElementResolver.InterfaceCache();
        var types = new ComponentTypeNames();

        // Timed inside the factory, so only the run that actually resolves a class is charged for it.
        // Without this the cost lands on whichever rule happened to ask first - which is why
        // SpellCheckDescriptions measured at 122 seconds and SpellCheckDocumentation, doing the same
        // work over the same text, at 6 (B128).
        return modelId => inheritedNames.GetOrAdd(
            modelId,
            id => CheckTimings.MeasureNested(
                timings, CheckTimings.Phase.InheritedNames, () => CollectInheritedElementNames(graph, id, interfaces, types)));
    }

    /// <summary>
    /// What one run knows about component types: the type each (owner, written type) resolves to, and
    /// each type's public component names. Most classes use the same few types - a library's connectors,
    /// its records - so resolving and collecting them per class made the names lookup four times slower
    /// over MSL (5.8 s to 22 s); kept per type, the work is done once.
    /// </summary>
    private sealed class ComponentTypeNames
    {
        public readonly TypeResolver.AncestorCache Ancestors = new();
        public readonly ConcurrentDictionary<(string Owner, string Type), ModelNode?> Resolved = new();
        public readonly ConcurrentDictionary<string, IReadOnlyList<string>> Members = new(StringComparer.Ordinal);
    }

    private static IReadOnlySet<string> CollectInheritedElementNames(
        DirectedGraph graph, string modelId, ClassElementResolver.InterfaceCache? interfaces = null,
        ComponentTypeNames? types = null)
    {
        types ??= new ComponentTypeNames();
        var node = graph.GetNode<ModelNode>(modelId);
        if (node == null)
            return NoInheritedNames;

        // Protected members are visible to a derived class, so they are names its prose can use.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in ClassElementResolver.Collect(
                     graph, node, includeProtected: true, includeInherited: true, interfaces))
        {
            // The class's own declarations are collected by the visitor, which also has them for
            // classes the graph does not know; what a base declares is added here.
            if (element.InheritedFrom != null && element.Element.Kind is ClassElementKind.Component or ClassElementKind.Class)
                names.Add(element.Element.Name);

            // And the public members of every component's type, own components and inherited ones, one
            // level down: documentation tabulates the fields of the record a model is given - data.JInput
            // written as JInput - and each was flagged (2026-11-27). Not deeper: a member's members are
            // another class's business, and every name accepted is one a misspelling can hide behind.
            if (element.Element.Kind == ClassElementKind.Component && element.Element.Type is { Length: > 0 } written
                && types.Resolved.GetOrAdd((element.OwnerId, written), key =>
                    TypeResolver.ResolveWithInheritance(graph, key.Owner, key.Type, element.OwnerImports, types.Ancestors))
                    is { } type && type.Id != node.Id)
            {
                names.UnionWith(types.Members.GetOrAdd(type.Id, _ =>
                    ClassElementResolver.Collect(graph, type, includeProtected: false, includeInherited: true, interfaces)
                        .Where(m => m.Element.Kind == ClassElementKind.Component)
                        .Select(m => m.Element.Name)
                        .ToList()));
            }
        }

        return names.Count == 0 ? NoInheritedNames : names;
    }

    /// <summary>
    /// Creates a callback that checks whether a base class (or any of its ancestors)
    /// has an Icon annotation, using the graph to resolve model names.
    /// Returns null if the graph is null (no inheritance checking possible).
    /// </summary>
    public static Func<string, string, bool>? CreateBaseClassHasIconCallback(DirectedGraph? graph)
    {
        if (graph == null) return null;

        // "Does this class, or anything it inherits from, have an icon" is a property of the class
        // alone, so it is answered once per class rather than once per class that extends it.
        // Without this the answer is recomputed — reparsing the class and re-running the extractor —
        // for every derived class, and the classes at the top of a hierarchy are exactly the ones
        // with the most derivations: in a library built on Modelica.Icons.* or a vendor's icon
        // package, the same handful of base classes are walked thousands of times.
        //
        // Shared across the parallel per-class checks, hence concurrent.
        var iconInChain = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var resolved = new ConcurrentDictionary<(string Name, string Context), string?>();

        return (baseClassName, currentModelFullId) =>
            HasIconInInheritanceChain(
                graph, baseClassName, currentModelFullId, new HashSet<string>(StringComparer.Ordinal),
                iconInChain, resolved);
    }

    /// <summary>
    /// Recursively checks whether a base class or any of its ancestors has an Icon annotation.
    /// </summary>
    private static bool HasIconInInheritanceChain(
        DirectedGraph graph, string baseClassName, string currentModelFullId, HashSet<string> visited,
        ConcurrentDictionary<string, bool> iconInChain,
        ConcurrentDictionary<(string, string), string?> resolvedNames)
        => Walk(graph, baseClassName, currentModelFullId, visited, iconInChain, resolvedNames).HasIcon;

    /// <summary>
    /// One step of the walk.
    ///
    /// <para><paramref name="Complete"/> reports whether the answer describes the class on its own
    /// merits, or whether the walk was cut short by meeting a name already on the current path — a
    /// cycle, which is invalid Modelica but must not be allowed to poison the cache with a
    /// truncated "no". Only complete answers are remembered.</para>
    /// </summary>
    private readonly record struct IconWalkResult(bool HasIcon, bool Complete)
    {
        public static IconWalkResult Found { get; } = new(true, true);
        public static IconWalkResult NotFound { get; } = new(false, true);
        public static IconWalkResult Truncated { get; } = new(false, false);

        /// <summary>A base nobody can look into: not reported, so it answers as if it had an icon.</summary>
        public static IconWalkResult CannotTell { get; } = new(true, true);
    }

    private static IconWalkResult Walk(
        DirectedGraph graph, string baseClassName, string currentModelFullId, HashSet<string> visited,
        ConcurrentDictionary<string, bool> iconInChain,
        ConcurrentDictionary<(string, string), string?> resolvedNames)
    {
        // Name resolution walks up the package hierarchy probing the graph, and the same
        // (name, context) pair recurs constantly across a library — cache it alongside the answer.
        var resolvedId = resolvedNames.GetOrAdd(
            (baseClassName, currentModelFullId),
            key => ResolveModelName(graph, key.Item1, key.Item2));

        // A base that resolves to nothing is one MLQT cannot see - a library not loaded, most often -
        // and may well draw an icon. Cannot tell is not reported (the three-state rule), so it counts
        // as having one; it is a settled answer, not a truncated one. A name the language itself
        // defines (ExternalObject, Real) is no such base: it is known, and draws nothing.
        if (resolvedId == null)
            return TypeResolver.IsPredefined(baseClassName) ? IconWalkResult.NotFound : IconWalkResult.CannotTell;

        if (iconInChain.TryGetValue(resolvedId, out var cached))
            return cached ? IconWalkResult.Found : IconWalkResult.NotFound;

        if (!visited.Add(resolvedId))
            return IconWalkResult.Truncated;

        var result = Resolve();
        if (result.Complete)
            iconInChain[resolvedId] = result.HasIcon;

        return result;

        IconWalkResult Resolve()
        {
            var node = graph.GetNode<ModelNode>(resolvedId);
            if (node == null)
                return IconWalkResult.NotFound;

            // Borrowed: this walks up an extends chain, so every class beyond the first is one
            // nobody asked for — and what the walk caches is the verdict, not the tree. See
            // ModelDefinition.Borrow.
            var extracted = node.Definition.Borrow(IconExtractor.ExtractIconWithInheritance);
            if (extracted == null)
                return IconWalkResult.NotFound;

            // This model directly has an Icon annotation
            if (extracted.Icon != null)
                return IconWalkResult.Found;

            // Recursively check this model's base classes
            var complete = true;
            foreach (var ancestorName in extracted.ExtendsClasses)
            {
                var ancestor = Walk(
                    graph, ancestorName, resolvedId, visited, iconInChain, resolvedNames);
                if (ancestor.HasIcon)
                    return IconWalkResult.Found;

                complete &= ancestor.Complete;
            }

            return complete ? IconWalkResult.NotFound : IconWalkResult.Truncated;
        }
    }

    /// <summary>
    /// An extends clause's base name, as written in <paramref name="currentModelFullId"/>, to the class it
    /// names - through <see cref="TypeResolver.ResolveBase"/>, the lookup every other reader uses.
    /// This had a lookup of its own, which tried the name at the root first, read no import and never
    /// matched a leading dot, so <c>extends .Modelica.Icons.Package</c> and
    /// <c>import Modelica.Icons; extends Icons.Package</c> found no base and were reported as having no
    /// icon.
    /// </summary>
    private static string? ResolveModelName(DirectedGraph graph, string rawName, string currentModelFullId) =>
        TypeResolver.ResolveBase(graph, currentModelFullId, rawName, imports: null, ancestors: null)?.Id;
}