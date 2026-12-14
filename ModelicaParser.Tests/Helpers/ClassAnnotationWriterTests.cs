using ModelicaParser.Helpers;

namespace ModelicaParser.Tests.Helpers;

/// <summary>
/// <see cref="ClassAnnotationWriter"/>: an agent that wanted an experiment on a class that already had an
/// annotation wrote a second <c>annotation(...);</c> before <c>end</c>, which does not parse. These hold
/// what it does instead - create the annotation, or merge into the one there is - and that it never
/// writes into the external clause's annotation (B446).
/// </summary>
public class ClassAnnotationWriterTests
{
    private static string Lf(string text) => text.Replace("\r\n", "\n");

    private static (string Code, IReadOnlyList<string> Changes) Set(string code, string? arguments, params string[] remove)
    {
        Assert.True(ClassAnnotationWriter.TrySet(Lf(code), arguments, remove, out var result, out var changes, out var error), error);
        Assert.Empty(ModelicaParserHelper.ParseWithErrors(result).errors);
        return (result, changes);
    }

    private static string Refused(string code, string? arguments, params string[] remove)
    {
        Assert.False(ClassAnnotationWriter.TrySet(Lf(code), arguments, remove, out var result, out _, out var error));
        Assert.Equal(Lf(code), result);
        return error!;
    }

    private static CompositionAnnotations.Parts Parts(string code)
        => CompositionAnnotations.Of(ModelicaParserHelper.Parse(code).class_definition()[0]
            .class_specifier().long_class_specifier().composition());

    private static string? Text(modelicaParser.AnnotationContext? annotation)
        => annotation?.class_modification().GetText();

    private const string NoAnnotation = """
        model M
          Real x;
        equation
          x = 1;
        end M;
        """;

    private const string WithAnnotation = """
        model M
          Real x;
        equation
          x = 1;
          annotation (experiment(StartTime=0, StopTime=1, Tolerance=1e-6), Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
        end M;
        """;

    [Fact]
    public void AClassWithNone_GetsOneBeforeEnd_IndentedAsItsElements()
    {
        var (code, changes) = Set(NoAnnotation, "experiment(StopTime=10)");

        Assert.Contains("  x = 1;\n  annotation(experiment(StopTime=10));\nend M;", code);
        Assert.Equal(["experiment added"], changes);
    }

    [Fact]
    public void AnExistingArgument_IsMergedArgumentByArgument()
    {
        var (code, changes) = Set(WithAnnotation, "experiment(StopTime=10, Interval=0.01)");

        Assert.Single(Parts(code).ClassLevel);
        Assert.Contains("experiment(StartTime=0, StopTime=10, Tolerance=1e-6, Interval=0.01)", code);
        Assert.Contains("Icon(graphics=", code);
        Assert.Contains("experiment.StopTime: 1 -> 10", changes);
        Assert.Contains("experiment.Interval added", changes);
    }

    [Fact]
    public void ANewName_JoinsTheAnnotationThereIs()
    {
        var (code, changes) = Set(WithAnnotation, "__Dymola_experimentSetupOutput(events=false)");

        Assert.Single(Parts(code).ClassLevel);
        Assert.Contains("Tolerance=1e-6), Icon(", code);
        Assert.Contains("})}), __Dymola_experimentSetupOutput(events=false));", code);
        Assert.Equal(["__Dymola_experimentSetupOutput added"], changes);
    }

    [Fact]
    public void TheWholeAnnotationAsWritten_IsAcceptedToo()
    {
        var (code, _) = Set(WithAnnotation, "  annotation (experiment(StopTime=5));  ");

        Assert.Contains("StopTime=5", code);
        Assert.Single(Parts(code).ClassLevel);
    }

    [Fact]
    public void AValue_ReplacesWhatWasThereWhole_ArraysIncluded()
    {
        var (code, changes) = Set(WithAnnotation, "Icon(graphics={Ellipse(extent={{-50,-50},{50,50}})})");

        // Both are Icon(...): merged, and graphics is a value, so it is replaced, not added to.
        Assert.Contains("Icon(graphics={Ellipse(extent={{-50,-50},{50,50}})})", code);
        Assert.DoesNotContain("Rectangle", code);
        Assert.StartsWith("Icon.graphics: {Rectangle(", changes.Single());
        Assert.Contains(" -> {Ellipse(", changes.Single());
    }

