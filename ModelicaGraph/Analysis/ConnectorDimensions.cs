using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ModelicaGraph.DataTypes;

namespace ModelicaGraph.Analysis;

/// <summary>
/// Whether the two arguments of a <c>connect</c> have the same dimensions, which MLS 3.7 §9.3
/// requires of them: a scalar connector joins a scalar, a vector of three joins a vector of three.
/// Part of <c>MLQT.Connection.Incompatible</c>, so the MCP server's <c>add_connection</c> refuses
/// exactly what the rule reports.
/// </summary>
/// <remarks>
/// <para><b>An argument's dimensions</b> are those of each component it names, in order, less the
/// ones its subscripts index away: in <c>r[2].p</c>, where <c>Resistor r[3]</c> and <c>Pin p</c>, the
/// <c>[2]</c> picks one resistor and the argument is a scalar; in <c>r.p</c> it is a vector of three
/// pins. A component's own dimensions are its declaration's (<c>Real[2] x[3]</c> is <c>[3, 2]</c>,
/// the name's first), then its type's: <c>type Vector3 = Real[3]</c>, or <c>connector RealVector =
/// input Real[3]</c>, makes every component of that type a vector, and an alias of an alias adds the
/// base's after its own. A subscript that is a range (<c>1:2</c>), a <c>:</c> or an array literal
/// (<c>{1, 3}</c>) keeps its dimension; an integer, a <c>for</c> iterator, <c>end</c> or a scalar
/// Integer component takes it away.</para>
///
/// <para><b>Three states, as the rest of the rule.</b> The number of dimensions is compared when both
/// are known; a size only where both sides evaluate to an integer - a literal, or a parameter whose
/// value is one, as the instance has it (<c>mimo(nin = 3)</c> makes <c>mimo.u[nin]</c> three). A
/// parameter of the class being checked counts only when it is <c>final</c> or a constant, because
/// whoever uses the class sets the rest. Anything it cannot place - a type that does not resolve, a
/// subscript it cannot classify, a size given as <c>:</c> or an expression - is "cannot tell" for that
/// part, never a mismatch, and a port on a conditional component is not judged at all: where the
/// component is switched off, the connect does not exist.</para>
///
/// <para><b>What is not compared</b>: the dimensions of a connector's members. <see cref="ConnectorSignature"/>
/// compares members by name only, and a member of three against a member of one is left to it.</para>
/// </remarks>
internal sealed partial class ConnectorDimensions(DirectedGraph graph, TypeResolver.AncestorCache? ancestors = null)
{
    /// <summary>One dimension of an argument: as written, and its size where that is known.</summary>
    internal readonly record struct Dimension(string Written, int? Size)
    {
        public override string ToString() => Size is { } size ? size.ToString(CultureInfo.InvariantCulture) : Written;
    }

    private readonly ConcurrentDictionary<string, IReadOnlyList<string>?> _typeDimensions = new(StringComparer.Ordinal);

    /// <summary>
    /// Why <paramref name="portA"/> and <paramref name="portB"/> cannot be connected for their
    /// dimensions - a sentence naming both - or null when they agree or MLQT cannot tell.
    /// </summary>
    /// <param name="references">What resolves the references written in the class the connect is in.</param>
    /// <param name="within">The <c>for</c>/<c>if</c>/<c>when</c> branches the connect is in, as
    /// <see cref="ModelicaParser.DataTypes.ConnectClause.Within"/> gives them: a <c>for</c>'s iterators
    /// are scalar subscripts.</param>
    public string? Mismatch(ComponentReferences references, string portA, string portB, IReadOnlyList<string> within)
    {
        var iterators = IteratorsOf(within);
        var (a, errorA) = Of(references, portA, iterators);
        var (b, errorB) = Of(references, portB, iterators);
        if ((errorA ?? errorB) is { } error)
            return error;
        if (a is null || b is null)
            return null;

        if (a.Count == b.Count
            && !a.Zip(b).Any(d => d.First.Size is { } x && d.Second.Size is { } y && x != y))
            return null;

        return $"{portA} is {Describe(a)} and {portB} is {Describe(b)}";
    }

