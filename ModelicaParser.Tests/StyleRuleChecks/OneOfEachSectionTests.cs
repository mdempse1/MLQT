using Xunit;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;
using ModelicaParser.StyleRules;
using ModelicaParser.Visitors;

namespace ModelicaParser.Tests.StyleRuleChecks;

public class OneOfEachSectionTests
{
  private List<LogMessage> CheckRule(string code, bool allowEquationAndAlgorithm)
  {
    var parseTree = ModelicaParserHelper.Parse(code);
    var visitor = new OneOfEachSection(true, true, true, true, allowEquationAndAlgorithm);
    visitor.Visit(parseTree);
    return visitor.RuleFindings;
  }

  [Fact]
  public void OneOfEachSectionEq_Correct()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
initial equation
  y=1;
equation
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Empty(ruleFindings);
  }

  [Fact]
  public void OneOfEachSectionAlgo_Correct()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
initial algorithm
  y=1;
algorithm
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Empty(ruleFindings);
  }

  [Fact]
  public void OneOfEachSectionBoth_Correct()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
initial equation
  y=1;
equation
  x=2;
initial algorithm
  y=1;
algorithm
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, true);

    // Assert
    Assert.Empty(ruleFindings);
  }

  [Fact]
  public void OneOfEachSectionBoth1_NotAllowed()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
initial equation
  y=1;
equation
  x=2;
algorithm
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }

  [Fact]
  public void OneOfEachSectionBoth2_NotAllowed()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
initial equation
  y=1;
equation
  x=2;
initial algorithm
  y=1;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }

  [Fact]
  public void MultiplePublicSections1_Wrong()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
public
  Real x "description here";
equation
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }


  [Fact]
  public void MultiplePublicSections2_Wrong()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
public
  Real y "description here";
public
  Real x "description here";
equation
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }


  [Fact]
  public void MultipleProtectedSections1_Wrong()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
protected
  Real x "description here";
