using System.Text.RegularExpressions;
using ModelicaParser.Icons;

namespace ModelicaGraph.Diagrams;

/// <summary>The one reader of a connect's <c>Line</c> annotation as the diagram draws it.</summary>
public static class DiagramLines
{
    private static readonly Regex PointRegex = new(
        @"\{\s*" + DiagramPlacements.Number + @"\s*,\s*" + DiagramPlacements.Number + @"\s*\}", RegexOptions.Compiled);
    private static readonly Regex ColorRegex = new(
        @"color\s*=\s*\{\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\}", RegexOptions.Compiled);

    /// <summary>The <c>Line(points=…, color=…)</c> the connect already carries, or null - also when
    /// its points are not literal numbers. <see cref="DiagramLineFaults"/> judges the line drawn here.</summary>
    /// <param name="code">The text <paramref name="equation"/> was parsed from.</param>
    /// <param name="equation">The connect equation.</param>
    public static DiagramConnection? FromAnnotation(string code, modelicaParser.EquationContext equation)
    {
        var annotation = equation.comment()?.annotation();
        var arguments = annotation?.class_modification()?.argument_list()?.argument();
        if (arguments is null)
            return null;

        foreach (var argument in arguments)
        {
            var modification = argument.element_modification_or_replaceable()?.element_modification();
            if (!string.Equals(modification?.name()?.GetText(), "Line", StringComparison.Ordinal))
                continue;
            if (modification!.Start is null || modification.Stop is null)
                continue;

            var text = code[modification.Start.StartIndex..(modification.Stop.StopIndex + 1)];
            if (PointsArray(text) is not { } list)
                return null;

            var parsed = PointRegex.Matches(list)
                .Select(m => new[] { DiagramPlacements.Num(m.Groups[1].Value), DiagramPlacements.Num(m.Groups[2].Value) })
                .ToList();
            if (parsed.Count < 2)
                return null;

            var color = ColorRegex.Match(text);
            return new DiagramConnection(parsed, color.Success
                ? [int.Parse(color.Groups[1].Value), int.Parse(color.Groups[2].Value), int.Parse(color.Groups[3].Value)]
                : null);
        }

        return null;
    }

    /// <summary>
    /// The contents of a <c>points={{..},{..},..}</c> array, matched by brace depth.
    ///
    /// <para>The obvious regex is <c>points=\{(.*?)\}\s*\}</c>, and it is wrong in a way that looks
    /// right: lazily, the first <c>}}</c> it can reach is the one closing the <em>last</em> point, so
    /// the array comes back with its final point cut in half. A two-point connection then had one
    /// point and was silently re-routed, and a six-point one was drawn with five - the connection
    /// lines that stopped short of what they connect.</para>
    /// </summary>
    private static string? PointsArray(string text)
    {
        var at = text.IndexOf("points", StringComparison.Ordinal);
        if (at < 0)
            return null;

        var open = text.IndexOf('{', at);
        if (open < 0)
            return null;

        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{')
                depth++;
            else if (text[i] == '}' && --depth == 0)
                return text[(open + 1)..i];
        }

        return null;
    }
}
