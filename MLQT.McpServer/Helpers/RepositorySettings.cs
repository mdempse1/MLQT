using ModelicaGraph;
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
        "there. The defaults turn no style rule on and leave ApplyFormattingRules off: mlqt_check reports " +
        "nothing but parse errors, and classes are written as composed. Turn on the rules you want, and " +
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

    /// <summary>Why a class's writes are not formatted, as a phrase, or null when they are.</summary>
    internal static string? WhyWritesAreNotFormatted(StyleCheckingSettings? settings) =>
        settings is null ? "it is in no repository, so it has no formatting rules"
        : !FormatsWrites(settings) ? "its repository's settings have ApplyFormattingRules off"
        : null;
}
