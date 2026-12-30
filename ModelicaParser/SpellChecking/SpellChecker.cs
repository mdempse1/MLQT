using System.Collections.Concurrent;
using System.Reflection;
using WeCantSpell.Hunspell;

namespace ModelicaParser.SpellChecking;

/// <summary>
/// Represents a Hunspell dictionary loaded from file paths.
/// </summary>
public record DictionarySource(string AffixFilePath, string DictionaryFilePath);

/// <summary>
/// Thread-safe spell checker backed by Hunspell dictionaries.
/// Supports multiple language dictionaries, a custom user word list,
/// and per-call context words (e.g. model-scoped component names).
/// </summary>
public class SpellChecker
{
    private readonly List<WordList> _dictionaries;

    /// <summary>
    /// The accepted words, as an immutable snapshot swapped on write.
    /// </summary>
    /// <remarks>
    /// A lock used to guard every read of this, and <see cref="IsCorrect"/> is called once per word
    /// of every description and documentation string in a library - millions of times, on every core
    /// at once. Measured over MSL the spell rules were **half of the whole check**, and a
    /// micro-benchmark scaled 4.8x on 24 threads rather than the ~24x the work allows. Accepting a
    /// word is something a person does a few times a day; reading the list happens millions of times
    /// a minute, so the copy belongs on the write (B128).
    /// </remarks>
    private volatile HashSet<string> _customWords;

    /// <summary>Guards writers against each other. Readers never take it.</summary>
    private readonly object _customWordsLock = new();

    /// <summary>
    /// Whether a word is known to the custom list or the dictionaries, remembered.
    /// </summary>
    /// <remarks>
    /// <para>The dictionary lookup is the expensive half and it is a pure function of the word, so
    /// the second time a library mentions "temperature" the answer is already here. A library's prose
    /// repeats itself enormously - MSL asks about 6,487 classes' worth of description strings drawn
    /// from a vocabulary of a few tens of thousands of distinct words.</para>
    ///
    /// <para>Context words are deliberately *not* part of the key: they differ per class, so they are
    /// checked before this and a hit there never reaches the cache. Caching them would make the key a
    /// set, which costs more to hash than the lookup it would save.</para>
    /// </remarks>
    private ConcurrentDictionary<string, bool> _known = new(StringComparer.Ordinal);

    private SpellChecker(List<WordList> dictionaries, HashSet<string> customWords)
    {
        _dictionaries = dictionaries;
        _customWords = customWords;
    }

    /// <summary>
    /// Returns the language codes for the bundled embedded dictionaries.
    /// </summary>
    public static IReadOnlyList<string> BundledLanguageCodes => ["en_US", "en_GB"];

    /// <summary>
    /// A language as it was asked for, written the way a dictionary is named: trimmed, <c>-</c> read
    /// as <c>_</c>, and a bundled language in its own spelling whatever the case. <c>en_UK</c>, which
    /// is not a locale but is what people write for British English, is <c>en_GB</c>. Anything else
    /// comes back otherwise as given, for an imported dictionary to match.
    /// </summary>
    /// <remarks>
    /// A language is named in a committed settings file, by a person or an agent, and they write
    /// <c>en-GB</c> - the browser's form - as often as <c>en_GB</c>, Hunspell's. Taken literally that
    /// loaded no dictionary at all, so every word of every description was reported misspelled, and
    /// the warning that said no dictionary was installed for <c>en-GB</c> read as an installer that
    /// had left one out (B529).
    /// </remarks>
    public static string NormaliseLanguageCode(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var written = code.Trim().Replace('-', '_');
        if (string.Equals(written, "en_UK", StringComparison.OrdinalIgnoreCase))
            return "en_GB";
        return BundledLanguageCodes.FirstOrDefault(b => string.Equals(b, written, StringComparison.OrdinalIgnoreCase))
               ?? written;
    }

    /// <summary>
    /// Creates a SpellChecker with the specified language dictionaries and custom words.
    /// Dictionaries are loaded from embedded resources and/or file paths.
    /// </summary>
    /// <param name="languageCodes">Language codes to load from embedded resources (e.g. "en_US", "en_GB"). Defaults to both.</param>
    /// <param name="customWords">Additional custom words to accept as correct.</param>
    /// <param name="additionalDictionaries">Additional Hunspell dictionaries loaded from file paths.</param>
    /// <exception cref="InvalidOperationException">A dictionary or term list this assembly bundles is
    /// not among its embedded resources - a build that renamed or dropped them, which an obfuscator
    /// can. A language code that is not bundled is skipped, as before; one that is bundled and cannot
    /// be read is a broken build, and reported as one rather than checked with no dictionary.</exception>
    public static SpellChecker Create(
        IEnumerable<string>? languageCodes = null,
        IEnumerable<string>? customWords = null,
        IEnumerable<DictionarySource>? additionalDictionaries = null)
        => Create(typeof(SpellChecker).Assembly, languageCodes, customWords, additionalDictionaries);

