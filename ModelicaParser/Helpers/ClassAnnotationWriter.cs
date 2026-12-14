using System.Text.RegularExpressions;
using Antlr4.Runtime.Tree;

namespace ModelicaParser.Helpers;

/// <summary>
/// Sets arguments of a class's own annotation - creating the annotation when the class has none, and
/// merging into the one it has otherwise - and removes them. A class has one annotation at the end of
/// its body (or one before its elements), so text that adds <c>annotation(experiment(...));</c> before
/// <c>end M;</c> of a class that already has one does not parse; an agent doing exactly that was the
/// reason for this (<c>mlqt_edit_class</c>'s <c>set_class_annotation</c>).
///
/// <para><b>The merge is Modelica's modification merge.</b> Arguments are matched by name; a name the
/// annotation lacks is added; one it has, given with a class modification on both sides, is merged
/// argument by argument, recursively; anything else - a value (<c>StopTime=10</c>,
/// <c>graphics={...}</c>, <c>info="..."</c>) or a change of shape - replaces what was there whole.
/// So <c>experiment(StopTime=10)</c> into <c>experiment(StopTime=1, Tolerance=1e-6)</c> keeps the
/// tolerance. Removal takes dotted paths (<c>experiment.Interval</c>) and runs first, so removing and
/// giving the same name replaces it whole.</para>
///
/// <para><b>Which annotation.</b> A name already in one of the class's annotations - the trailing one
/// or a leading one before the elements - is changed where it is; a new name goes into the trailing
/// annotation, else the leading one, else a new trailing annotation before <c>end</c>. Never the
/// external clause's annotation, which is not the class's (B446, <see cref="CompositionAnnotations"/>).
/// Only the changed text is touched: what the annotation already holds keeps its layout.</para>
/// </summary>
public static class ClassAnnotationWriter
{
    private const string Probe = "__MlqtAnnotationProbe";

    /// <summary>
    /// Sets <paramref name="arguments"/> - the text inside <c>annotation(...)</c>; a whole
    /// <c>annotation(...);</c> is accepted too - in the outermost class of <paramref name="classCode"/>,
    /// after removing each dotted path in <paramref name="remove"/>.
    /// </summary>
    /// <param name="classCode">One class's source, starting with its definition.</param>
    /// <param name="arguments">The arguments to merge in, or null/blank to only remove.</param>
    /// <param name="remove">Dotted paths of arguments to remove, applied first; null for none.</param>
    /// <param name="newCode">The class's source afterwards, with <paramref name="classCode"/>'s line endings.</param>
    /// <param name="changes">One line per change made, for the caller to report.</param>
    /// <param name="error">Why nothing was done, when this returns false.</param>
    public static bool TrySet(
        string classCode, string? arguments, IReadOnlyList<string>? remove,
        out string newCode, out IReadOnlyList<string> changes, out string? error)
    {
        newCode = classCode;
        changes = [];
        error = null;

        var crlf = classCode.Contains("\r\n", StringComparison.Ordinal);
        var code = classCode.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var incoming = Unwrap(arguments);
        var paths = (remove ?? []).Select(p => p?.Trim() ?? "").Where(p => p.Length > 0).ToList();
        if (incoming.Length == 0 && paths.Count == 0)
        {
            error = "give the annotation's arguments, or the names of arguments to remove";
            return false;
        }

        var given = new Given(string.Empty, []);
        if (incoming.Length > 0 && !TryParseArguments(incoming, out given, out error))
            return false;

        if (ModelicaParserHelper.ParseWithErrors(code).errors.Count > 0)
        {
            error = "the class does not parse, so where its annotation is cannot be said";
            return false;
        }
        if (Composition(code) is null)
        {
            error = "the class has no body of its own (a short class definition such as model A = B(...)): " +
                    "its annotation follows the modification, so change it with replace";
            return false;
        }

        var notes = new List<string>();
        foreach (var path in paths)
            code = RemovePath(code, path, notes);

        if (given.Arguments.Count > 0)
            code = Merge(code, given, notes);

        if (ModelicaParserHelper.ParseWithErrors(code).errors.Count > 0)
        {
            error = "the result would not parse, so nothing was changed";
            return false;
        }

        if (notes.Count == 0)
            notes.Add("the annotation already said that; nothing changed");
        newCode = crlf ? code.Replace("\n", "\r\n", StringComparison.Ordinal) : code;
        changes = notes;
        return true;
    }

