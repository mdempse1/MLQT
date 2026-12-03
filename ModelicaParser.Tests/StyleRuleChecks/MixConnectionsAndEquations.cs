using Xunit;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;
using ModelicaParser.StyleRules;
using ModelicaParser.Visitors;

namespace ModelicaParser.Tests.StyleRuleChecks;

public class MixConnectionsAndEquationsTests
{
    private List<LogMessage> CheckRule(string code, bool first)
    {
        var parseTree = ModelicaParserHelper.Parse(code);
        var visitor = new MixConnectionsAndEquations();
        visitor.Visit(parseTree);
        return visitor.RuleFindings;
    }

    [Fact]
    public void OnlyEquations_Correct()
    {
        // Arrange
        var code = """
model SimpleModel
  Real x "description here";
equation
  x=2;
  y=3;
end SimpleModel;
""";

        // Act
        var ruleFindings = CheckRule(code, true);

        // Assert
        Assert.Empty(ruleFindings);
    }

    [Fact]
    public void OnlyConnections_Correct()
    {
        // Arrange
        var code = """
model SimpleModel
  Real x "description here";
equation
  connect(a.x, b.y);
end SimpleModel;
""";

        // Act
        var ruleFindings = CheckRule(code, true);

        // Assert
        Assert.Empty(ruleFindings);
    }


    [Fact]
    public void MixEquationAndConnections_NotAllowed()
    {
        // Arrange
        var code = """
model SimpleModel
  Real x "description here";
equation
  connect(a.x, b.y);
  x = 2;
end SimpleModel;
""";

        // Act
        var ruleFindings = CheckRule(code, true);

        // Assert
        Assert.Single(ruleFindings);
    }   

    [Fact]
    public void ForLoopAndConnections_Allowed()
    {
        // Arrange
        var code = """
model SimpleModel
  Real x "description here";
equation
  for i in 1:10 loop
    connect(a.x, b.y);
  end for;
end SimpleModel;
""";

        // Act
        var ruleFindings = CheckRule(code, true);

        // Assert
        Assert.Empty(ruleFindings);
    }       

    [Fact]
    public void IfThenElseAndConnections_Allowed()
    {
        // Arrange
        var code = """
model SimpleModel
  Real x "description here";
equation
  if x == 1 then
    connect(a.x, b.y);
  else
    connect(a.y, b.z);
  end if;
end SimpleModel;
""";

        // Act
        var ruleFindings = CheckRule(code, true);

        // Assert
        Assert.Empty(ruleFindings);
    }    

    [Fact]
    public void WhenAndConnections_Allowed()
    {
        // Arrange
        var code = """
model SimpleModel
  Real x "description here";
equation
  when x == 1 then
    connect(a.x, b.y);
  end when;
end SimpleModel;
""";

        // Act
        var ruleFindings = CheckRule(code, true);

        // Assert
        Assert.Empty(ruleFindings);
    }      


    [Fact]
    public void AssertEquations_Allowed()
    {
        // Arrange
        var code = """
model SimpleModel
  Real x "description here";
equation
  assert(x > 0, "Something");
  connect(a.x, b.y);
end SimpleModel;
""";

        // Act
        var ruleFindings = CheckRule(code, true);

        // Assert
        Assert.Empty(ruleFindings);
    }

    [Fact]
    public void InitialEquation_IsNotCheckedForMixing()
    {
        // Covers VisitEquation_section when first child is "initial" (_isInitial = true path).
        // Connections in initial equation sections are not flagged.
        var code = """
model WithInitialEquation
  Real x;
initial equation
  x = 0;
equation
  connect(a.x, b.y);
end WithInitialEquation;
""";

        // Act
        var ruleFindings = CheckRule(code, true);

        // Assert - initial equation connect is not checked, regular equation only has connect
        Assert.Empty(ruleFindings);
    }

    // ---- Conditional connectors (MLS 4.4.5) ------------------------------------------------------

    [Fact]
    public void AConditionalInput_WiredAndSuppliedWhenSwitchedOff_IsNotMixing()
    {
        // How MSL's use_..._in blocks are written: a connect for the conditional input, and an
        // equation for the internal connector where the input is switched off.
        var code = """
model Source
  parameter Boolean use_k_in = false;
  parameter Real k = 1;
  Modelica.Blocks.Interfaces.RealInput k_in if use_k_in;
  Modelica.Blocks.Interfaces.RealOutput y;
protected
  Modelica.Blocks.Interfaces.RealInput k_in_internal;
equation
  connect(k_in, k_in_internal);
  if not use_k_in then
    k_in_internal = k;
  end if;
  connect(k_in_internal, y);
end Source;
""";

        Assert.Empty(CheckRule(code, true));
    }

    [Fact]
    public void ASupportFlange_ChosenByAnIfOverItsCondition_IsNotMixing()
    {
        // MSL's useSupport pattern, the connect inside the branch.
        var code = """
model Partial
  parameter Boolean useSupport = false;
  Flange support if useSupport;
  Flange internalSupport;
  Real phi_support;
equation
  if useSupport then
    connect(support, internalSupport);
  else
    phi_support = 0;
  end if;
  connect(internalSupport, other.flange);
end Partial;
""";

        Assert.Empty(CheckRule(code, true));
    }

    [Fact]
    public void AnEquationBesideTheConditionalWiring_IsStillMixing()
    {
        // Only the pattern is excused: an equation outside the if over the condition is reported.
        var code = """
model Source
  parameter Boolean use_k_in = false;
  Modelica.Blocks.Interfaces.RealInput k_in if use_k_in;
  Real x;
equation
  connect(k_in, k_in_internal);
  connect(a.y, b.u);
  x = 2;
end Source;
""";

        Assert.Single(CheckRule(code, true));
    }

    [Fact]
    public void AnIfOverAnotherCondition_IsStillMixing()
    {
        var code = """
model M
  parameter Boolean use_k_in = false;
  parameter Boolean other = false;
  Modelica.Blocks.Interfaces.RealInput k_in if use_k_in;
  Real x;
equation
  connect(a.y, b.u);
  if other then
    x = 2;
  else
    x = 3;
  end if;
end M;
""";

        Assert.Single(CheckRule(code, true));
    }

    [Fact]
    public void ConnectsOnlyToConditionalComponents_WithOtherEquations_AreNotMixing()
    {
        // The conditional wiring is not a connection for this rule, so the equations stand alone.
        var code = """
model M
  parameter Boolean use_heat = false;
  HeatPort heatPort if use_heat;
  Real x;
equation
  connect(heatPort, internalHeatPort);
  x = 2;
end M;
""";

        Assert.Empty(CheckRule(code, true));
    }
  }