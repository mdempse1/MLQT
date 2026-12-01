using System.Text;

namespace ModelicaParser.Helpers;

/// <summary>
/// Modelica's string escapes (MLS 2.4.6): <c>\"</c>, <c>\'</c>, <c>\?</c>, <c>\\</c> and the control
/// characters <c>\a \b \f \n \r \t \v</c>.
/// </summary>
/// <remarks>
/// A string literal's text read from the parse tree still holds them - <c>DocumentationExtractor</c>
/// returns <c>href=\"modelica://...\"</c> - and is right to, since the spell checker maps its character
/// offsets back to source lines. Anything that gives the string's <i>value</i> to a reader reads it
/// through here first.
/// </remarks>
public static class ModelicaStringEscapes
{
    /// <summary>The value of a string literal's contents; an escape the language does not define is kept
    /// as written, backslash and all.</summary>
    /// <param name="written">The literal's contents, without its surrounding quotes.</param>
    public static string Unescape(string written)
    {
        if (written.IndexOf('\\') < 0)
            return written;

        var result = new StringBuilder(written.Length);
        for (var i = 0; i < written.Length; i++)
        {
            var c = written[i];
            char? decoded = c == '\\' && i + 1 < written.Length
                ? written[i + 1] switch
                {
                    '"' => '"',
                    '\'' => '\'',
                    '?' => '?',
                    '\\' => '\\',
                    'a' => '\a',
                    'b' => '\b',
                    'f' => '\f',
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    'v' => '\v',
                    _ => null,
                }
                : null;

            if (decoded is null)
            {
                result.Append(c);
                continue;
            }

            result.Append(decoded.Value);
            i++;
        }

        return result.ToString();
    }
}