    /// <summary>
    /// <see cref="Create(IEnumerable{string}?, IEnumerable{string}?, IEnumerable{DictionarySource}?)"/>
    /// reading its bundled resources from <paramref name="resources"/>, so a test can hand it an
    /// assembly that has none.
    /// </summary>
    /// <remarks>
    /// The public overload names the assembly by type rather than with
    /// <c>Assembly.GetExecutingAssembly()</c>, which answers for whichever method's body it ends up
    /// in: inlined by the JIT or merged by an obfuscator, that is another assembly, with no
    /// dictionaries in it.
    /// </remarks>
    internal static SpellChecker Create(
        Assembly resources,
        IEnumerable<string>? languageCodes,
        IEnumerable<string>? customWords,
        IEnumerable<DictionarySource>? additionalDictionaries)
    {
        var codes = languageCodes?.ToList() ?? ["en_US", "en_GB"];
        var bundled = codes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(NormaliseLanguageCode)
            .Where(BundledLanguageCodes.Contains)
            .Distinct()
            .ToList();
        var dictionaries = new List<WordList>();

        foreach (var code in bundled)
        {
            dictionaries.Add(SharedWordLists.GetOrLoad($"bundled|{resources.FullName}|{code}", () =>
            {
                using var affStream = OpenBundled(resources, $"{code}.aff");
                using var dicStream = OpenBundled(resources, $"{code}.dic");
                return WordList.CreateFromStreams(dicStream, affStream);
            }));
        }

        // Load additional dictionaries from file paths
        if (additionalDictionaries != null)
        {
            foreach (var source in additionalDictionaries)
            {
                if (File.Exists(source.AffixFilePath) && File.Exists(source.DictionaryFilePath))
                {
                    dictionaries.Add(SharedWordLists.GetOrLoad(SharedWordLists.FileKey(source), () =>
                        WordList.CreateFromFiles(source.DictionaryFilePath, source.AffixFilePath)));
                }
            }
        }

        // Build custom words set (case-insensitive)
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (customWords != null)
        {
            foreach (var word in customWords)
            {
                if (!string.IsNullOrWhiteSpace(word))
                    words.Add(word.Trim());
            }
        }

        // The built-in Modelica terms: the dialect-neutral list, plus the list for each chosen
        // language. The dialect lists are the American and British spellings of terms neither
        // dictionary carries — loading only the chosen one is what keeps a repository that has
        // settled on one spelling from being handed the other.
        LoadTerms(resources, "modelica_terms.txt", words);
        foreach (var code in bundled)
            LoadTerms(resources, $"modelica_terms_{code}.txt", words);

        return new SpellChecker(dictionaries, words);
    }

    /// <summary>
    /// Whether this checker and <paramref name="other"/> read the same loaded dictionaries, object for
    /// object, which is what holds <see cref="SharedWordLists"/> to its purpose in a test.
    /// </summary>
    internal bool SharesDictionariesWith(SpellChecker other) =>
        _dictionaries.Count == other._dictionaries.Count
        && _dictionaries.Zip(other._dictionaries).All(pair => ReferenceEquals(pair.First, pair.Second));

    /// <summary>
    /// The language dictionaries loaded now, one copy of each for every checker that uses it.
    /// </summary>
    /// <remarks>
    /// <para>A loaded dictionary is about ten megabytes and is only ever read - a checker's own words
    /// are kept apart, in its custom list - so nothing is gained by a copy for each checker. The
    /// desktop app builds a checker for every repository, and each loaded both bundled dictionaries
    /// for itself: 21 MB a repository, measured, all of it the same.</para>
    ///
    /// <para>Held weakly: a dictionary lives while a checker uses it and goes with the last one, so
    /// this keeps nothing a process has finished with. A dictionary file is keyed by its size and
    /// write time as well as its path, so one imported again is read again.</para>
    /// </remarks>
    private static class SharedWordLists
    {
        private static readonly Dictionary<string, WeakReference<WordList>> Loaded = new(StringComparer.Ordinal);

        public static WordList GetOrLoad(string key, Func<WordList> load)
        {
            // Loaded under the lock, so two checkers built at once share the one read. It is a
            // fraction of a second, and nothing but another build waits for it.
            lock (Loaded)
            {
                if (Loaded.TryGetValue(key, out var held) && held.TryGetTarget(out var shared))
                    return shared;

                foreach (var gone in Loaded.Where(entry => !entry.Value.TryGetTarget(out _)).Select(entry => entry.Key).ToList())
                    Loaded.Remove(gone);

                var wordList = load();
                Loaded[key] = new WeakReference<WordList>(wordList);
                return wordList;
            }
        }

