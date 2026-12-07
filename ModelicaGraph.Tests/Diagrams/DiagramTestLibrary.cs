using ModelicaGraph.DataTypes;

namespace ModelicaGraph.Tests.Diagrams;

/// <summary>
/// The library the <c>Diagrams/</c> tests draw from, and a graph to load it and the classes under
/// test into.
/// </summary>
/// <remarks>
/// <c>Pin</c> draws a Rectangle on its icon layer and an Ellipse on its diagram layer, so which layer
/// a component wears is visible from the primitive alone. <c>Plain</c> has no diagram layer. <c>Two</c>
/// shows <c>p</c> and <c>n</c> on its icon - <c>n</c> through an <c>iconTransformation</c> - and a
/// <c>q</c> that is there only when <c>use_q</c> is; it also holds a model, which an icon does not
/// draw, and a protected pin, which its users do not see. <c>Base</c> places <c>e</c>, <c>f</c> and
/// a protected <c>g</c>, and draws one Line across its diagram.
/// </remarks>
internal static class DiagramTestLibrary
{
    public const string Library = """
        package P
          connector Pin "A pin with both layers"
            Real v;
            flow Real i;
            annotation(Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}),
              Diagram(graphics={Ellipse(extent={{-40,-40},{40,40}})}));
          end Pin;
          connector Plain "A pin with no diagram layer"
            Real v;
            flow Real i;
            annotation(Icon(graphics={Polygon(points={{-100,100},{100,0},{-100,-100}})}));
          end Plain;
          connector Framed "A diagram layer that states a coordinate system and draws nothing"
            Real v;
            flow Real i;
            annotation(Icon(graphics={Polygon(points={{-100,100},{100,0},{-100,-100}})}),
              Diagram(coordinateSystem(extent={{-100,-100},{100,100}})));
          end Framed;
          model Inner "A model inside Two"
            annotation(Icon(graphics={Ellipse(extent={{-100,-100},{100,100}})}));
          end Inner;
          model Two "Two pins, a switchable third, a model and a protected pin"
            parameter Boolean use_q = false;
            Pin p annotation(Placement(transformation(extent={{-110,-10},{-90,10}})));
            Pin n annotation(Placement(transformation(extent={{90,-10},{110,10}}),
              iconTransformation(extent={{90,40},{110,60}})));
            Pin q if use_q annotation(Placement(transformation(extent={{-10,90},{10,110}})));
            Inner inside annotation(Placement(transformation(extent={{-10,-10},{10,10}})));
            Pin loose "A connector with no placement";
          protected
            Pin hidden annotation(Placement(transformation(extent={{-10,-110},{10,-90}})));
            annotation(Icon(graphics={Rectangle(extent={{-100,-50},{100,50}})}));
          end Two;
          model Alias = Two "Two by another name, with no icon of its own";
          model Badge = Two "Two by another name, with an icon of its own"
            annotation(Icon(graphics={Polygon(points={{-100,-100},{100,-100},{0,100}})}));
          model Lost = Missing.Thing "A short class of a class that is not loaded";
          model One "Only a switchable pin"
            parameter Boolean use_q = false;
            Pin q if use_q annotation(Placement(transformation(extent={{-10,90},{10,110}})));
            annotation(Icon(graphics={Rectangle(extent={{-100,-50},{100,50}})}));
          end One;
          model Concrete "What Base's e is redeclared to"
            extends Two;
            annotation(Icon(graphics={Ellipse(extent={{-100,-100},{100,100}})}));
          end Concrete;
          partial model Base "Places e, f and a protected g, and draws a line"
            replaceable Two e annotation(Placement(transformation(extent={{-100,-10},{-80,10}})));
            Two f annotation(Placement(transformation(extent={{80,-10},{100,10}})));
            parameter Real k = 1 "Not on the diagram";
          protected
            Two g annotation(Placement(transformation(extent={{-10,80},{10,100}})));
            annotation(Diagram(graphics={Line(points={{-100,0},{100,0}})}));
          end Base;
          model WithAlias "Declares a component under an alias import"
            import M = P.Types;
            Two t annotation(Placement(transformation(extent={{0,0},{10,10}})));
          end WithAlias;
          model Wide "States its own diagram coordinate system"
            annotation(Diagram(coordinateSystem(extent={{-200,-100},{200,100}})));
          end Wide;
          package Types
            type Mode = enumeration(A, B);
          end Types;
        end P;
        """;

    /// <summary>The library, and each of <paramref name="classes"/> as a top-level file of its own.</summary>
    public static DirectedGraph Load(params string[] classes)
    {
        var graph = new DirectedGraph();
        var root = Path.Combine(Path.GetTempPath(), "DiagramTestLibrary");
        GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, "P", "package.mo"), Library);
        for (var i = 0; i < classes.Length; i++)
            GraphBuilder.LoadModelicaFile(graph, Path.Combine(root, $"Test{i}.mo"), classes[i]);
        return graph;
    }

    /// <summary>The stored source of a class in <paramref name="graph"/>.</summary>
    public static string CodeOf(DirectedGraph graph, string classId)
        => graph.GetNode<ModelNode>(classId)!.Definition.ModelicaCode!;
}
