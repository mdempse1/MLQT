using Antlr4.Runtime.Tree;

namespace ModelicaParser.Helpers;

/// <summary>
/// Taking one argument out of a modification's argument list, with the comma that joins it to its
/// neighbours. Shared by the writers that remove an annotation argument - <c>__MLQT</c>'s
/// (<c>MlqtSuppressionWriter</c>) and the class annotation's (<see cref="ClassAnnotationWriter"/>) - so
/// both read the commas from the tree the same way.
/// </summary>
internal static class ArgumentListSplice
{
    /// <summary>Where the commas either side of an argument in its list are, when there are any.</summary>
    internal readonly record struct Commas(int? Before, int? After)
    {
        /// <summary>
        /// The separators around <paramref name="argument"/>, read from the list's own children - a
        /// list is <c>argument (',' c_comment* argument)*</c>, so its terminal children are exactly its
        /// commas, and a comment written after one is a child between that comma and the argument.
        /// </summary>
        public static Commas Around(modelicaParser.Argument_listContext list, modelicaParser.ArgumentContext argument)
        {
            var children = list.children;
            var at = children.IndexOf(argument);

            var before = at - 1;
            while (before >= 0 && children[before] is modelicaParser.C_commentContext) before--;

            int? CommaAt(int i) => i >= 0 && i < children.Count && children[i] is ITerminalNode t
                ? t.Symbol.StartIndex
                : null;
            return new Commas(CommaAt(before), CommaAt(at + 1));
        }
    }

    /// <summary>
    /// Cuts <c>[start..stop]</c> together with the comma that joins it to its neighbours - the one that
    /// follows it, or failing that the one before it, so removing the last item in a list does not leave
    /// a trailing comma.
    ///
    /// <para>The commas come from the parse tree, not from scanning the text: a comment may stand
    /// between a comma and the argument after it (<c>reason="why", /* c */ suppress="A"</c>), and a
    /// scan back for the comma found the comment, took no comma and left the list with a dangling one.
    /// The comment is kept, since it may be about something else; only the argument and the comma go.</para>
    /// </summary>
    public static string Splice(string code, int start, int stop, Commas commas)
    {
        // The grammar has nothing but white space between an argument and the comma after it.
        if (commas.After is { } after)
        {
            var end = after + 1;
            while (end < code.Length && (code[end] == ' ' || code[end] == '\t')) end++;
            if (end < code.Length && code[end] == '\n') end++;
            return code[..start] + code[end..];
        }

        if (commas.Before is { } before)
        {
            // Blank: the argument and the space before it go. A comment: it stays, less any spaces it
            // ended with - but not its line break, which a `//` comment needs.
            var between = code[(before + 1)..start];
            var kept = string.IsNullOrWhiteSpace(between) ? "" : between.TrimEnd(' ', '\t');
            return code[..before] + kept + code[(stop + 1)..];
        }

        return code[..start] + code[(stop + 1)..];
    }

    /// <summary>Cuts <paramref name="argument"/> out of <paramref name="list"/>, with its comma.</summary>
    public static string Remove(string code, modelicaParser.Argument_listContext list, modelicaParser.ArgumentContext argument)
        => Splice(code, argument.Start.StartIndex, argument.Stop.StopIndex, Commas.Around(list, argument));
}
