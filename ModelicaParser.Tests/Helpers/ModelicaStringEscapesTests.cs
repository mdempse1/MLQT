using ModelicaParser.Helpers;
using Xunit;

namespace ModelicaParser.Tests.Helpers;

/// <summary>
/// A string literal's value from its contents: every escape MLS 2.4.6 defines, and an undefined one -
/// a Windows path in documentation, a trailing backslash - kept as written.
/// </summary>
public class ModelicaStringEscapesTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a\\\"b", "a\"b")]
    [InlineData("a\\'b", "a'b")]
    [InlineData("a\\?b", "a?b")]
    [InlineData("a\\\\b", "a\\b")]
    [InlineData("\\a\\b\\f\\n\\r\\t\\v", "\a\b\f\n\r\t\v")]
    [InlineData("C:\\x", "C:\\x")]
    [InlineData("end\\", "end\\")]
    [InlineData("\\\\\"", "\\\"")]
    public void Unescape(string written, string expected) =>
        Assert.Equal(expected, ModelicaStringEscapes.Unescape(written));
}
