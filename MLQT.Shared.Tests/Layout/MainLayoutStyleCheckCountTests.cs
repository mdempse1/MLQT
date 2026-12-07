using System.Text.RegularExpressions;
using Xunit;

namespace MLQT.Shared.Tests.Layout;

/// <summary>
/// "Style checking N model(s)" says how many classes the check looks at. It counted every affected
/// class, while <c>CheckModelsAsync</c> keeps only the user's own (<c>ReferenceOnlyScope.IsUsersClass</c>),
/// so a reload reaching a reference library announced thousands of classes the check then dropped.
/// </summary>
/// <remarks>Read as text, like <see cref="MainLayoutVcsSettingsReloadPolicyTests"/>, because MainLayout
/// cannot be rendered without every service in the application behind it.</remarks>
public class MainLayoutStyleCheckCountTests
{
    private static string MainLayoutSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "MLQT.Shared", "Layout", "MainLayout.razor.cs");
            if (File.Exists(candidate))
                return File.ReadAllText(candidate);
            dir = dir.Parent;
        }
        throw new InvalidOperationException("MainLayout.razor.cs not found from " + AppContext.BaseDirectory);
    }

    [Fact]
    public void EveryStyleCheckingCount_IsOfTheClassesTheCheckKeeps()
    {
        var source = MainLayoutSource();
        var messages = Regex.Matches(source, @"\$""Style checking \{(?<count>[^}]+)\}");

        Assert.NotEmpty(messages);
        foreach (Match m in messages)
        {
            var count = m.Groups["count"].Value;
            Assert.False(count.EndsWith(".Count", StringComparison.Ordinal),
                $"'Style checking {{{count}}}' counts the classes given, not those the check keeps - use ClassesToCheck");
        }
        Assert.Contains("ReferenceOnlyScope.IsUsersClass(LibraryDataService, RepositoryService)", source);
        Assert.Matches(@"private int ClassesToCheck\(IEnumerable<string> modelIds\) =>\s+modelIds\.Count\(ReferenceOnlyScope\.IsUsersClass\(", source);
    }
}
