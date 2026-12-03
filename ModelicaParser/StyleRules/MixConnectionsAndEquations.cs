using Antlr4.Runtime.Misc;
using Antlr4.Runtime.Tree;
using ModelicaParser.DataTypes;

namespace ModelicaParser.StyleRules;

internal class Tracker
{
    public bool FoundConnection {get;set;}= false;
    public bool FoundEquation {get;set;}= false;
    public bool LoggedError {get;set;}= false;

    /// <summary>The components declared with a condition (<c>RealInput u if use_u</c>).</summary>
    public HashSet<string> ConditionalComponents { get; } = new(StringComparer.Ordinal);

    /// <summary>Those components' conditions, as their tokens with nothing between them (<c>use_u</c>).</summary>
    public HashSet<string> Conditions { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Visitor that checks equation sections don't mix connect statements and equations.
///
/// <para>A conditional connector is not mixing (MLS 4.4.5): Modelica gives a component declared
/// <c>if use_u</c> no equations of its own, so the library wires it to an internal one with a connect,
/// and supplies that internal one's value with an equation where the component is switched off -
/// <c>connect(u, u_internal); if not use_u then u_internal = u_fixed; end if;</c> - which is how
/// MSL's <c>useSupport</c> and <c>use_..._in</c> blocks are written. So exactly that is excused and no
/// more: a connect between two plain names, one of them a conditional component, does not count as a
/// connection, and an equation counts as none only in the branch where a component is switched off -
/// <c>if not use_u</c>, or the <c>else</c> of <c>if use_u</c>. A connect from a conditional component
/// into a subcomponent, or an equation in the branch where it is on, is ordinary wiring and ordinary
/// equations, and still mixes.</para>
/// </summary>
public class MixConnectionsAndEquations : VisitorWithModelNameTracking
{
    private readonly Stack<Tracker> _tracker = new();
    private bool _isInitial = false;

    // How many if-branches around the current equation are where a conditional component is off.
    private int _inSwitchedOffBranch;

    /// <summary>
    /// Creates a new instance with an optional base package prefix.
    /// </summary>
    /// <param name="basePackage">The package prefix to use when the code doesn't have a within clause</param>
    public MixConnectionsAndEquations(string basePackage = "") : base(basePackage) { }

    protected override void OnClassEntered()
    {
        _tracker.Push(new Tracker());
    }

    protected override void OnClassExited()
    {
        _tracker.Pop();
    }

    public override object? VisitEquation_section([NotNull] modelicaParser.Equation_sectionContext context)
    {
        if (context.GetChild(0).GetText() == "initial")
            _isInitial = true;
        else
            _isInitial = false;

        return base.VisitEquation_section(context);
    }

    public override object? VisitComponent_declaration([NotNull] modelicaParser.Component_declarationContext context)
    {
        if (context.condition_attribute() is { } condition && _tracker.Count > 0)
        {
            var tracker = _tracker.Peek();
            tracker.ConditionalComponents.Add(context.declaration().IDENT().GetText());
            tracker.Conditions.Add(condition.expression().GetText());
        }
        return base.VisitComponent_declaration(context);
    }

    public override object? VisitIf_equation([NotNull] modelicaParser.If_equationContext context)
    {
        if (_tracker.Count == 0 || _tracker.Peek().Conditions.Count == 0)
            return base.VisitIf_equation(context);

        // Branch by branch, so only the one where a component is off is excused.
        var conditions = _tracker.Peek().Conditions;
        VisitBranch(SwitchesOff(context.expression(), conditions), context.equation_or_comment());
        foreach (var elseIf in context.elseif_equation())
            VisitBranch(SwitchesOff(elseIf.expression(), conditions), elseIf.equation_or_comment());
        if (context.else_equation() is { } otherwise)
            VisitBranch(context.elseif_equation().Length == 0 && conditions.Contains(context.expression().GetText()),
                otherwise.equation_or_comment());
        return null;
    }

    private void VisitBranch(bool switchedOff, IEnumerable<IParseTree> equations)
    {
        if (switchedOff)
            _inSwitchedOffBranch++;
        try
        {
            foreach (var equation in equations)
                Visit(equation);
        }
        finally
        {
            if (switchedOff)
                _inSwitchedOffBranch--;
        }
    }

    /// <summary>Whether <paramref name="condition"/> is <c>not</c> one of a component's conditions:
    /// the branch it opens is where that component does not exist.</summary>
    private static bool SwitchesOff(modelicaParser.ExpressionContext condition, HashSet<string> conditions)
    {
        if (condition.Start.Text != "not")
            return false;
        // GetText joins the tokens, so 'not use_u' is "notuse_u" and 'not (a and b)' "not(aandb)".
        var negated = condition.GetText()[3..];
        if (negated.Length > 1 && negated[0] == '(' && negated[^1] == ')')
            negated = negated[1..^1];
        return conditions.Contains(negated);
    }

    public override object? VisitEquation([NotNull] modelicaParser.EquationContext context)
    {
        if (!_isInitial)
        {
            var thisClassTracker = _tracker.Peek();
            if (context.connect_clause() is { } connect)
            {
                // connect(u, u_internal): two plain names, one a conditional component.
                var references = connect.component_reference();
                var wiresAConditionalComponent =
                    references.All(r => r.IDENT().Length == 1 && r.array_subscripts().Length == 0)
                    && references.Any(r => thisClassTracker.ConditionalComponents.Contains(r.IDENT(0).GetText()));
                if (!wiresAConditionalComponent)
                    thisClassTracker.FoundConnection = true;
            }
            else if (context.simple_expression() != null && _inSwitchedOffBranch == 0)
                thisClassTracker.FoundEquation = true;

            if (thisClassTracker.FoundConnection && thisClassTracker.FoundEquation && !thisClassTracker.LoggedError)
            {
                AddFinding(context.Start.Line, "This class contains both equations and connect equations", RuleIds.DontMixConnections);
                thisClassTracker.LoggedError = true;
            }
        }
        return base.VisitEquation(context);
    }
}
