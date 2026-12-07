using ModelicaGraph;
using MLQT.McpServer.Services;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// The settings a loaded class or library is governed by: its repository's
/// <c>.mlqt/settings.json</c>, or null when it came from no repository (a library loaded with
/// <c>mlqt_load</c>).
///
/// <para>One answer for every tool. The checker's copy lived in <c>StyleTools</c>, and the format
/// tools, which never asked at all, rewrote a class the repository's name list excluded from
/// formatting (B313) — the sibling shape this repository keeps meeting.</para>
/// </summary>
public static class RepositorySettings
{
    public static StyleCheckingSettings? ForClass(
        ILibraryDataService libraries, IRepositoryService repositories, string classId)
        => libraries.GetOwningLibrary(classId) is { } library ? ForLibrary(repositories, library) : null;

    public static StyleCheckingSettings? ForLibrary(IRepositoryService repositories, LoadedLibrary library)
        => library.RepositoryId is { } id ? repositories.GetRepository(id)?.StyleSettings : null;

    /// <summary>
    /// Whether a class written under <paramref name="settings"/> is formatted as it is written: only
    /// when they apply the formatting rules. A library from no repository has none, and
    /// <c>ApplyFormattingRules</c> is off unless a repository turns it on, so mostly a write is
    /// <em>not</em> formatted - which nothing said, and an agent that read "edits format themselves"
    /// took ordering findings on every class it wrote for something MLQT would fix.
    /// </summary>
    /// <remarks>The one answer: <see cref="EditFormatting"/> formats by it, and what mlqt_load,
    /// mlqt_session and mlqt_check tell an agent is read from it.</remarks>
    internal static bool FormatsWrites(StyleCheckingSettings? settings) => settings is { ApplyFormattingRules: true };

    /// <summary>
    /// What an agent must be told when a repository's settings are the defaults because it had no
    /// <c>.mlqt/settings.json</c>: that they turn nothing on. "The default settings" read as a sensible
    /// standard set, and an agent took a check that reported nothing for a clean library.
    /// </summary>
    /// <remarks>The one wording, for mlqt_load and mlqt_create_library alike.</remarks>
    internal static string DefaultsInUse(string repositoryRoot) =>
        $"'{repositoryRoot}' had no .mlqt/settings.json, so it uses the default style settings, now written " +
        "there. The defaults turn no style rule on and leave ApplyFormattingRules off: mlqt_check's style " +
        "check reports nothing but parse errors, mlqt_write_class lays each line out but reorders nothing, " +
        "and mlqt_edit_class writes its changes as composed. Turn on the rules you want, and " +
        "ApplyFormattingRules, with mlqt_style_settings.";

    /// <summary>
    /// What mlqt_check says when the settings it checked with turn no style rule on: that it looked for
    /// parse errors only, so an empty answer is not a clean bill. Without it, "findingCount": 0 under the
    /// defaults read exactly as a library that passed every rule.
    /// </summary>
    /// <param name="checkedWith">Where the settings came from, as a phrase: "the settings passed", the
    /// repository's file, or no repository.</param>
    /// <param name="inRepository">Whether mlqt_style_settings can change them: only a repository has settings
    /// to change.</param>
    /// <param name="what">What looked for parse errors only: the whole check, or the part of it named.</param>
    internal static string NoRuleEnabled(string checkedWith, bool inRepository, string what = "this check") =>
        $"No style rule is turned on in {checkedWith}, so {what} looked for parse errors only: no findings " +
        "does not mean the code meets any style rule. " +
        (inRepository
            ? "Turn on the rules you want with mlqt_style_settings, or pass settings for one call."
            : "Pass settings for this call, or create or load the library in a repository (a folder with a " +
              ".mlqt/settings.json) and turn rules on there with mlqt_style_settings.");

    /// <summary>Whether <paramref name="settings"/> turn on any of the four layout options mlqt_format and the
    /// write path reorder by.</summary>
    internal static bool HasLayout(StyleCheckingSettings settings) =>
        settings.ToFormattingOptions() is { } layout
        && (layout.OneOfEachSection || layout.ImportsFirst || layout.ComponentsBeforeClasses || layout.DeclarationOrder);

