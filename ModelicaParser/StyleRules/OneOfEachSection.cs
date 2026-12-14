using Antlr4.Runtime.Misc;
using Antlr4.Runtime.Tree;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;

namespace ModelicaParser.StyleRules;

/// <summary>
/// Visitor that checks there is no more than one of public, protected, equation and algorithm sections.
/// </summary>
public class OneOfEachSection : VisitorWithModelNameTracking
{
    private readonly bool _oneOfEachSection;
    private readonly bool _allowEquationAndAlgorithm;

    /// <summary>
    /// Creates a new instance with the specified options and optional base package prefix.
    /// </summary>
    /// <param name="oneOfEachSection">Report a second public, protected, equation, algorithm, initial
    /// equation or initial algorithm section. One switch, as the setting is: the four flags this took
    /// were always given the same value.</param>
    /// <param name="allowEquationAndAlgorithm">Allow both equation and algorithm sections.</param>
    /// <param name="basePackage">The package prefix to use when the code doesn't have a within clause.</param>
    public OneOfEachSection(
        bool oneOfEachSection,
        bool allowEquationAndAlgorithm,
        string basePackage = "") : base(basePackage)
    {
        _oneOfEachSection = oneOfEachSection;
        _allowEquationAndAlgorithm = allowEquationAndAlgorithm;
    }

    /// <summary>
    /// The constructor this class had before its four section flags became one, kept for a release so
    /// code built against it still compiles (<c>CODING_GUIDELINES.md</c> §Public API).
    /// </summary>
    /// <param name="onePublicSection">Report a second public section.</param>
    /// <param name="oneProtectedSection">Report a second protected section.</param>
    /// <param name="oneEquationSection">Report a second equation or algorithm section.</param>
    /// <param name="oneInitialEquationSection">Report a second initial equation or algorithm section.</param>
    /// <param name="allowEquationAndAlgorithm">Allow both equation and algorithm sections.</param>
    /// <param name="basePackage">The package prefix to use when the code doesn't have a within clause.</param>
    /// <exception cref="NotSupportedException">The four flags differ, which the rule no longer supports.</exception>
    [Obsolete("Use OneOfEachSection(bool oneOfEachSection, bool allowEquationAndAlgorithm, string basePackage). Removed in the release after 2026.7.")]
    public OneOfEachSection(
        bool onePublicSection,
        bool oneProtectedSection,
        bool oneEquationSection,
        bool oneInitialEquationSection,
        bool allowEquationAndAlgorithm,
        string basePackage = "")
        : this(onePublicSection, allowEquationAndAlgorithm, basePackage)
    {
        if (oneProtectedSection != onePublicSection || oneEquationSection != onePublicSection
            || oneInitialEquationSection != onePublicSection)
            throw new NotSupportedException("The four section flags are one setting now; give them all the same value.");
    }

    public override object? VisitComposition([NotNull] modelicaParser.CompositionContext context)
    {
        var children = context.children;
        if (children == null)
            return base.VisitComposition(context);

        var tracker = new SectionTracker();
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];