equation
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }


  [Fact]
  public void MultipleProtectedSections2_Wrong()
  {
    // Arrange
    var code = """
model SimpleModel
protected
  Real x "description here";
public
  Real y "description here";
protected
  Real x "description here";
equation
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }


  [Fact]
  public void MultipleEquationSections_Wrong()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
equation
  x=2;
equation
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }

  [Fact]
  public void MultipleAlgorithmSections_Wrong()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
algorithm
  x=2;
algorithm
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }

  [Fact]
  public void MultipleInitialEquationSections_Wrong()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
initial equation
  x=2;
initial equation
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }

  [Fact]
  public void MultipleInitialAlgorithmSections_Wrong()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
initial algorithm
  x=2;
initial algorithm
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Single(ruleFindings);
  }

    [Fact]
  public void TwoPublicComponents_Correct()
  {
    // Arrange
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
initial equation
  y=1;
equation
  x=2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.Empty(ruleFindings);
  }

  [Fact]
  public void InitialEquationAndInitialAlgorithm_NotAllowed_ReportsFinding()
  {
    // Covers CheckEquationSection: tracker.InitialAlgorithmSection == 1 && !_allowEquationAndAlgorithm
    // Arrange
    var code = """
model SimpleModel
  Real x;
  Real y;
initial algorithm
  y := 0;
initial equation
  x = 0;
equation
  x = 1;
end SimpleModel;
""";

    // Act - allowEquationAndAlgorithm = false, so mixing is not allowed
    var ruleFindings = CheckRule(code, false);

    // Assert - mixing initial equation and initial algorithm should raise a finding
    Assert.NotEmpty(ruleFindings);
  }

  [Fact]
  public void InitialAlgorithmAndInitialEquation_NotAllowed_ReportsFinding()
  {
    // Covers CheckAlgorithmSection: tracker.InitialEquationSection == 1 && !_allowEquationAndAlgorithm
    // Arrange
    var code = """
model SimpleModel
  Real x;
  Real y;
initial equation
  x = 0;
initial algorithm
  y := 0;
algorithm
  y := 1;
end SimpleModel;
""";

    // Act - allowEquationAndAlgorithm = false
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.NotEmpty(ruleFindings);
  }

  [Fact]
  public void InitialEquationAndInitialAlgorithm_Allowed_NoFinding()
  {
    // Arrange
    var code = """
model SimpleModel
  Real x;
  Real y;
initial equation
  x = 0;
initial algorithm
  y := 0;
equation
  x = 1;
end SimpleModel;
""";

    // Act - allowEquationAndAlgorithm = true
    var ruleFindings = CheckRule(code, true);

    // Assert - allowed, so no findings from mixing
    Assert.Empty(ruleFindings);
  }

  [Fact]
  public void MultipleInitialEquationSections_ReportsFinding()
  {
    // Covers CheckEquationSection: tracker.InitialEquationSection == 1 && _oneInitialEquationSection
    // Arrange
    var code = """
model SimpleModel
  Real x;
initial equation
  x = 0;
initial equation
  x = 0;
equation
  x = 1;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, true);

    // Assert
    Assert.NotEmpty(ruleFindings);
  }

  [Fact]
  public void MultipleInitialAlgorithmSections_ReportsFinding()
  {
    // Covers CheckAlgorithmSection: tracker.InitialAlgorithmSection == 1 && _oneInitialEquationSection
    // Arrange
    var code = """
model SimpleModel
  Real y;
initial algorithm
  y := 0;
initial algorithm
  y := 0;
algorithm
  y := 1;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, true);

    // Assert
    Assert.NotEmpty(ruleFindings);
  }

  [Fact]
  public void MultipleAlgorithmSections_ReportsFinding()
  {
    // Covers CheckAlgorithmSection: tracker.AlgorithmSection == 1 && _oneEquationSection
    // Arrange
    var code = """
model SimpleModel
  Real y;
algorithm
  y := 1;
algorithm
  y := 2;
end SimpleModel;
""";

    // Act
    var ruleFindings = CheckRule(code, true);

    // Assert
    Assert.NotEmpty(ruleFindings);
  }

  [Fact]
  public void AlgorithmBeforeEquation_NotAllowed_ReportsFinding()
  {
    // Covers CheckEquationSection: tracker.AlgorithmSection == 1 && !_allowEquationAndAlgorithm (lines 117-119)
    // This path only fires when algorithm appears BEFORE equation.
    var code = """
model SimpleModel
  Real x;
  Real y;
algorithm
  y := 1;
equation
  x = 2;
end SimpleModel;
""";

    // Act - mixing not allowed
    var ruleFindings = CheckRule(code, false);

    // Assert
    Assert.NotEmpty(ruleFindings);
  }

  // A mix is reported once a class, whatever the order and however many sections of one kind come
  // before the other. Asked as "exactly one of the other kind so far", the rule missed the first two
  // and reported the next two twice.
  [Theory]
  [InlineData("algorithm|algorithm|equation", "")]
  [InlineData("equation|equation|algorithm", "")]
  [InlineData("equation|algorithm|equation", "")]
  [InlineData("algorithm|equation|algorithm", "")]
  [InlineData("algorithm|equation", "")]
  [InlineData("initial algorithm|initial algorithm|initial equation", "initial ")]
  [InlineData("initial equation|initial algorithm|initial equation", "initial ")]
  public void AMix_IsReportedOnce_WhateverTheOrder(string sections, string kind)
  {
    var body = string.Join("\n", sections.Split('|').Select(s =>
        s + "\n  " + (s.EndsWith("algorithm", StringComparison.Ordinal) ? "x := 1;" : "x = 1;")));
    var code = $"model M\n  Real x;\n{body}\nend M;\n";

    var mixes = CheckRule(code, false).Where(f => f.RuleId == RuleIds.DontMixEquationAndAlgorithm).ToList();

    var mix = Assert.Single(mixes);
    Assert.Contains($"both an {kind}algorithm and an {kind}equation section", mix.Summary);
    Assert.Empty(CheckRule(code, true).Where(f => f.RuleId == RuleIds.DontMixEquationAndAlgorithm));
  }

  [Fact]
  public void AMixOfInitialSections_AndOneOfOrdinarySections_AreReportedOnceEach()
  {
    var code = "model M\n  Real x;\ninitial equation\n  x = 1;\ninitial algorithm\n  x := 1;\n" +
               "equation\n  x = 1;\nalgorithm\n  x := 1;\nend M;\n";

    var mixes = CheckRule(code, false).Where(f => f.RuleId == RuleIds.DontMixEquationAndAlgorithm).ToList();

    Assert.Equal(2, mixes.Count);
  }

  // The section counting reads keywords as terminals and an element list by whether it holds any
  // token, rather than rebuilding each child's text (B261 follow-up: that was the whole of this rule's
  // cost on a large user library). These pin the answers the text comparison gave, so the cheaper test cannot
  // quietly count differently.

  [Fact]
  public void ElementsBeforeAnExplicitPublic_AreAPublicSectionAlready()
  {
    var code = """
model SimpleModel
  Real a "before any section keyword";
public
  Real x "description here";
end SimpleModel;
""";

    var ruleFindings = CheckRule(code, false);

    Assert.Contains(ruleFindings, f => f.Summary.Contains("more than 1 public section"));
  }

  [Fact]
  public void NothingBeforeAnExplicitPublic_IsOnePublicSection()
  {
    var code = """
model SimpleModel
public
  Real x "description here";
protected
  Real y "description here";
end SimpleModel;
""";

    Assert.Empty(CheckRule(code, false));
  }

  [Fact]
  public void AComment_BeforeAnExplicitPublic_CountsAsTheImplicitSection()
  {
    // The element list before `public` holds only a comment. The text comparison counted any
    // non-empty text, and a comment is text, so this is two public sections - pinned as the
    // existing answer, not endorsed as the right one.
    var code = """
model SimpleModel
  // a comment and nothing else
public
  Real x "description here";
end SimpleModel;
""";

    var ruleFindings = CheckRule(code, false);

    Assert.Contains(ruleFindings, f => f.Summary.Contains("more than 1 public section"));
  }

  [Fact]
  public void TwoProtectedKeywords_AreTwoProtectedSections()
  {
    var code = """
model SimpleModel
protected
  Real x "description here";
protected
  Real y "description here";
end SimpleModel;
""";

    var ruleFindings = CheckRule(code, false);

    Assert.Contains(ruleFindings, f => f.Summary.Contains("more than 1 protected section"));
  }
}