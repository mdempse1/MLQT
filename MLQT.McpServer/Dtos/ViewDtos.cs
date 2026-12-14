namespace MLQT.McpServer.Dtos;

// DTOs for the "views" tools — token-efficient projections of a class so an agent can learn how to use
// it (or what it contains) without reading its full source. See ViewTools.

/// <summary>The public interface of a class: how to use it without reading its implementation. Parameters,
/// connectors, components, replaceable classes and the function signature include members inherited via
/// extends (each marked with the base class it came from) unless include_inherited is false.
/// Extends is the class's own extends clauses as written; Bases is every class it inherits from,
/// transitively, as full ids nearest first, and UnloadedBases each base written that does not resolve
/// ("Name, extended by Class"), so a chain cut short by a library not loaded does not read as complete.</summary>
public sealed record ClassInterfaceView(
    string Id,
    string Name,
    string ClassType,
    bool IsPartial,
    string? Description,
    IReadOnlyList<string> Extends,
    IReadOnlyList<ParameterView> Parameters,
    IReadOnlyList<ConnectorView> Connectors,
    IReadOnlyList<MemberView> PublicComponents,
    FunctionSignatureView? FunctionSignature,
    bool RecoveredFromDocumentation = false,
    IReadOnlyList<ReplaceableClassView>? ReplaceableClasses = null,
    IReadOnlyList<string>? Bases = null,
    IReadOnlyList<string>? UnloadedBases = null);

/// <summary>
/// A replaceable class of a class - <c>replaceable package Medium = PartialMedium</c> - which a user of
/// the class configures with a redeclaration, as a parameter is set with a modification. Type is the
/// class it is declared as, as written; Replaceable is false for one a <c>redeclare</c> without
/// <c>replaceable</c> fixed. RedeclaredTo is the class a redeclaration on the way down from this class
/// makes it (an extends clause's <c>redeclare package Medium = Water</c>): its id, or the name as written
/// when that class is not loaded; null when nothing redeclares it.
/// </summary>
public sealed record ReplaceableClassView(
    string Name,
    string? ClassType,
    string? Type,
    string? TypeModification,
    string? Description,
    string? InheritedFrom,
    bool Replaceable = true,
    string? RedeclaredTo = null);

/// <summary>A settable parameter/constant (or a function argument). InheritedFrom is the base class id
/// it comes from, or null if declared in the class itself. Default is the value it takes, and ModifiedIn
/// the class whose modification set it (null when it is the declaration's own); TypeModification
/// is any modification written on its type (e.g. "(min=0)"), which is a constraint, not a value.
/// ArraySubscripts are its dimensions as written (<c>Real[2] x[3]</c> is <c>[3, 2]</c>), null for a
/// scalar: without them a vector parameter or argument read as a scalar.
///
/// <para>Unit is only ever set for a class recovered from documentation, where the vendor's table
/// states it and there is no type to read it from. For a class read from source the unit lives in
/// the declared type, as Modelica writes it.</para></summary>
public sealed record ParameterView(
    string Name,
    string? Type,
    string? Variability,
    string? Default,
    string? TypeModification,
    string? Description,
    string? InheritedFrom,
    string? Unit = null,
    string? ModifiedIn = null,
    string? ArraySubscripts = null,
    string? RedeclaredTo = null);

/// <summary>A connector member (physical connector, or a causal signal port). ArraySubscripts are its
/// dimensions as written, null for a scalar: <c>RealInput u[n]</c> is a vector of ports, connected
/// element by element (<c>u[1]</c>) or whole to another <c>[n]</c>.</summary>
public sealed record ConnectorView(
    string Name,
    string? Type,
    string? Causality,
    string? Connection,
    bool TypeIsConnector,
    string? Description,
    string? InheritedFrom,
    string? Unit = null,
    string? Condition = null,
    string? ArraySubscripts = null,
    string? RedeclaredTo = null);

/// <summary>A public component that is neither a parameter nor a connector (e.g. a record field).
/// ArraySubscripts are its dimensions as written, null for a scalar. RedeclaredTo, here and on a
/// parameter or connector, is the class a redeclaration makes an inherited component in this class
/// (<c>extends Template(redeclare Diesel engine)</c>): its id, or the name as written when that class is
/// not loaded; null when nothing redeclares it, and Type is then what it is.</summary>
public sealed record MemberView(
    string Name,
    string? Type,
    string? Description,
    string? InheritedFrom,
    string? Unit = null,
    string? ArraySubscripts = null,
    string? RedeclaredTo = null);

/// <summary>A function's inputs and outputs, in declaration order.</summary>
public sealed record FunctionSignatureView(
    IReadOnlyList<ParameterView> Inputs,
    IReadOnlyList<ParameterView> Outputs);