            // Asked of the node, never of its text - see SectionKeyword. This loop was 59% of coverage
            // measurement on a large user library and the whole of this rule's cost.
            var keyword = SectionKeyword.Of(child);
            if (keyword == "public")
            {
                CheckPublicSection(context, tracker);
                tracker.PublicSection++;
            }
            else if (keyword == "protected")
            {
                CheckProtectedSection(context, tracker);
                tracker.ProtectedSection++;
            }
            else if (child is modelicaParser.Equation_sectionContext)
            {
                CheckEquationSection(context, tracker, child.GetChild(0).GetText() == "initial");
            }
            else if (child is modelicaParser.Algorithm_sectionContext)
            {
                CheckAlgorithmSection(context, tracker, child.GetChild(0).GetText() == "initial");
            }
            else if (child is modelicaParser.Element_listContext elements && HasAnyToken(elements) &&
                     tracker.PublicSection == 0 && tracker.ProtectedSection == 0)
            {
                tracker.PublicSection++;
            }
        }

        return base.VisitComposition(context);
    }

    /// <summary>
    /// Whether any token was matched under <paramref name="node"/> — what <c>GetText().Length &gt; 0</c>
    /// answered, without building the text. Stops at the first token, so an element list costs one
    /// step, not its whole length. An element list of comments alone still counts, as it did.
    /// </summary>
    private static bool HasAnyToken(IParseTree node)
    {
        if (node is ITerminalNode)
            return true;

        for (var i = 0; i < node.ChildCount; i++)
            if (HasAnyToken(node.GetChild(i)))
                return true;

        return false;
    }

    private void CheckPublicSection(modelicaParser.CompositionContext context, SectionTracker tracker)
    {
        if (tracker.PublicSection == 1 && _oneOfEachSection)
        {
            AddFinding(context.Start.Line, "This class contains more than 1 public section", RuleIds.OneOfEachSection);
        }
    }

    private void CheckProtectedSection(modelicaParser.CompositionContext context, SectionTracker tracker)
    {
        if (tracker.ProtectedSection == 1 && _oneOfEachSection)
        {
            AddFinding(context.Start.Line, "This class contains more than 1 protected section", RuleIds.OneOfEachSection);
        }
    }

    private void CheckEquationSection(modelicaParser.CompositionContext context, SectionTracker tracker, bool isInitial)
    {
        if (isInitial)
        {
            if (tracker.InitialEquationSection == 1 && _oneOfEachSection)
            {
                AddFinding(context.Start.Line, "This class contains more than 1 initial equation section", RuleIds.OneOfEachSection);
            }
            if (tracker.InitialAlgorithmSection > 0)
                ReportInitialMix(context, tracker);
            tracker.InitialEquationSection++;
        }
        else
        {
            if (tracker.EquationSection == 1 && _oneOfEachSection)
            {
                AddFinding(context.Start.Line, "This class contains more than 1 equation section", RuleIds.OneOfEachSection);
            }
            if (tracker.AlgorithmSection > 0)
                ReportMix(context, tracker);
            tracker.EquationSection++;
        }
    }

    private void CheckAlgorithmSection(modelicaParser.CompositionContext context, SectionTracker tracker, bool isInitial)
    {
        if (isInitial)
        {
            if (tracker.InitialAlgorithmSection == 1 && _oneOfEachSection)
            {
                AddFinding(context.Start.Line, "This class contains more than 1 initial algorithm section", RuleIds.OneOfEachSection);
            }
            if (tracker.InitialEquationSection > 0)
                ReportInitialMix(context, tracker);
            tracker.InitialAlgorithmSection++;
        }
        else
        {
            if (tracker.AlgorithmSection == 1 && _oneOfEachSection)
            {
                AddFinding(context.Start.Line, "This class contains more than 1 algorithm section", RuleIds.OneOfEachSection);
            }
            if (tracker.EquationSection > 0)
                ReportMix(context, tracker);
            tracker.AlgorithmSection++;
        }
    }

    // Once a class, whichever kind came first and however many of it there were. Asked as "exactly one
    // of the other kind so far", which missed `algorithm; algorithm; equation`, and reported
    // `equation; algorithm; equation` twice.
    private void ReportMix(modelicaParser.CompositionContext context, SectionTracker tracker)
    {
        if (_allowEquationAndAlgorithm || tracker.MixReported)
            return;
        tracker.MixReported = true;
        AddFinding(context.Start.Line, "This class contains both an algorithm and an equation section", RuleIds.DontMixEquationAndAlgorithm);
    }

    private void ReportInitialMix(modelicaParser.CompositionContext context, SectionTracker tracker)
    {
        if (_allowEquationAndAlgorithm || tracker.InitialMixReported)
            return;
        tracker.InitialMixReported = true;
        AddFinding(context.Start.Line, "This class contains both an initial algorithm and an initial equation section", RuleIds.DontMixEquationAndAlgorithm);
    }
}