    // ---------------------------------------------------------------- the arguments given

    /// <summary>The given arguments, parsed, with the text their offsets index.</summary>
    private sealed record Given(string Source, IReadOnlyList<modelicaParser.ArgumentContext> Arguments);

    private static readonly Regex AnnotationKeyword = new(@"^annotation\s*\(", RegexOptions.CultureInvariant);

    /// <summary>
    /// The text inside <c>annotation(...)</c>: an agent writes the keyword and the closing <c>;</c> as
    /// often as not, and either way means the same arguments.
    /// </summary>
    private static string Unwrap(string? arguments)
    {
        var text = (arguments ?? string.Empty).Trim().Replace("\r\n", "\n", StringComparison.Ordinal);
        while (text.EndsWith(';'))
            text = text[..^1].TrimEnd();
        if (AnnotationKeyword.Match(text) is { Success: true } keyword && text.EndsWith(')'))
            text = text[keyword.Length..^1].Trim();
        return text;
    }

    private static bool TryParseArguments(string text, out Given given, out string? error)
    {
        given = new Given(string.Empty, []);
        error = null;

        var source = $"model {Probe}\n  annotation({text});\nend {Probe};";
        var (tree, errors) = ModelicaParserHelper.ParseWithErrors(source);
        if (errors.Count > 0)
        {
            error = $"the annotation text does not parse ({errors[0].Message}); give the arguments inside " +
                    "annotation(...), such as experiment(StopTime=10), Icon(...)";
            return false;
        }

        var annotation = CompositionAnnotations.Of(
            tree.class_definition().FirstOrDefault()?.class_specifier().long_class_specifier()?.composition()).Class;
        var arguments = annotation?.class_modification().argument_list()?.argument() ?? [];
        if (arguments.Length == 0)
        {
            error = "the annotation text has no arguments";
            return false;
        }

        if (arguments.FirstOrDefault(a => NameOf(a) is null) is { } notModification)
        {
            error = $"'{Text(source, notModification)}' is not a modification; an annotation's arguments are " +
                    "name(...) or name=value";
            return false;
        }

        // A dotted name is a modification of a member of the element it starts with, and the merge goes by
        // name: experiment.StopTime=10 beside an experiment(...) would modify the one element twice.
        if (arguments.FirstOrDefault(a => ModelicaName.Segments(NameOf(a)!).Count > 1) is { } dotted)
        {
            var segments = ModelicaName.Segments(NameOf(dotted)!);
            error = $"'{NameOf(dotted)}' names a member of '{segments[0]}': write it nested, as " +
                    $"{string.Join("", segments.Take(segments.Count - 1).Select(s => s + "("))}{segments[^1]}=...{new string(')', segments.Count - 1)}, " +
                    "so it merges into what the annotation already has";
            return false;
        }

        if (arguments.GroupBy(NameOf).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            error = $"'{twice.Key}' is given twice; give it once, with everything it should hold";
            return false;
        }

        given = new Given(source, arguments);
        return true;
    }

    // ---------------------------------------------------------------- removing

    /// <summary>
    /// <paramref name="code"/> without the argument at <paramref name="path"/>, wherever the class's
    /// annotations have it (every copy, should it be written twice). An argument whose removal leaves its
    /// parent with nothing goes with the parent, and an annotation left with nothing goes too - nobody
    /// writes <c>experiment()</c> or <c>annotation();</c> on purpose.
    /// </summary>
    private static string RemovePath(string code, string path, List<string> notes)
    {
        var segments = ModelicaName.Segments(path);
        var removed = 0;
        // One copy at a time, parsing again after each: the offsets are the tree's.
        while (removed < 100 && FindPath(code, segments) is { } found)
        {
            code = RemoveFound(code, found);
            removed++;
        }

        notes.Add(removed > 0 ? $"{path} removed" : $"{path} was not in the class annotation");
        return code;
    }

    /// <summary>The argument at a path, and the chain of lists it sits in, outermost first.</summary>
    private sealed record Found(
        modelicaParser.AnnotationContext Annotation,
        IReadOnlyList<(modelicaParser.Argument_listContext List, modelicaParser.ArgumentContext Argument)> Chain);

    private static Found? FindPath(string code, IReadOnlyList<string> segments)
    {
        if (segments.Count == 0)
            return null;

        // The class had a body when TrySet began, and removing an argument does not take it away.
        foreach (var annotation in CompositionAnnotations.Of(Composition(code)!).ClassLevel)
        {
            var chain = new List<(modelicaParser.Argument_listContext, modelicaParser.ArgumentContext)>();
            var list = annotation.class_modification().argument_list();
            foreach (var segment in segments)
            {
                var argument = list?.argument().FirstOrDefault(a => NameOf(a) == segment);
                if (argument is null)
                {
                    chain.Clear();
                    break;
                }
                chain.Add((list!, argument));
                list = ClassModificationOf(argument)?.argument_list();
            }

            if (chain.Count == segments.Count)
                return new Found(annotation, chain);
        }
        return null;
    }

    private static string RemoveFound(string code, Found found)
    {
        // Climb while the argument is all its parent's modification holds and the parent says nothing
        // else - no value, no description: then the parent goes instead.
        var level = found.Chain.Count - 1;
        while (level > 0
               && found.Chain[level].List.argument().Length == 1
               && ElementModificationOf(found.Chain[level - 1].Argument) is { } parent
               && parent.modification()?.modification_expression() is null
               && !HasDescription(parent))
            level--;

        var (list, argument) = found.Chain[level];
        return level == 0 && list.argument().Length == 1
            ? RemoveAnnotation(code, found.Annotation)
            : ArgumentListSplice.Remove(code, list, argument);
    }

    /// <summary>
    /// A class annotation is a statement: its <c>;</c> goes with it, and the line it stood on when that
    /// is left blank.
    /// </summary>
    private static string RemoveAnnotation(string code, modelicaParser.AnnotationContext annotation)
    {
        var end = annotation.Stop.StopIndex + 1;
        while (end < code.Length && (code[end] == ' ' || code[end] == '\t')) end++;
        if (end < code.Length && code[end] == ';') end++;

        var start = annotation.Start.StartIndex;
        while (start > 0 && (code[start - 1] == ' ' || code[start - 1] == '\t')) start--;
        var lineEnd = end;
        while (lineEnd < code.Length && (code[lineEnd] == ' ' || code[lineEnd] == '\t')) lineEnd++;
        if (start > 0 && code[start - 1] == '\n' && lineEnd < code.Length && code[lineEnd] == '\n')
            end = lineEnd + 1;
        else
            start = annotation.Start.StartIndex;

        return code[..start] + code[end..];
    }

    // ---------------------------------------------------------------- merging

    /// <summary>One splice of the class's text; a merge's splices never overlap.</summary>
    private readonly record struct Splice(int Start, int End, string Text);

    private static string Merge(string code, Given given, List<string> notes)
    {
        var composition = Composition(code)!;
        var parts = CompositionAnnotations.Of(composition);
        var splices = new List<Splice>();
        var unplaced = new List<modelicaParser.ArgumentContext>();

        // Each name where the class already has it; the rest into the class's annotation together.
        var byAnnotation = new Dictionary<modelicaParser.AnnotationContext, List<modelicaParser.ArgumentContext>>();
        foreach (var argument in given.Arguments)
        {
            var home = parts.ClassLevel.FirstOrDefault(a =>
                a.class_modification().argument_list()?.argument().Any(e => NameOf(e) == NameOf(argument)) == true);
            if (home is null)
                unplaced.Add(argument);
            else
                (byAnnotation.TryGetValue(home, out var list) ? list : byAnnotation[home] = []).Add(argument);
        }

        // Every name merged here is in that annotation already, so none of these appends at its top level.
        foreach (var (annotation, arguments) in byAnnotation)
            MergeInto(code, given.Source, annotation.class_modification(), arguments, "", splices, notes);

        if (unplaced.Count > 0)
        {
            var texts = unplaced.Select(a => Text(given.Source, a)).ToList();
            splices.Add(parts.Class is { } annotation
                ? Append(code, annotation.class_modification(), texts)
                : NewAnnotation(code, composition, texts));
            notes.AddRange(unplaced.Select(a => $"{NameOf(a)} added"));
        }

        foreach (var splice in splices.OrderByDescending(s => s.Start))
            code = code[..splice.Start] + splice.Text + code[splice.End..];
        return code;
    }

    /// <summary>
    /// Merges <paramref name="arguments"/> into the class modification <paramref name="existing"/>,
    /// recording the splices; <paramref name="prefix"/> is the dotted path down to it, for the notes.
    /// </summary>
    private static void MergeInto(
        string code, string source, modelicaParser.Class_modificationContext existing,
        IReadOnlyList<modelicaParser.ArgumentContext> arguments, string prefix,
        List<Splice> splices, List<string> notes)
    {
        var have = existing.argument_list()?.argument() ?? [];
        var append = new List<modelicaParser.ArgumentContext>();
        foreach (var argument in arguments)
        {
            var name = NameOf(argument)!;
            var path = prefix + name;
            var same = have.Where(a => NameOf(a) == name).ToList();
            if (same.Count == 0)
            {
                append.Add(argument);
                notes.Add($"{path} added");
            }
            else if (same.Count > 1)
            {
                // Which copy was meant cannot be said; the caller can remove them all and give it again.
                splices.Add(new Splice(same[0].Start.StartIndex, same[0].Stop.StopIndex + 1, Text(source, argument)));
                notes.Add($"{path} is written {same.Count} times; the first was replaced. Give remove [\"{path}\"] " +
                          "as well to have only the one given");
            }
            else
            {
                MergeOne(code, source, same[0], argument, path, splices, notes);
            }
        }

        if (append.Count > 0)
            splices.Add(Append(code, existing, append.Select(a => Text(source, a))));
    }

    private static void MergeOne(
        string code, string source, modelicaParser.ArgumentContext existing, modelicaParser.ArgumentContext given,
        string path, List<Splice> splices, List<string> notes)
    {
        var had = ElementModificationOf(existing)!;
        var wants = ElementModificationOf(given)!;
        var hadModification = had.modification()?.class_modification();
        var wantsModification = wants.modification()?.class_modification();

        // Both are name(...), with the same each/final: argument by argument. Anything else is a value,
        // or a change of shape, and replaces what was there.
        if (hadModification is null || wantsModification is null || Prefixes(existing) != Prefixes(given))
        {
            var before = Text(code, existing);
            var after = Text(source, given);
            if (Tokens(before) == Tokens(after))
                return;
            splices.Add(new Splice(existing.Start.StartIndex, existing.Stop.StopIndex + 1, after));
            notes.Add(had.modification()?.modification_expression() is { } oldValue
                      && wants.modification()?.modification_expression() is { } newValue
                      && wants.modification()!.class_modification() is null
                ? $"{path}: {Short(Text(code, oldValue))} -> {Short(Text(source, newValue))}"
                : $"{path} replaced");
            return;
        }

        MergeInto(code, source, hadModification, wantsModification.argument_list()?.argument() ?? [],
            path + ".", splices, notes);

        // A value added after the brackets, where an added description would go too: the description is
        // then written after it, in the one splice. Two inserts at one offset put the later first, and
        // a(b=1) "d" = 2 does not parse.
        var valueAdded = -1;

        // name(...) = value: the value, too.
        if (wants.modification()!.modification_expression() is { } value)
        {
            if (had.modification()!.modification_expression() is { } oldValue)
            {
                if (Tokens(Text(code, oldValue)) != Tokens(Text(source, value)))
                {
                    splices.Add(new Splice(oldValue.Start.StartIndex, oldValue.Stop.StopIndex + 1, Text(source, value)));
                    notes.Add($"{path}: {Short(Text(code, oldValue))} -> {Short(Text(source, value))}");
                }
            }
            else
            {
                var at = hadModification.Stop.StopIndex + 1;
                splices.Add(new Splice(at, at, " = " + Text(source, value)));
                valueAdded = splices.Count - 1;
                notes.Add($"{path} = {Short(Text(source, value))} added");
            }
        }

        // And a description string.
        if (HasDescription(wants))
        {
            var description = DescriptionText(source, wants.string_comment());
            if (HasDescription(had))
            {
                var old = had.string_comment();
                var start = old.STRING()[0].Symbol.StartIndex;
                var stop = old.STRING()[^1].Symbol.StopIndex + 1;
                if (code[start..stop] != description)
                {
                    splices.Add(new Splice(start, stop, description));
                    notes.Add($"{path} description set");
                }
            }
            else
            {
                var at = had.modification()!.Stop.StopIndex + 1;
                if (valueAdded >= 0 && splices[valueAdded].Start == at)
                    splices[valueAdded] = splices[valueAdded] with { Text = splices[valueAdded].Text + " " + description };
                else
                    splices.Add(new Splice(at, at, " " + description));
                notes.Add($"{path} description set");
            }
        }
    }

    /// <summary>
    /// New arguments after the last one <paramref name="modification"/> has, each on a line of its own
    /// when that one is, else beside it; or inside its brackets when it has none.
    /// </summary>
    private static Splice Append(string code, modelicaParser.Class_modificationContext modification, IEnumerable<string> texts)
    {
        var list = modification.argument_list();
        if (list is null || list.argument().Length == 0)
        {
            var open = modification.Start.StartIndex + 1;
            return new Splice(open, open, string.Join(", ", texts));
        }

        var last = list.argument()[^1];
        var lineStart = code.LastIndexOf('\n', Math.Max(last.Start.StartIndex - 1, 0)) + 1;
        var indent = code[lineStart..last.Start.StartIndex];
        var separator = lineStart > 0 && indent.All(c => c is ' ' or '\t') ? ",\n" + indent : ", ";
        var at = last.Stop.StopIndex + 1;
        return new Splice(at, at, separator + string.Join(separator, texts));
    }

    /// <summary>A class annotation before <c>end</c>, indented as the elements are.</summary>
    private static Splice NewAnnotation(string code, modelicaParser.CompositionContext composition, IEnumerable<string> texts)
    {
        var longSpec = (modelicaParser.Long_class_specifierContext)composition.Parent;
        var end = Enumerable.Range(0, longSpec.ChildCount).Select(longSpec.GetChild)
            .OfType<ITerminalNode>().First(t => t.GetText() == "end").Symbol.StartIndex;

        var lineStart = end;
        while (lineStart > 0 && (code[lineStart - 1] == ' ' || code[lineStart - 1] == '\t'))
            lineStart--;
        var text = "annotation(" + string.Join(", ", texts) + ");";
        if (lineStart == 0 || code[lineStart - 1] != '\n')
            return new Splice(end, end, text + " ");

        var indent = code[lineStart..end];
        return new Splice(lineStart, lineStart, indent + "  " + text + "\n");
    }

    // ---------------------------------------------------------------- reading the tree

    private static modelicaParser.CompositionContext? Composition(string code)
        => ModelicaParserHelper.Parse(code).class_definition().FirstOrDefault()?
            .class_specifier().long_class_specifier()?.composition();

    private static modelicaParser.Element_modificationContext? ElementModificationOf(modelicaParser.ArgumentContext argument)
        => argument.element_modification_or_replaceable()?.element_modification();

    private static modelicaParser.Class_modificationContext? ClassModificationOf(modelicaParser.ArgumentContext argument)
        => ElementModificationOf(argument)?.modification()?.class_modification();

    /// <summary>An argument's name, or null for a redeclaration or a replaceable, which has none to merge by.</summary>
    private static string? NameOf(modelicaParser.ArgumentContext argument)
        => ElementModificationOf(argument)?.name()?.GetText();

    private static string Prefixes(modelicaParser.ArgumentContext argument)
        => string.Join(" ", argument.element_modification_or_replaceable()?.children?
            .OfType<ITerminalNode>().Select(t => t.GetText()) ?? []);

    private static bool HasDescription(modelicaParser.Element_modificationContext modification)
        => modification.string_comment()?.STRING().Length > 0;

    // From the first string to the last: comments before it belong to whatever they were written about.
    private static string DescriptionText(string source, modelicaParser.String_commentContext comment)
        => source[comment.STRING()[0].Symbol.StartIndex..(comment.STRING()[^1].Symbol.StopIndex + 1)];

    private static string Text(string source, Antlr4.Runtime.ParserRuleContext context)
        => source[context.Start.StartIndex..(context.Stop.StopIndex + 1)];

    private static string Squeezed(string text) => Regex.Replace(text.Trim(), @"\s+", " ");

    // The text without the white space between its tokens - a string's own spaces kept - so `StopTime = 1`
    // is what `StopTime=1` already says. Two names never meet: what separates them is kept as one space.
    private static string Tokens(string text)
    {
        var trimmed = text.Trim();
        return Regex.Replace(trimmed, """("(?:[^"\\]|\\.)*")|\s+""", m =>
            m.Groups[1].Success ? m.Value
            : IsNameChar(trimmed[m.Index - 1]) && IsNameChar(trimmed[m.Index + m.Length]) ? " " : "");
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static string Short(string text)
    {
        var squeezed = Squeezed(text);
        return squeezed.Length > 60 ? squeezed[..57] + "..." : squeezed;
    }
}