    /// <summary>
    /// What mlqt_write_class says about the repositories it wrote into, which it formats whatever
    /// ApplyFormattingRules says where a class has a file of its own: those with no layout option on
    /// (nothing was reordered), those with ApplyFormattingRules off (mlqt_edit_class and a move will
    /// write as composed), libraries in no repository, and the classes written as composed because they
    /// share their file. Null when there is nothing to say.
    /// </summary>
    /// <param name="targets">Each library written into, with its repository; null for none.</param>
    /// <param name="sharedFile">The classes written into a file other classes share where writes are not
    /// formatted: formatting renders the whole file, so they were left as composed.</param>
    /// <param name="session">When given, what the settings mean for a write is said once a session for
    /// each repository or library, and again only after it stopped being so: it is the same on every write,
    /// and an agent called it noise after the first. What happened to the classes in a shared file is said
    /// every time, since it is about this write.</param>
    internal static string? AfterWrite(
        IEnumerable<(LoadedLibrary Library, Repository? Repository)> targets, IReadOnlyCollection<string>? sharedFile = null,
        SessionState? session = null)
    {
        var distinct = targets.DistinctBy(t => t.Library.Id).ToList();
        var inRepositories = distinct.Where(t => t.Repository?.StyleSettings is not null)
            .Select(t => t.Repository!).DistinctBy(r => r.Id).ToList();
        var noLayout = inRepositories.Where(r => Standing(!HasLayout(r.StyleSettings!), $"noLayout:{r.Id}")).ToList();
        var noFormatting = inRepositories.Where(r => Standing(!FormatsWrites(r.StyleSettings), $"noFormatting:{r.Id}")).ToList();
        var noRepository = distinct.Where(t => Standing(t.Repository?.StyleSettings is null, $"noRepository:{t.Library.Id}"))
            .Select(t => t.Library).ToList();

        // Whether a standing note is to be said: when it is so, and not already told; forgotten when not
        // so, so that if it becomes so again it is said again.
        bool Standing(bool isSo, string key)
        {
            if (session is null)
                return isSo;
            if (isSo)
                return session.FirstTelling(key);
            session.Untell(key);
            return false;
        }

        static string Named(IEnumerable<Repository> repositories) =>
            string.Join(", ", repositories.Select(r => $"repository '{r.Name}'"));

        var notes = new List<string>();
        if (noLayout.Count > 0)
            notes.Add("No layout option (oneOfEachSection, importStatementsFirst, componentsBeforeClasses, declarationOrder) " +
                      $"is on in the settings of {Named(noLayout)}, so what was written was laid out line by line - " +
                      "indentation, spacing, line breaks - and nothing in it was reordered.");
        if (noFormatting.Count > 0)
            notes.Add($"ApplyFormattingRules is off in the settings of {Named(noFormatting)}: mlqt_write_class formats " +
                      "a class in a file of its own regardless, but mlqt_edit_class and a move with mlqt_refactor_class " +
                      "write their changes as composed, so call mlqt_format after them.");
        if (sharedFile is { Count: > 0 })
            notes.Add($"{string.Join(", ", sharedFile.Select(id => $"'{id}'"))} {(sharedFile.Count == 1 ? "was" : "were")} " +
                      "written into a file other classes share, in a library whose writes are not formatted, so " +
                      $"{(sharedFile.Count == 1 ? "it was" : "they were")} written as composed: formatting lays out the " +
                      "whole file, and would have rewritten every other class in it. mlqt_format formats that whole file.");
        if (notes.Count > 0)
            notes.Add("Turn on the options you want, and ApplyFormattingRules, with mlqt_style_settings.");
        if (noRepository.Count > 0)
            notes.Add($"{string.Join(", ", noRepository.Select(l => $"'{l.Name}'"))} is in no repository, so it has no " +
                      "settings: what was written was laid out line by line with nothing reordered, and mlqt_edit_class " +
                      "writes as composed. A library created with mlqt_create_library, or loaded from a folder holding " +
                      ".mlqt/settings.json, has settings mlqt_style_settings can change.");
        return notes.Count == 0 ? null : string.Join(" ", notes);
    }

    /// <summary>Why a class's writes are not formatted, as a phrase, or null when they are.</summary>
    internal static string? WhyWritesAreNotFormatted(StyleCheckingSettings? settings) =>
        settings is null ? "it is in no repository, so it has no formatting rules"
        : !FormatsWrites(settings) ? "its repository's settings have ApplyFormattingRules off"
        : null;
}