    [Fact]
    public void AChangeOfShape_ReplacesTheArgument()
    {
        var (code, changes) = Set("""
            model M
              annotation (Evaluate=false);
            end M;
            """, "Evaluate(x=1)");

        Assert.Contains("annotation (Evaluate(x=1));", code);
        Assert.Equal(["Evaluate replaced"], changes);
    }

    [Fact]
    public void WhatTheAnnotationAlreadySays_ChangesNothing()
    {
        var (code, changes) = Set(WithAnnotation, "experiment(StopTime = 1)");

        Assert.Equal(Lf(WithAnnotation), code);
        Assert.Equal(["the annotation already said that; nothing changed"], changes);
    }

    [Fact]
    public void Remove_TakesAnArgumentOut_WithItsComma()
    {
        var (code, changes) = Set(WithAnnotation, null, "experiment.Tolerance");

        Assert.Contains("experiment(StartTime=0, StopTime=1)", code);
        Assert.Equal(["experiment.Tolerance removed"], changes);
    }

    [Fact]
    public void Remove_TakesAParentLeftEmpty_AndAnAnnotationLeftEmpty()
    {
        const string source = """
            model M
              Real x;
              annotation (experiment(StopTime=1));
            end M;
            """;

        var (code, _) = Set(source, null, "experiment.StopTime");

        Assert.Equal("model M\n  Real x;\nend M;", code);
        Assert.Empty(Parts(code).ClassLevel);
    }

    [Fact]
    public void Remove_KeepsAParentThatHasAValue()
    {
        var (code, _) = Set("""
            model M
              annotation (a(b=1) = 2);
            end M;
            """, null, "a.b");

        Assert.Contains("annotation (a() = 2);", code);
    }

    [Fact]
    public void Remove_OfWhatIsNotThere_SaysSo()
    {
        var (code, changes) = Set(WithAnnotation, null, "experiment.Interval", "Diagram");

        Assert.Equal(Lf(WithAnnotation), code);
        Assert.Equal(["experiment.Interval was not in the class annotation", "Diagram was not in the class annotation"], changes);
    }

    [Fact]
    public void RemoveThenGive_ReplacesTheArgumentWhole()
    {
        var (code, _) = Set(WithAnnotation, "experiment(StopTime=2)", "experiment");

        Assert.Contains("experiment(StopTime=2)", code);
        Assert.DoesNotContain("Tolerance", code);
        Assert.DoesNotContain("StartTime", code);
    }

    [Fact]
    public void Remove_EveryCopyOfANameWrittenTwice()
    {
        var (code, changes) = Set("""
            model M
              annotation (__Dymola_Commands(file="a.mos" "A", file="b.mos" "B"), Icon());
            end M;
            """, null, "__Dymola_Commands.file");

        Assert.Contains("annotation (Icon());", code);
        Assert.Equal(["__Dymola_Commands.file removed"], changes);
    }

    [Fact]
    public void ANameWrittenTwice_HasItsFirstCopyReplaced_AndSaysHowToHaveOnlyOne()
    {
        var (code, changes) = Set("""
            model M
              annotation (__Dymola_Commands(file="a.mos" "A", file="b.mos" "B"));
            end M;
            """, "__Dymola_Commands(file=\"c.mos\" \"C\")");

        Assert.Contains("file=\"c.mos\" \"C\", file=\"b.mos\" \"B\"", code);
        Assert.Contains("remove [\"__Dymola_Commands.file\"]", changes.Single());
    }

    [Fact]
    public void ALeadingAnnotation_IsWhereANameItHasIsChanged()
    {
        var (code, _) = Set("""
            function f
              annotation (Inline=true);
              input Real x;
              output Real y;
            algorithm
              y := x;
              annotation (Documentation(info="i"));
            end f;
            """, "Inline=false, smoothOrder=1");

        var parts = Parts(code);
        Assert.Equal("(Inline=false)", Text(parts.Leading));
        Assert.Equal("(Documentation(info=\"i\"),smoothOrder=1)", Text(parts.Trailing));
    }

