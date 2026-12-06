using MLQT.Shared.Pages;

namespace MLQT.Shared.Tests.Pages;

/// <summary>
/// Code Review writes no <c>__MLQT</c> annotation into a library loaded for reference.
///
/// <para>Suppress rules and Exclude from auto-formatting asked only whether the class was a stub and
/// whether it had a repository, so a readable reference library - a tool's own copy of MSL, say -
/// offered both, and pressing either wrote into a vendor's file. Nothing checks a reference library
/// (<c>ReferenceOnlyScope</c>), so the waiver did nothing but change a file the user does not own.</para>
/// </summary>
public class CodeReviewReferenceLibraryTests : CodeReviewTestBase
{
    private const string File = """
        package Lib "lib"
          model A "a"
            Real a = 1;
          end A;
        end Lib;
        """;

    [Fact]
    public void AReferenceLibrarysClass_OffersNoAnnotationButtons()
    {
        LoadFile("Lib/package.mo", File);
        SetHead("Lib/package.mo", File.Replace("Real a = 1;", "Real a = 0;"));
        MarkLibraryReferenceOnly();

        var page = RenderPage();
        Select(page, "Lib.A");

        // The diff buttons come on in the same pass that decides the annotation buttons, so once they
        // are on the page has made up its mind - the buttons start disabled, and a check made before
        // then would pass whatever the page decided.
        WaitForDiffAvailable(page);
        Assert.True(SuppressRulesButton(page).HasAttribute("disabled"));
        Assert.True(FormattingExclusionButton(page).HasAttribute("disabled"));
    }

    [Fact]
    public void TheUsersOwnClass_StillOffersThem()
    {
        // The control: the same class in a library of the user's own.
        LoadFile("Lib/package.mo", File);

        var page = RenderPage();
        Select(page, "Lib.A");

        Eventually(page, () =>
        {
            Assert.False(SuppressRulesButton(page).HasAttribute("disabled"), SuppressRulesButton(page).OuterHtml);
            Assert.False(FormattingExclusionButton(page).HasAttribute("disabled"));
        });
    }

    [Fact]
    public void TheRefusalNamesTheClass() =>
        Assert.StartsWith("Lib.A is in a library loaded for reference", CodeReview.NotTheUsersClass("Lib.A"));
}