        public static string FileKey(DictionarySource source) =>
            $"file|{Stamp(source.DictionaryFilePath)}|{Stamp(source.AffixFilePath)}";

        private static string Stamp(string path)
        {
            var file = new FileInfo(path);
            return $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        }
    }

    /// <summary>
    /// Adds the words from an embedded term list, skipping blank lines and <c>#</c> comments so the
    /// lists can carry their own explanation and be grouped by subject. Only bundled lists are asked
    /// for - the neutral one and each bundled language's - so one that is missing is a broken build.
    ///
    /// <para>The dialect lists are named <c>modelica_terms_en_US.txt</c>, not
    /// <c>modelica_terms.en_US.txt</c>: MSBuild reads a language between two dots as a culture and
    /// compiles the file into a satellite assembly, where it is not an embedded resource of this one
    /// and never loads.</para>
    /// </summary>
    private static void LoadTerms(Assembly resources, string fileName, HashSet<string> words)
    {
        using var stream = OpenBundled(resources, fileName);
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length > 0 && line[0] != '#')
                words.Add(line);
        }
    }

    /// <summary>
    /// One of the files in <c>SpellChecking/Dictionaries</c>, which the project embeds whole. Missing
    /// is never a choice the caller made, so it throws, naming what the assembly does carry: checking
    /// on without it reported every word as misspelled, or none, with nothing in the log to say why.
    /// </summary>
    private static Stream OpenBundled(Assembly resources, string fileName)
    {
        var name = $"ModelicaParser.SpellChecking.Dictionaries.{fileName}";
        return resources.GetManifestResourceStream(name)
               ?? throw new InvalidOperationException(
                   $"The bundled spelling resource '{name}' is not embedded in {resources.GetName().Name}. " +
                   "Was the assembly renamed, or its resources renamed or removed (an obfuscator can do " +
                   $"either)? It carries: {string.Join(", ", resources.GetManifestResourceNames().DefaultIfEmpty("nothing"))}.");
    }

    /// <summary>
    /// Checks whether a word is spelled correctly against all loaded dictionaries,
    /// custom words, and optional context words.
    ///
    /// <para>The possessive of an accepted word is accepted too. Hunspell dictionaries carry no
    /// possessive forms, and neither does a hand-written word list, so without this every
    /// "Stodola's" is reported while every "Stodola" beside it is fine — which reads as the word
    /// list not being used at all.</para>
    /// </summary>
    /// <param name="word">The word to check.</param>
    /// <param name="contextWords">Optional per-call context words (e.g. component names in scope).</param>
    /// <returns>True if the word is found in any dictionary, custom words, or context words.</returns>
    public bool IsCorrect(string word, IReadOnlySet<string>? contextWords = null)
    {
        if (string.IsNullOrWhiteSpace(word))
            return true;

        if (IsKnown(word, contextWords))
            return true;

        var possessed = PossessiveBaseOf(word);
        return possessed is not null && IsKnown(possessed, contextWords);
    }

    /// <summary>The word itself, against context words, custom words and the dictionaries.</summary>
    private bool IsKnown(string word, IReadOnlySet<string>? contextWords)
    {
        // Context words first: they are per class, so they cannot be cached with the rest, and a set
        // lookup is cheaper than anything below anyway.
        if (contextWords != null && contextWords.Contains(word))
            return true;

        // Everything else is a pure function of the word, so it is asked once per distinct word per
        // process rather than once per occurrence.
        return _known.GetOrAdd(word, KnownToCustomWordsOrDictionaries);
    }

    /// <summary>The half of the answer that does not depend on which class is being checked.</summary>
    private bool KnownToCustomWordsOrDictionaries(string word)
    {
        // No lock: the field is swapped for a new set on write, never mutated in place.
        if (_customWords.Contains(word))
            return true;

        foreach (var dict in _dictionaries)
        {
            if (dict.Check(word))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The word a possessive belongs to ("Stodola's" -> "Stodola"), or null if this is not one.
    /// Both the typewriter apostrophe and the typographic one are recognised, because documentation
    /// prose carries either. A trailing bare apostrophe ("Jones'") never reaches here — the tokenizer
    /// trims it — so only the "'s" form is handled.
    ///
    /// <para>Public because anything recording an accepted word needs the same rule: accepting the
    /// possessive would put a form in the list that <see cref="IsCorrect"/> already derives, and the
    /// list is a file the team reads.</para>
    /// </summary>
    public static string? PossessiveBaseOf(string word) =>
        word.Length > 2 && (word[^1] == 's' || word[^1] == 'S') && (word[^2] == '\'' || word[^2] == '\u2019')
            ? word[..^2]
            : null;

    /// <summary>
    /// Returns spelling suggestions for a misspelled word: near matches among the accepted words
    /// first, then whatever the language dictionaries offer.
    ///
    /// <para>The accepted words come first because they are the likelier intent. A term someone took
    /// the trouble to accept for this repository is part of its vocabulary — mistype "Pacejka" as
    /// "Pacjeka" and no English dictionary has anything useful to say, while the repository has the
    /// exact word one transposition away and used to keep it to itself.</para>
    /// </summary>
    public IReadOnlyList<string> Suggest(string word)
    {
        if (string.IsNullOrWhiteSpace(word))
            return [];

        var accepted = NearbyAcceptedWords(word);

        var suggestions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dict in _dictionaries)
        {
            foreach (var suggestion in dict.Suggest(word))
            {
                suggestions.Add(suggestion);
            }
        }

        if (accepted.Count > 0)
        {
            suggestions.ExceptWith(accepted);   // an accepted word is offered once, in its own casing
            return [.. accepted, .. suggestions.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)];
        }

        return suggestions.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Accepted words within a typo's distance of <paramref name="word"/>, closest first. Bounded by
    /// length so a long list of accepted terms costs a length comparison for most of them.
    /// </summary>
    private List<string> NearbyAcceptedWords(string word)
    {
        // One edit for a short word, two for anything longer: enough for the ordinary typo, and tight
        // enough that a repository's vocabulary does not start answering for unrelated words.
        var limit = word.Length <= 4 ? 1 : 2;
        var hits = new List<(string Word, int Distance)>();

        lock (_customWordsLock)
        {
            foreach (var candidate in _customWords)
            {
                if (Math.Abs(candidate.Length - word.Length) > limit)
                    continue;
                if (string.Equals(candidate, word, StringComparison.OrdinalIgnoreCase))
                    continue;   // not a suggestion: the word is already accepted

                var distance = EditDistance(word, candidate, limit);
                if (distance >= 0)
                    hits.Add((candidate, distance));
            }
        }

        return hits
            .OrderBy(h => h.Distance)
            .ThenBy(h => h.Word, StringComparer.OrdinalIgnoreCase)
            .Select(h => h.Word)
            .ToList();
    }

    /// <summary>
    /// Case-insensitive edit distance counting a swap of two neighbouring letters as one edit, which
    /// is what "Pacjeka" for "Pacejka" is — and what plain insert/delete/substitute counts as two.
    /// Returns -1 once the distance is past <paramref name="limit"/>, so a long word list is walked
    /// without scoring candidates that cannot qualify.
    /// </summary>
    private static int EditDistance(string a, string b, int limit)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        var beforePrevious = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var best = current[0];

            for (var j = 1; j <= b.Length; j++)
            {
                var same = char.ToUpperInvariant(a[i - 1]) == char.ToUpperInvariant(b[j - 1]);
                var cost = same ? 0 : 1;

                var value = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);

                if (i > 1 && j > 1
                    && char.ToUpperInvariant(a[i - 1]) == char.ToUpperInvariant(b[j - 2])
                    && char.ToUpperInvariant(a[i - 2]) == char.ToUpperInvariant(b[j - 1]))
                {
                    value = Math.Min(value, beforePrevious[j - 2] + 1);
                }

                current[j] = value;
                best = Math.Min(best, value);
            }

            if (best > limit)
                return -1;   // every path through this row is already too far

            (beforePrevious, previous, current) = (previous, current, beforePrevious);
        }

        var distance = previous[b.Length];
        return distance <= limit ? distance : -1;
    }

    /// <summary>
    /// Adds a word to the in-memory custom word set. Thread-safe.
    /// </summary>
    public void AddCustomWord(string word)
    {
        if (string.IsNullOrWhiteSpace(word))
            return;

        lock (_customWordsLock)
        {
            // Copy, add, swap. Readers see the old set or the new one, never one being mutated.
            _customWords = new HashSet<string>(_customWords, _customWords.Comparer) { word.Trim() };

            // The cached answers were computed against the old list, and this word is in at least one
            // of them as "unknown". Emptied rather than patched: accepting a word is rare, and a
            // targeted removal would have to know about the possessive form too.
            _known = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Returns a snapshot of the current custom words.
    /// </summary>
    public IReadOnlyCollection<string> CustomWords => _customWords.ToList().AsReadOnly();
}