/// <summary>One raw element from mlqt_get_class's elements view. InheritedFrom is the base class id it comes from,
/// or null if declared in the class itself. Condition is the expression a conditional component is
/// declared with, and such a component exists only where that expression is true. ModifiedIn is the
/// class whose modification set Default, or null when it is the declaration's own binding.
/// ArraySubscripts are the element's dimensions as written; Redeclarations are what its modification
/// replaces, keyed by the path to the element replaced.</summary>
public sealed record ClassElementView(
    string Kind,
    string Name,
    string? Type,
    string? Variability,
    string? Causality,
    string? Connection,
    string Visibility,
    string? Default,
    string? TypeModification,
    string? Description,
    string? ClassType,
    IReadOnlyList<string> Prefixes,
    IReadOnlyList<string> LeadingComments,
    int Line,
    string? Condition,
    string? InheritedFrom,
    string? ModifiedIn = null,
    string? ArraySubscripts = null,
    IReadOnlyDictionary<string, RedeclarationView>? Redeclarations = null);

/// <summary>What a redeclaration replaces an element with: ClassType is null when a component is
/// redeclared, and Type is null for a redeclared enumeration.</summary>
public sealed record RedeclarationView(
    string? ClassType,
    string? Type,
    string? TypeModification,
    string? ArraySubscripts);

/// <summary>Full element listing for a class.</summary>
public sealed record ClassElementsResult(
    string Id,
    int Count,
    IReadOnlyList<ClassElementView> Elements,
    bool RecoveredFromDocumentation = false);

/// <summary>
/// Documentation of a class: its description plus the Documentation annotation strings, and, when asked
/// for, each base's documentation, nearest base first (<see cref="Bases"/>). <see cref="MoreBases"/>
/// names the documented bases the size cap left out, <see cref="SkippedBases"/> counts those with nothing
/// to say - an icon class, an empty partial - and <see cref="UnloadedBases"/> names each base written
/// that does not resolve, so a chain cut short by a library not loaded does not read as complete.
/// </summary>
public sealed record ClassDocumentationResult(
    string Id,
    string Format,
    string? Description,
    string? Info,
    string? Revisions,
    IReadOnlyList<BaseDocumentation>? Bases = null,
    IReadOnlyList<string>? MoreBases = null,
    int? SkippedBases = null,
    IReadOnlyList<string>? UnloadedBases = null);

/// <summary>One base class's documentation in a class's documentation view: what it says, not its
/// revision history. In a call for several classes a base is given once: where an earlier class's view
/// already gave it, <see cref="GivenWith"/> names that class and the text is left out.</summary>
public sealed record BaseDocumentation(string ClassId, string? Description, string? Info, string? GivenWith = null);

/// <summary>A reference that these (best-effort) resolution rules could not resolve to a loaded class.
/// <c>Line</c> is the line in the class's own source; <c>FilePath</c>/<c>FileLine</c> are where that is on
/// disk, null for a class with no file.</summary>
public sealed record UnresolvedReference(
    string Name,
    string Kind,
    int Line,
    string? ClassId = null,
    string? FilePath = null,
    int? FileLine = null);

/// <summary>A class matched by mlqt_find, with where it matched and a short snippet.</summary>
public sealed record TextSearchItem(string Id, string Name, string ClassType, string MatchedIn, string Snippet);

/// <summary>The classes found, a page at a time; <c>Note</c> says when the reply's character budget, not the
/// limit, ended the page.</summary>
public sealed record TextSearchResult(int Total, int Count, IReadOnlyList<TextSearchItem> Items, int Offset = 0, string? Note = null);

/// <summary>A class matched by mlqt_find with match 'interface', with its parameter/connector counts.</summary>
public sealed record InterfaceSearchItem(
    string Id, string Name, string ClassType, int ParameterCount, int ConnectorCount, bool HasExperiment);

/// <summary>The classes found, a page at a time; <c>Note</c> says when the reply's character budget, not the
/// limit, ended the page.</summary>
public sealed record InterfaceSearchResult(int Total, int Count, IReadOnlyList<InterfaceSearchItem> Items, int Offset = 0, string? Note = null);

/// <summary>A component's diagram placement: its bounding extent [x1,y1,x2,y2] and optional rotation.</summary>
/// <summary>
/// A component on a class's diagram. Extent is [x1,y1,x2,y2] in the diagram's own coordinates, with
/// any <c>origin</c> from the Placement already added in; InheritedFrom names the base class that
/// declared it, or is null when the class declares it itself. Type is the type as declared;
/// RedeclaredTo is the class a redeclaration makes it in this class - an extends clause's
/// <c>redeclare</c>, or a replaceable class redeclared - which is the class the diagram draws: its id,
/// or the name as the redeclaration wrote it when that class is not loaded. Null when nothing
/// redeclares it. ArraySubscripts are the component's dimensions as written, null for a scalar: an
/// array of components is one box on a diagram, and its connections name an element (<c>r[1].p</c>).
/// </summary>
public sealed record DiagramComponent(
    string Name, string? Type, IReadOnlyList<int>? Extent, int? Rotation, string? InheritedFrom = null,
    string? RedeclaredTo = null, string? ArraySubscripts = null);