    /// <summary>"a scalar", or "an array [3, n]".</summary>
    internal static string Describe(IReadOnlyList<Dimension> dimensions) =>
        dimensions.Count == 0 ? "a scalar" : $"an array [{string.Join(", ", dimensions)}]";

    /// <summary>
    /// The dimensions of one connect argument. Both null when MLQT cannot tell what they are: the
    /// reference does not resolve, something on it is decided by a redeclaration, a type on it does not
    /// resolve, or a subscript cannot be classified. <c>Error</c> when the argument is wrong by itself:
    /// more subscripts on a component than it has dimensions.
    /// </summary>
    internal (List<Dimension>? Dimensions, string? Error) Of(
        ComponentReferences references, string port, IReadOnlySet<string> iterators)
    {
        if (Segments(port) is not { } segments
            || references.Resolve(port) is not { QualifierSegments: 0 } resolved
            || resolved.Path.Count != segments.Count
            || ConnectorSignature.IsDecidedByRedeclaration(graph, resolved)
            // A connect to a component that is switched off is dropped (MLS §4.4.5), dimensions and
            // all: Buildings wires a replicator of one to a room's `uSha[nConExtWin] if haveShade`,
            // sized four, which exists only where the room has shades.
            || resolved.Path.Any(step => step.Element.Condition is not null))
            return (null, null);

        var result = new List<Dimension>();
        for (var k = 0; k < segments.Count; k++)
        {
            var step = resolved.Path[k];
            if (DeclaredDimensions(references, step) is not var (own, fromType))
                return (null, null);

            // The prefix this segment's names are members of: `mimo` for `mimo.u[nin]`'s `nin`.
            // A declaration's dimensions are expressions in the class that declares it, which the
            // instance's modifications reach; a type's are in that type's own scope, and only a
            // literal among them is read.
            var prefix = string.Join('.', segments.Take(k).Select(s => s.Name));
            var declared = own.Select(d => new Dimension(d, SizeOf(references, prefix, d)))
                .Concat(fromType.Select(d => new Dimension(d, Literal(d))))
                .ToList();

            var written = segments[k].Subscripts;
            if (written.Count > declared.Count)
            {
                // Indexing past a component's dimensions is a mistake of its own, and a certain one:
                // every dimension the component has is known here.
                return (null, $"{port} gives {segments[k].Name} {written.Count} subscript(s), but it has " +
                              (declared.Count == 0 ? "none: it is a scalar" : $"{declared.Count} dimension(s), [{string.Join(", ", declared)}]"));
            }

            for (var i = 0; i < declared.Count; i++)
            {
                var size = declared[i].Size;
                if (i >= written.Count)
                {
                    result.Add(declared[i]);
                    continue;
                }

                switch (Classify(references, written[i], iterators, size))
                {
                    case { Kind: SubscriptKind.Scalar }:
                        break;
                    case { Kind: SubscriptKind.Slice } slice:
                        result.Add(new Dimension(written[i], slice.Size));
                        break;
                    default:
                        return (null, null);
                }
            }
        }
        return (result, null);
    }

    /// <summary>
    /// A component's dimensions as written: its declaration's, then its type's. Null when its type is
    /// neither predefined nor resolved, so its dimensions are not all known.
    /// </summary>
    private (IReadOnlyList<string> Own, IReadOnlyList<string> FromType)? DeclaredDimensions(
        ComponentReferences references, ResolvedElement step)
    {
        var own = SplitDimensions(step.Element.ArraySubscripts);
        if (TypeResolver.IsPredefined(step.Element.Type))
            return (own, []);
        return references.TypeOf(step) is { } type && TypeDimensions(type, 0) is { } fromType
            ? (own, fromType)
            : null;
    }

