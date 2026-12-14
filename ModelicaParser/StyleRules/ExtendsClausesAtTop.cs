using Antlr4.Runtime.Misc;
using ModelicaParser.DataTypes;

namespace ModelicaParser.StyleRules;

/// <summary>
/// Visitor that checks extends clauses are placed at the top of class definitions.
/// </summary>
public class ExtendsClausesAtTop : VisitorWithModelNameTracking
{
    private readonly Stack<bool> _foundOtherElement = new();
    private bool _foundExtends;

    /// <summary>
    /// Creates a new instance with an optional base package prefix. Imports come first and extends
    /// clauses next, the order <c>MLQT.Style.ImportStatementsFirst</c> governs and the formatter
    /// writes. An <c>extendsFirst</c> switch that put extends ahead of imports was removed: no caller
    /// ever passed true, and the formatter has no such order.
    /// </summary>
    /// <param name="basePackage">The package prefix to use when the code doesn't have a within clause</param>
    public ExtendsClausesAtTop(string basePackage = "") : base(basePackage)
    {
    }

    /// <summary>
    /// The constructor this class had before <c>extendsFirst</c> was removed, kept for a release so code
    /// built against it still compiles (<c>CODING_GUIDELINES.md</c> §Public API).
    /// </summary>
    /// <param name="extendsFirst">Must be false: the order it asked for no longer exists.</param>
    /// <param name="basePackage">The package prefix to use when the code doesn't have a within clause</param>
    /// <exception cref="NotSupportedException"><paramref name="extendsFirst"/> is true.</exception>
    [Obsolete("Use ExtendsClausesAtTop(string basePackage). extendsFirst is gone: imports always come first. Removed in the release after 2026.7.")]
    public ExtendsClausesAtTop(bool extendsFirst, string basePackage = "") : this(basePackage)
    {
        if (extendsFirst)
            throw new NotSupportedException("Extends clauses before imports is no longer an order MLQT checks or writes.");
    }

    protected override void OnClassEntered()
    {
        _foundOtherElement.Push(false);
        _foundExtends = false;
    }

    protected override void OnClassExited()
    {
        _foundOtherElement.Pop();
    }

    public override object? VisitElement([NotNull] modelicaParser.ElementContext context)
    {
        if (context.import_clause() != null)
        {
            if (_foundExtends)
            {
                AddFinding(context.Start.Line,
                    "This class does not have its import statements before its extends clauses",
                    RuleIds.ExtendsAtTop);
            }
        }
        else if (context.extends_clause() != null)
        {
            _foundExtends = true;
            // A record's extends clause stays where it stands among its fields, because that is
            // where its inherited fields go in the constructor's inputs - and the formatter leaves it
            // there, so reporting it would ask for a fix the formatter refuses to make (B378).
            if (_foundOtherElement.Peek() && !InARecord(context))
            {
                AddFinding(context.Start.Line,
                    "This class does not have its extends clauses at the top of the class",
                    RuleIds.ExtendsAtTop);
            }
        }
        else
        {
            if (!_foundOtherElement.Peek()) {
                _foundOtherElement.Pop();
                _foundOtherElement.Push(true);
            }
        }
        return base.VisitElement(context);
    }

    private static bool InARecord(modelicaParser.ElementContext element) =>
        element.Parent?.Parent is modelicaParser.CompositionContext composition
        && Helpers.DeclarationKinds.KeepsSourceOrder(composition);
}
