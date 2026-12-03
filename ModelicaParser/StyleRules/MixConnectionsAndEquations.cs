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

    /// <summary>Every name those conditions use (<c>use_u</c>).</summary>
    public HashSet<string> ConditionNames { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Visitor that checks equation sections don't mix connect statements and equations.
///
/// <para>A conditional connector is not mixing (MLS 4.4.5): Modelica gives a component declared
/// <c>if use_u</c> no equations of its own, so the library wires it to an internal one with a connect,
/// and supplies that internal one's value with an equation where the component is switched off -
/// <c>connect(u, u_internal); if not use_u then u_internal = u_fixed; end if;</c> - which is how
/// MSL's <c>useSupport</c> and <c>use_..._in</c> blocks are written. So a connect naming a conditional
/// component does not count as a connection here, and an equation inside an <c>if</c> whose condition
/// uses a name a component's condition uses does not count as an equation.</para>
/// </summary>
public class MixConnectionsAndEquations : VisitorWithModelNameTracking
{
    private readonly Stack<Tracker> _tracker = new();
    private bool _isInitial = false;

    // How many if-equations around the current equation choose by a conditional component's condition.
    private int _inConditionalBranch;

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
            tracker.ConditionNames.UnionWith(NamesIn(condition.expression()));
        }
        return base.VisitComponent_declaration(context);
    }

    public override object? VisitIf_equation([NotNull] modelicaParser.If_equationContext context)
    {
        if (_tracker.Count == 0)
            return base.VisitIf_equation(context);

        var names = _tracker.Peek().ConditionNames;
        var conditions = context.elseif_equation().Select(e => e.expression()).Prepend(context.expression());
        var choosesByAComponentCondition = names.Count > 0 && conditions.Any(c => NamesIn(c).Any(names.Contains));

        if (choosesByAComponentCondition)
            _inConditionalBranch++;
        try
        {
            return base.VisitIf_equation(context);
        }
        finally
        {
            if (choosesByAComponentCondition)
                _inConditionalBranch--;
        }
    }

    /// <summary>The identifiers written in <paramref name="tree"/>.</summary>
    private static IEnumerable<string> NamesIn(IParseTree tree)
    {
        if (tree is ITerminalNode terminal)
        {
            if (terminal.Symbol.Type == modelicaLexer.IDENT)
                yield return terminal.GetText();
            yield break;
        }
        for (int i = 0; i < tree.ChildCount; i++)
            foreach (var name in NamesIn(tree.GetChild(i)))
                yield return name;
    }

    public override object? VisitEquation([NotNull] modelicaParser.EquationContext context)
    {
        if (!_isInitial)
        {
            var thisClassTracker = _tracker.Peek();
            if (context.connect_clause() is { } connect)
            {
                var wiresAConditionalComponent = connect.component_reference()
                    .Any(r => thisClassTracker.ConditionalComponents.Contains(r.IDENT(0).GetText()));
                if (!wiresAConditionalComponent)
                    thisClassTracker.FoundConnection = true;
            }
            else if (context.simple_expression() != null && _inConditionalBranch == 0)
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
