using ModelicaParser.SpellChecking;

namespace ModelicaParser.Tests.SpellChecking;

/// <summary>
/// Checkers share one loaded copy of each language dictionary. The desktop app builds a checker for
/// every repository, and each used to load the bundled dictionaries for itself: 21 MB a repository,
/// measured, all of it the same. What is a checker's own - its accepted words - stays its own.
/// </summary>
public sealed class SpellCheckerSharedDictionariesTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "mlqt-shared-dictionaries", Guid.NewGuid().ToString("N"));

    public SpellCheckerSharedDictionariesTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private DictionarySource WriteDictionary(string name, params string[] words)
    {
        var affix = Path.Combine(_directory, name + ".aff");
        var dictionary = Path.Combine(_directory, name + ".dic");
        File.WriteAllText(affix, "SET UTF-8\n");
        File.WriteAllText(dictionary, words.Length + "\n" + string.Join("\n", words) + "\n");
        return new DictionarySource(affix, dictionary);
    }

    [Fact]
    public void TwoCheckersOfTheSameLanguages_ReadTheSameDictionaries()
    {
        var first = SpellChecker.Create(["en_US", "en_GB"], ["Pacejka"]);
        var second = SpellChecker.Create(["en_US", "en_GB"], ["Stodola"]);

        Assert.True(first.SharesDictionariesWith(second));
    }

    [Fact]
    public void CheckersOfDifferentLanguages_ShareOnlyWhatTheyHaveInCommon()
    {
        var american = SpellChecker.Create(["en_US"]);
        var british = SpellChecker.Create(["en_GB"]);
        var both = SpellChecker.Create(["en_US", "en_GB"]);

        Assert.False(american.SharesDictionariesWith(british));
        Assert.False(american.SharesDictionariesWith(both));
        Assert.True(american.IsCorrect("color"));
        Assert.False(british.IsCorrect("color"));
        Assert.True(both.IsCorrect("colour"));
    }

    [Fact]
    public void AcceptedWords_StayWithTheirOwnChecker()
    {
        // The reason there is a checker for each repository: one repository's accepted spellings
        // must not silence a finding in another. Sharing the dictionaries must not share these.
        var first = SpellChecker.Create(["en_US"], ["Pacejka"]);
        var second = SpellChecker.Create(["en_US"]);

        Assert.True(first.IsCorrect("Pacejka"));
        Assert.False(second.IsCorrect("Pacejka"));
    }

    [Fact]
    public void AnImportedDictionary_IsSharedToo()
    {
        var source = WriteDictionary("xx_XX", "zorblat");

        var first = SpellChecker.Create([], additionalDictionaries: [source]);
        var second = SpellChecker.Create([], additionalDictionaries: [source]);

        Assert.True(first.IsCorrect("zorblat"));
        Assert.True(first.SharesDictionariesWith(second));
    }

    [Fact]
    public void AnImportedDictionaryThatIsWrittenAgain_IsReadAgain()
    {
        // Importing a newer copy of a dictionary writes the same paths. A checker built afterwards
        // must read the file as it is now, not be handed the copy an older checker still holds.
        var source = WriteDictionary("xx_XX", "zorblat");
        var before = SpellChecker.Create([], additionalDictionaries: [source]);

        WriteDictionary("xx_XX", "zorblat", "quendle");
        var after = SpellChecker.Create([], additionalDictionaries: [source]);

        Assert.False(before.IsCorrect("quendle"));
        Assert.True(after.IsCorrect("quendle"));
        Assert.False(before.SharesDictionariesWith(after));
        GC.KeepAlive(before);
    }

    [Fact]
    public void ADictionaryIsLoadedAgain_AfterItsLastCheckerHasGone()
    {
        // Held weakly, so nothing is kept for a process that has finished checking; a checker built
        // later simply reads the dictionary again.
        var source = WriteDictionary("yy_YY", "zorblat");
        BuildAndDrop(source);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var later = SpellChecker.Create([], additionalDictionaries: [source]);

        Assert.True(later.IsCorrect("zorblat"));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void BuildAndDrop(DictionarySource source) =>
        Assert.True(SpellChecker.Create([], additionalDictionaries: [source]).IsCorrect("zorblat"));
}