    [Fact]
    public void ALeadingAnnotationAlone_TakesNewNames()
    {
        var (code, _) = Set("""
            function f
              annotation (Inline=true);
              input Real x;
            end f;
            """, "smoothOrder=1");

        Assert.Equal("(Inline=true,smoothOrder=1)", Text(Parts(code).Leading));
        Assert.Null(Parts(code).Trailing);
    }

    [Fact]
    public void TheExternalClausesAnnotation_IsNeverWrittenInto()
    {
        var (code, _) = Set("""
            function f
              input Real x;
            external "C" g(x) annotation (Library="lib");
            end f;
            """, "Documentation(info=\"d\")");

        var parts = Parts(code);
        Assert.Equal("(Library=\"lib\")", Text(parts.External));
        Assert.Equal("(Documentation(info=\"d\"))", Text(parts.Trailing));
    }

    [Fact]
    public void TheExternalClausesAnnotation_IsNotWhereANameIsRemovedFrom()
    {
        var (code, changes) = Set("""
            function f
              input Real x;
            external "C" g(x) annotation (Library="lib");
            end f;
            """, null, "Library");

        Assert.Contains("annotation (Library=\"lib\")", code);
        Assert.Equal(["Library was not in the class annotation"], changes);
    }

    [Fact]
    public void AnArgumentOnALineOfItsOwn_HasTheNewOneOnALineOfItsOwn()
    {
        var (code, _) = Set("""
            model M
              annotation (
                experiment(StopTime=1),
                Icon());
            end M;
            """, "Diagram()");

        Assert.Contains("    Icon(),\n    Diagram());", code);
    }

    [Fact]
    public void AnEmptyModification_TakesTheArgumentInsideItsBrackets()
    {
        var (code, _) = Set("""
            model M
              annotation (experiment());
            end M;
            """, "experiment(StopTime=1)");

        Assert.Contains("annotation (experiment(StopTime=1));", code);
    }

    [Fact]
    public void AValueBesideAModification_IsSetOrAdded()
    {
        var (set, setChanges) = Set("""
            model M
              annotation (a(b=1) = 2);
            end M;
            """, "a(b=1) = 3");
        Assert.Contains("a(b=1) = 3", set);
        Assert.Equal(["a: 2 -> 3"], setChanges);

        var (added, addedChanges) = Set("""
            model M
              annotation (a(b=1));
            end M;
            """, "a(c=2) = 3");
        Assert.Contains("a(b=1, c=2) = 3", added);
        Assert.Equal(["a.c added", "a = 3 added"], addedChanges);
    }

    [Fact]
    public void ADescription_IsSetOrAdded()
    {
        var (set, _) = Set("""
            model M
              annotation (__Dymola_Commands(file="a.mos" "old"));
            end M;
            """, "__Dymola_Commands(file=\"a.mos\" \"new\")");
        Assert.Contains("file=\"a.mos\" \"new\"", set);

        var (added, changes) = Set("""
            model M
              annotation (a(b=1));
            end M;
            """, "a(b=1) \"why\"");
        Assert.Contains("a(b=1) \"why\"", added);
        Assert.Equal(["a description set"], changes);
    }

    [Fact]
    public void ADescriptionOnAMergedArgument_IsReplaced_OrLeftWhenTheSame()
    {
        const string source = """
            model M
              annotation (a(b=1) "old");
            end M;
            """;

        var (changed, changes) = Set(source, "a(b=2) \"new\"");
        Assert.Contains("a(b=2) \"new\"", changed);
        Assert.Equal(["a.b: 1 -> 2", "a description set"], changes);

        var (same, sameChanges) = Set(source, "a(b=1) \"old\"");
        Assert.Equal(Lf(source), same);
        Assert.Equal(["the annotation already said that; nothing changed"], sameChanges);
    }

    [Fact]
    public void AnAnnotationSharingItsLine_IsRemovedAlone()
    {
        var (code, _) = Set("model M Real x; annotation(Icon()); end M;", null, "Icon");

        Assert.Equal("model M Real x;  end M;", code);
    }

    [Fact]
    public void ARemovalPathWithNoName_RemovesNothing()
    {
        var (code, changes) = Set(WithAnnotation, null, "''");

        Assert.Equal(Lf(WithAnnotation), code);
        Assert.Equal(["'' was not in the class annotation"], changes);
    }