/// <summary>The diagram layout of a class: its components' placements plus its connections, and what is
/// wrong with the lines its own connections are drawn with (empty when nothing is).</summary>
public sealed record DiagramLayoutResult(
    string ClassId,
    IReadOnlyList<DiagramComponent> Components,
    IReadOnlyList<ConnectionView> Connections,
    IReadOnlyList<RouteFault>? RouteFaults = null);

/// <summary>
/// One thing wrong with the line a <c>connect(PortA, PortB)</c> is drawn with. Kind is one of
/// throughComponent (a segment crosses a component's box; Other names it - and a base class's line
/// through one of the class's own components is reported under the base's connect), onAnotherLine (a
/// segment lies along a line of a connection not joined to this one, the class's own or a base's; Other
/// is that connect), endOffConnector (an end
/// of the line is not where the connector is drawn; Other is the port), diagonal (a segment is neither
/// horizontal nor vertical) and noLine (both ends are placed but the connect has no Line, so other tools
/// draw nothing for it). Detail says where, in diagram coordinates.
/// </summary>
public sealed record RouteFault(string PortA, string PortB, string Kind, string? Other, string Detail);

/// <summary>A connect(a, b) equation. <paramref name="Within"/> is null for one written directly in an
/// equation section, and otherwise the for/if/when branches it is inside, outermost first
/// (<c>["for i in 1:n"]</c>) - the ports of a connect in a loop are subscripted by its indices.</summary>
public sealed record ConnectionView(string PortA, string PortB, IReadOnlyList<string>? Within = null)
{
    public static ConnectionView Of(ModelicaParser.DataTypes.ConnectClause clause)
        => new(clause.PortA, clause.PortB, clause.IsNested ? clause.Within : null);
}

/// <summary>The connections in a class: its own, plus base classes that themselves contain connections
/// (behavior is not merged — query those bases directly to see their connections).</summary>
public sealed record ConnectionsResult(
    string ClassId,
    IReadOnlyList<ConnectionView> Connections,
    IReadOnlyList<string> BasesWithConnections);

/// <summary>An equation or statement plus any // or /* */ comments written immediately before it.</summary>
public sealed record BehaviorLineView(string Text, IReadOnlyList<string> LeadingComments);

/// <summary>
/// The behavior a class declares itself, and under <see cref="BasesWithBehavior"/> the behavior of each
/// base class that declares some, nearest base first, each under its own class id - so one call gives
/// everything the class does, as the documentation view gives everything written about it. A base's
/// behavior stays labelled with that base rather than merged into the class's own lists, since where an
/// equation is written is what an edit needs. A long chain is cut at a size cap and the rest named under
/// <see cref="MoreBases"/>; a base written in an extends clause that does not resolve is named under
/// <see cref="UnloadedBases"/>, since without it the chain read as complete.
/// </summary>
public sealed record ClassBehaviorResult(
    string ClassId,
    IReadOnlyList<BehaviorLineView> Equations,
    IReadOnlyList<ConnectionView> Connections,
    IReadOnlyList<BehaviorLineView> Statements,
    IReadOnlyList<BaseBehavior> BasesWithBehavior,
    IReadOnlyList<string>? MoreBases = null,
    IReadOnlyList<string>? UnloadedBases = null);

/// <summary>One base class's own behavior in a class's behavior view; a kind it has none of is left out.
/// In a call for several classes a base is given once: where an earlier class's view already gave it,
/// <see cref="GivenWith"/> names that class and the lists are left out.</summary>
public sealed record BaseBehavior(
    string ClassId,
    IReadOnlyList<BehaviorLineView>? Equations,
    IReadOnlyList<ConnectionView>? Connections,
    IReadOnlyList<BehaviorLineView>? Statements,
    string? GivenWith = null);

/// <summary>Result of mlqt_check's references check: <c>Id</c> is the class or library checked,
/// <c>Checked</c> the references looked at across <c>ClassesChecked</c> classes, and <c>Unresolved</c> one page
/// (<c>Offset</c>, <c>Count</c>) of the <c>UnresolvedCount</c> that did not resolve. <c>Unreadable</c> names the
/// classes in scope whose source would not parse, so could not be looked at.</summary>
public sealed record ReferenceValidationResult(
    string Id,
    int Checked,
    int UnresolvedCount,
    IReadOnlyList<UnresolvedReference> Unresolved,
    string Note,
    int ClassesChecked = 1,
    int Offset = 0,
    int Count = 0,
    IReadOnlyList<string>? Unreadable = null);