    private static int? Literal(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null;

    /// <summary>
    /// The dimensions a class gives every component of it: a short class's subscripts, then its
    /// base's. A long class gives none. Null when a base on the way does not resolve.
    /// </summary>
    private IReadOnlyList<string>? TypeDimensions(ModelNode node, int depth)
    {
        if (depth > 16 || node.IsParseFailurePlaceholder)
            return null;
        if (_typeDimensions.TryGetValue(node.Id, out var known))
            return known;

        var computed = ComputeTypeDimensions(node, depth);
        _typeDimensions[node.Id] = computed;
        return computed;
    }

    private IReadOnlyList<string>? ComputeTypeDimensions(ModelNode node, int depth)
    {
        // An encrypted class's declaration is MLQT's own synthesis, which says nothing about its
        // dimensions.
        if (node.IsExternalStub)
            return null;

        var (isShort, own) = node.Definition.Borrow<(bool, IReadOnlyList<string>)>(
            tree => tree.class_definition() is [var c, ..] && c.class_specifier()?.short_class_specifier() is { } spec
                ? (true, spec.array_subscripts()?.subscript_().Select(s => s.GetText()).ToList() ?? [])
                : (false, []),
            (false, []));
        if (!isShort)
            return [];

        var bases = ClassImports.BasesOf(node.Definition);
        if (bases.Count != 1)
            return own;   // an enumeration
        if (TypeResolver.IsPredefined(bases[0]))
            return own;

        return ClassElementResolver.ResolveBaseOf(graph, node, bases[0], ClassImports.For(node.Definition), ancestors) is { } baseNode
               && baseNode.Id != node.Id
               && TypeDimensions(baseNode, depth + 1) is { } fromBase
            ? [.. own, .. fromBase]
            : null;
    }

    /// <summary>
    /// The size of a dimension written <paramref name="text"/> in the class <paramref name="prefix"/>
    /// is an instance of - the connect's own class when it is empty - or null when it does not evaluate.
    /// </summary>
    private static int? SizeOf(ComponentReferences references, string prefix, string text) =>
        Evaluate(references, prefix, text.Trim(), depth: 0);

    private static int? Evaluate(ComponentReferences references, string prefix, string text, int depth)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var literal))
            return literal;
        if (depth > 4 || !SimpleName().IsMatch(text))
            return null;

        // A parameter, as the instance has it: the reference walks through each component on the
        // way, so a modification on any of them (`mimo(nin = 3)`) gives its value.
        var reference = prefix.Length == 0 ? text : $"{prefix}.{text}";
        if (references.Resolve(reference) is not { Element: var element } resolved
            || element.Element.Variability is not ("parameter" or "constant")
            || element.Element.DefaultValue is not { } value)
            return null;

        // A parameter of the class being checked is whatever the class that uses it sets it to: its
        // default decides nothing unless it is final or a constant. Buildings' rooms declare
        // `ports[nPorts]` with nPorts = 0 for a tool's connector sizing, and wire ports two at a time
        // inside, which every instance makes valid. A component's parameter is what this class
        // gives it, or its type's default.
        if (resolved.Path.Count == 1
            && element.Element.Variability != "constant"
            && !element.Element.Prefixes.Contains("final"))
            return null;

        value = value.Trim();
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number;

        // A value naming another parameter means it where it was written; only the connect's own
        // class is followed, as that is the scope the references resolve in.
        return (element.ModifiedIn ?? element.OwnerId) == references.ClassId && SimpleName().IsMatch(value)
            ? Evaluate(references, string.Empty, value, depth + 1)
            : null;
    }

    private enum SubscriptKind { Unknown, Scalar, Slice }

    private readonly record struct Subscript(SubscriptKind Kind, int? Size = null);

    /// <summary>
    /// What a subscript does to its dimension: takes it away (an index), keeps it (a range, <c>:</c> or
    /// an array of indices, with the size it leaves where that is known), or unknown.
    /// </summary>
    private static Subscript Classify(
        ComponentReferences references, string subscript, IReadOnlySet<string> iterators, int? dimensionSize)
    {
        var text = subscript.Trim();
        if (text == ":")
            return new Subscript(SubscriptKind.Slice, dimensionSize);
        if (text.StartsWith('{'))
            return text.EndsWith('}') ? new Subscript(SubscriptKind.Slice, TopLevel(text[1..^1], ',').Count) : default;

        var range = TopLevel(text, ':');
        if (range.Count is 2 or 3)
        {
            var bounds = range.Select(r => Evaluate(references, string.Empty, r.Trim(), 0)).ToList();
            if (bounds.Any(b => b is null))
                return new Subscript(SubscriptKind.Slice);
            var (from, step, to) = range.Count == 2 ? (bounds[0]!.Value, 1, bounds[1]!.Value) : (bounds[0]!.Value, bounds[1]!.Value, bounds[2]!.Value);
            return new Subscript(SubscriptKind.Slice, step == 0 ? null : Math.Max(0, (to - from) / step + 1));
        }
        if (range.Count > 3)
            return default;

        // An index expression: every name in it has to be something that is a scalar. A function
        // call's name is not a component, so `size(x, 1)` is not judged.
        foreach (Match name in Name().Matches(text))
        {
            var word = name.Value;
            if (word == "end" || iterators.Contains(word))
                continue;
            if (references.Resolve(word) is not { } resolved
                || resolved.Element.Element.ArraySubscripts is not null
                || !TypeResolver.IsPredefined(resolved.Element.Element.Type))
                return default;
        }
        return new Subscript(SubscriptKind.Scalar);
    }

    /// <summary>The names a <c>for</c> header binds: <c>i</c> and <c>j</c> in <c>for i in 1:n, j in 1:m</c>.</summary>
    internal static IReadOnlySet<string> IteratorsOf(IReadOnlyList<string> within)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var branch in within)
        {
            if (!branch.StartsWith("for ", StringComparison.Ordinal))
                continue;
            foreach (var iterator in TopLevel(branch[4..], ','))
            {
                var trimmed = iterator.Trim();
                var space = trimmed.IndexOf(' ');
                names.Add(space < 0 ? trimmed : trimmed[..space]);
            }
        }
        return names;
    }

    /// <summary>A connect argument's segments, each with its subscripts as written, or null for text
    /// that is not a component reference.</summary>
    internal static List<(string Name, List<string> Subscripts)>? Segments(string port)
    {
        var segments = new List<(string, List<string>)>();
        var name = new StringBuilder();
        string? subscripts = null;
        var text = port.Trim();
        if (text.StartsWith('.'))
            return null;   // a global name is a class's, never a connector of this one

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                var end = text.IndexOf('\'', i + 1);
                if (end < 0)
                    return null;
                name.Append(text, i, end - i + 1);
                i = end;
            }
            else if (c == '[')
            {
                var close = Matching(text, i);
                if (close < 0 || subscripts is not null)
                    return null;
                subscripts = text[(i + 1)..close];
                i = close;
            }
            else if (c == '.')
            {
                if (!Add())
                    return null;
            }
            else if (!char.IsWhiteSpace(c))
            {
                name.Append(c);
            }
        }
        return Add() ? segments : null;

        bool Add()
        {
            if (name.Length == 0)
                return false;
            segments.Add((name.ToString(), subscripts is null ? [] : TopLevel(subscripts, ',').Select(s => s.Trim()).ToList()));
            name.Clear();
            subscripts = null;
            return true;
        }
    }

    // The index of the bracket closing the one at `open`, or -1.
    private static int Matching(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] is '[' or '(' or '{')
                depth++;
            else if (text[i] is ']' or ')' or '}' && --depth == 0)
                return text[i] == ']' ? i : -1;
        }
        return -1;
    }

    /// <summary>Dimensions as the interface extractor writes them (<c>[3, n]</c>), one each.</summary>
    internal static IReadOnlyList<string> SplitDimensions(string? written) =>
        written is { Length: > 2 } && written.StartsWith('[') && written.EndsWith(']')
            ? TopLevel(written[1..^1], ',').Select(d => d.Trim()).ToList()
            : [];

    // `text` split at each `separator` outside brackets, parentheses, braces and strings.
    private static List<string> TopLevel(string text, char separator)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
                quoted = !quoted;
            else if (quoted)
                continue;
            else if (c is '[' or '(' or '{')
                depth++;
            else if (c is ']' or ')' or '}')
                depth--;
            else if (c == separator && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        parts.Add(text[start..]);
        return parts;
    }

    [GeneratedRegex(@"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)*$")]
    private static partial Regex SimpleName();

    [GeneratedRegex(@"(?<![\w.])[A-Za-z_]\w*(\.[A-Za-z_]\w*)*")]
    private static partial Regex Name();
}