    [Fact]
    public void EachAndFinal_ThatDiffer_ReplaceTheArgument()
    {
        var (code, changes) = Set("""
            model M
              annotation (a(b=1));
            end M;
            """, "final a(c=2)");

        Assert.Contains("annotation (final a(c=2));", code);
        Assert.Equal(["a replaced"], changes);
    }

    [Fact]
    public void ALongValue_IsShortenedInTheNote()
    {
        var (_, changes) = Set("""
            model M
              annotation (x="short");
            end M;
            """, $"x=\"{new string('a', 100)}\"");

        Assert.EndsWith("...", changes.Single());
    }

    [Fact]
    public void ACrlfClass_StaysCrlf()
    {
        var crlf = Lf(NoAnnotation).Replace("\n", "\r\n");
        Assert.True(ClassAnnotationWriter.TrySet(crlf, "experiment(StopTime=1)", null, out var code, out _, out var error), error);

        Assert.Contains("  annotation(experiment(StopTime=1));\r\nend M;", code);
        Assert.DoesNotMatch("(?<!\r)\n", code);
    }

    [Fact]
    public void AClassOnOneLine_TakesTheAnnotationBesideEnd()
    {
        var (code, _) = Set("model M Real x; end M;", "experiment(StopTime=1)");

        Assert.Equal("model M Real x; annotation(experiment(StopTime=1)); end M;", code);
    }

    [Fact]
    public void NothingToDo_IsRefused()
        => Assert.Contains("give the annotation's arguments", Refused(NoAnnotation, "  ", "", " "));

    [Fact]
    public void TextThatDoesNotParse_IsRefused_NamingTheText()
        => Assert.Contains("the annotation text does not parse", Refused(NoAnnotation, "experiment(StopTime=)"));

    [Fact]
    public void AnEmptyAnnotation_IsRefused()
        => Assert.Contains("has no arguments", Refused(NoAnnotation, "/* nothing */"));

    [Fact]
    public void AnEmptyAnnotationWithNothingToRemove_IsNothingToDo()
        => Assert.Contains("give the annotation's arguments", Refused(NoAnnotation, "annotation();"));

    [Fact]
    public void ARedeclaration_IsRefused()
        => Assert.Contains("is not a modification", Refused(NoAnnotation, "redeclare model X = Y"));

    [Fact]
    public void ANameGivenTwice_IsRefused()
        => Assert.Contains("'experiment' is given twice", Refused(NoAnnotation, "experiment(StopTime=1), experiment(Tolerance=1e-6)"));

    [Fact]
    public void AClassThatDoesNotParse_IsRefused()
        => Assert.Contains("does not parse", Refused("model M Real x end M;", "experiment(StopTime=1)"));

    [Fact]
    public void AShortClass_IsRefused_PointingAtReplace()
        => Assert.Contains("change it with replace", Refused("model A = B(k=1);", "experiment(StopTime=1)"));

    [Fact]
    public void AValueBeforeADescription_GoesBeforeIt()
    {
        var (code, _) = Set("""
            model M
              annotation (a(b=1) "d");
            end M;
            """, "a(b=1) = 2");

        Assert.Contains("a(b=1) = 2 \"d\"", code);
    }

    [Fact]
    public void AValueAndADescription_AddedTogether_GoInThatOrder()
    {
        // Both go after the brackets: inserted apart at one offset, the description came first and the
        // result, a(b=1) "d" = 2, did not parse.
        var (code, changes) = Set("""
            model M
              annotation (a(b=1));
            end M;
            """, "a(b=1) = 2 \"d\"");

        Assert.Contains("a(b=1) = 2 \"d\"", code);
        Assert.Contains("a = 2 added", changes);
        Assert.Contains("a description set", changes);
    }

    [Theory]
    [InlineData("experiment.StopTime=10", "experiment(StopTime=...)")]
    [InlineData("a.b.c=1", "a(b(c=...))")]
    public void ADottedName_IsRefused_WithItsNestedForm(string arguments, string nested)
    {
        // Merged by its whole name, it was added beside experiment(...), modifying the element twice.
        var error = Refused("""
            model M
              annotation (experiment(StopTime=1));
            end M;
            """, arguments);

        Assert.Contains(nested, error);
    }
}
