using ModelicaParser.Helpers;
using ModelicaParser.StyleRules;
using Xunit;

namespace ModelicaParser.Tests.StyleRuleChecks;

/// <summary>
/// The constructors ModelicaParser's public surface had in 2026.6.1, kept [Obsolete] for a release
/// because projects outside this repository build it from source: each still does what it did for
/// the arguments every caller passed, and refuses the ones whose behaviour is gone rather than
/// quietly doing something else.
/// </summary>
#pragma warning disable CS0618 // what is under test is the obsolete constructors
public class ObsoleteConstructorTests
{
    private const string TwoPublicSections = """
        model M
        public
          Real x "x";
        public
          Real y "y";
        equation
          x = y;
        end M;
        """;

    [Fact]
    public void OneOfEachSection_TheFourFlagsAlike_ActAsTheOneSwitch()
    {
        var on = new OneOfEachSection(true, true, true, true, false);
        on.Visit(ModelicaParserHelper.Parse(TwoPublicSections));
        var off = new OneOfEachSection(false, false, false, false, false);
        off.Visit(ModelicaParserHelper.Parse(TwoPublicSections));

        Assert.NotEmpty(on.RuleFindings);
        Assert.Empty(off.RuleFindings);
    }

    [Fact]
    public void OneOfEachSection_TheFourFlagsDiffering_IsRefused()
    {
        Assert.Throws<NotSupportedException>(() => new OneOfEachSection(true, false, true, true, false));
    }

    [Fact]
    public void ExtendsClausesAtTop_ExtendsFirstFalse_IsTheRule_AndTrueIsRefused()
    {
        var visitor = new ExtendsClausesAtTop(false);
        visitor.Visit(ModelicaParserHelper.Parse("model M\n  Real x;\n  extends B;\nend M;"));

        Assert.NotEmpty(visitor.RuleFindings);
        Assert.Throws<NotSupportedException>(() => new ExtendsClausesAtTop(true));
    }
}
#pragma warning restore CS0618
