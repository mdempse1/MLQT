using System.Reflection;
using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services;
using ModelicaParser.Helpers;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;
using ModelicaGraph;

namespace MLQT.McpServer.Tools;

/// <summary>
/// Session and library management tools: create a new library, load repositories and libraries into the
/// in-memory graph, enumerate what is loaded, reload from disk, and unload. Almost every other tool
/// requires a library to be loaded first, so these are the entry point.
/// </summary>
[Obfuscation]
[McpServerToolType]
public sealed class SessionTools
{
    private static readonly Regex IdentifierRegex = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly ILibraryDataService _libraries;
    private readonly IRepositoryService _repositories;
    private readonly IExternalResourceService _resources;
    private readonly SessionState _session;
    private readonly ICodeReviewService? _codeReview;

    public SessionTools(
        ILibraryDataService libraries, IRepositoryService repositories,
        IExternalResourceService resources, SessionState session, ICodeReviewService? codeReview = null)
    {
        _libraries = libraries;
        _repositories = repositories;
        _resources = resources;
        _session = session;
        _codeReview = codeReview;
    }

    internal async Task<LoadRepositoryResult> LoadRepository(
        string path,
        string? name = null,
        bool loadLibraries = true,
        bool detailed = false)
    {
        // The same working copy again - loaded after a discoverOnly look at it, say - is the repository
        // already registered, not a second one: with two, everything that defaults to "the one repository
        // loaded" no longer knows which, and a reset reported each library twice.
        if (_repositories.Repositories.FirstOrDefault(r => SameFolder(r.LocalPath, path)) is { } known)
        {
            var again = (await _repositories.DiscoverLibrariesAsync(known.Id))
                .Select(d => new DiscoveredLibrarySummary(d.LibraryName, d.RelativePath, d.FullPath))
                .ToList();
            return await Answer(known, again, [], path, loadLibraries, detailed);
        }

        // Asked before the add, which writes the defaults into a new settings file. mlqt_load adds the
        // repository on its first look at it, and carries that look's warnings into its answer.
        var hadSettings = File.Exists(Path.Combine(path, ".mlqt", "settings.json"));
        var result = await _repositories.AddRepositoryAsync(
            path, checkoutPath: null, name: name, startMonitoring: false);

        if (!result.Success || result.Repository is null)
        {
            return new LoadRepositoryResult(
                false, null, null, null,
                result.ErrorMessage ?? "Failed to add repository.",
                [], [], result.Warnings);
        }

        var discovered = result.DiscoveredLibraries
            .Select(d => new DiscoveredLibrarySummary(d.LibraryName, d.RelativePath, d.FullPath))
            .ToList();
        var warnings = result.Warnings.ToList();
        if (!hadSettings && !result.Repository.IsReferenceOnly)
            warnings.Add(RepositorySettings.DefaultsInUse(result.Repository.LocalPath));
        return await Answer(result.Repository, discovered, warnings, path, loadLibraries, detailed);
    }

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private async Task<LoadRepositoryResult> Answer(Repository repo, List<DiscoveredLibrarySummary> discovered,
        IEnumerable<string> addWarnings, string path, bool loadLibraries, bool detailed)
    {
        var warnings = addWarnings.ToList();
        if (discovered.Count == 0)
        {
            warnings.Add(
                $"No Modelica libraries (directories containing package.mo) were found under '{path}'. " +
                "If the library lives in a subfolder, pass that subfolder to mlqt_load.");
        }

        var loaded = new List<LibrarySummary>();
        if (loadLibraries)
        {
            await _repositories.LoadLibrariesAsync(repo.Id);
            loaded = _libraries.Libraries
                .Where(l => l.RepositoryId == repo.Id)
                .Select(l => ToSummary(l, detailed))
                .ToList();
        }

        // Once everything discovered is loaded, the discovered list repeats the loaded one (B503: one such
        // answer was 31k characters).
        var allLoaded = loadLibraries && discovered.All(d => loaded.Any(l => l.Name == d.LibraryName));
        return new LoadRepositoryResult(
            true, repo.Id, repo.Name, WireNames.Of(repo.VcsType), null,
            detailed || !allLoaded ? discovered : [], loaded, warnings,
            RepositorySettings.FormatsWrites(repo.StyleSettings));
    }

    [McpServerTool(Name = "mlqt_create_library", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a brand-new, empty top-level Modelica library on disk — the first step of a new " +
                "project. Writes a directory named after the library, containing a package.mo (a top-level " +
                "'package Name ... end Name;') and an empty package.order, then loads it so you can add " +
                "classes with mlqt_write_class. The directory is the library's repository: its " +
                ".mlqt/settings.json style settings apply from the start, whether or not that repository is " +
                "loaded, and a directory with none gets one holding the default settings (change them with " +
                "mlqt_style_settings). Only the new library is loaded, not the repository's others. " +
                "Provide the library name (a Modelica identifier) and the " +
                "directory to create it in (the library folder is created inside it, and missing parent " +
                "folders are created). Optionally a description and a version. Fails if the target folder " +
                "already exists, if a library of that name is already loaded (unload it first with " +
                "mlqt_session if the name really is needed), if the directory is itself a library, or if it " +
                "lies inside a repository higher up (create the library in that repository's folder). " +
                "Set preview=true to see the package.mo and the settings it would take without writing anything.")]
    public async Task<object> CreateLibrary(
        [Description("The library (top-level package) name — a valid Modelica identifier, e.g. 'MyLibrary'.")]
        string name,
        [Description("Absolute path to the folder to create the library in; a subfolder named after the " +
                     "library is created inside it (parent folders are created if missing).")]
        string directory,
        [Description("Optional one-line description for the library.")] string? description = null,
        [Description("Optional version string for the package's version annotation, e.g. '1.0.0'.")]
        string? version = null,
        [Description("Load the new library into the session after creating it (default true).")]
        bool loadIntoSession = true,
        [Description("Return the package.mo that would be written without creating anything. Default false.")]
        bool preview = false)
    {
        if (string.IsNullOrWhiteSpace(name) || !IdentifierRegex.IsMatch(name))
            return new ToolError($"name '{name}' is not a valid Modelica identifier (letters/digits/_, not starting with a digit).");
        if (string.IsNullOrWhiteSpace(directory))
            return new ToolError("directory is required (an absolute path to create the library folder in).");

        // A second top-level package of a loaded name would replace the loaded one in the graph, and a
        // simulator refuses to load it beside the first, so the name has to be freed explicitly.
        if (_libraries.Libraries.FirstOrDefault(l => l.Name == name || l.TopLevelModelIds.Contains(name)) is { } loaded)
            return new ToolError(
                $"A library named '{name}' is already loaded (library '{loaded.Name}', from '{loaded.SourcePath}'). " +
                "Choose a different name, or, if this name really is needed, first unload the loaded one with " +
                $"mlqt_session(action='unload', library='{loaded.Name}').");

        var libraryDir = Path.Combine(directory, name);
        if (Directory.Exists(libraryDir))
            return new ToolError($"A folder already exists at '{libraryDir}'. Choose a different name or location.");

        var (home, homeError) = RepositoryFor(directory);
        if (homeError is not null)
            return homeError;

        var desc = string.IsNullOrEmpty(description) ? string.Empty : $" \"{description.Replace("\"", "\\\"")}\"";
        var annotation = string.IsNullOrEmpty(version) ? string.Empty : $"  annotation (version=\"{version}\");\n";
        var packageContent = $"within;\npackage {name}{desc}\n{annotation}end {name};\n";

        var settingsPath = Path.Combine(home!.Root, ".mlqt", "settings.json");
        var settingsCreated = !File.Exists(settingsPath);
        if (preview)
        {
            var formats = RepositorySettings.FormatsWrites(home.Registered?.StyleSettings ?? ReadSettings(settingsPath));
            return new CreateLibraryResult(name, libraryDir, null, Loaded: false, PreviewOnly: true, packageContent,
                home.Root, home.Registered?.Id, settingsPath, settingsCreated, formats,
                SettingsNote(home, settingsCreated, formats));
        }

        try
        {
            Directory.CreateDirectory(libraryDir);
            // A folder that was no repository becomes one now, with the default settings written out, so
            // the library is checked and formatted by settings from its first class - and mlqt_style_settings
            // can change them - rather than being a library in no repository until a reset and a reload.
            if (settingsCreated)
                RepositoryService.WriteDefaultSettingsFile(home.Root);
        }
        catch (Exception ex)
        {
            return new ToolError($"Could not create the library folder '{libraryDir}': {ex.Message}.");
        }

        await ModelicaFileEncoding.WriteAllTextAsync(Path.Combine(libraryDir, "package.mo"), packageContent);
        await ModelicaFileEncoding.WriteAllTextAsync(Path.Combine(libraryDir, "package.order"), string.Empty);

        if (!loadIntoSession)
        {
            var formats = RepositorySettings.FormatsWrites(home.Registered?.StyleSettings ?? ReadSettings(settingsPath));
            return new CreateLibraryResult(name, libraryDir, null, Loaded: false, PreviewOnly: false, null,
                home.Root, home.Registered?.Id, settingsPath, settingsCreated, formats,
                SettingsNote(home, settingsCreated, formats));
        }

        // Loaded as the repository's, and only this library of it: the others in the folder are left as
        // they were, loaded or not.
        var repository = home.Registered;
        if (repository is not null)
        {
            repository.DiscoveredLibraries[name] = name;
        }
        else
        {
            var added = await _repositories.AddRepositoryAsync(home.Root, checkoutPath: null, name: null, startMonitoring: false);
            if (!added.Success || added.Repository is null)
                return new ToolError($"The library was written to '{libraryDir}', but '{home.Root}' could not be loaded " +
                                     $"as a repository: {added.ErrorMessage ?? "no reason was given"}. Load it with mlqt_load.");
            repository = added.Repository;
        }

        await _repositories.LoadLibrariesAsync(repository.Id, [name]);
        var library = _libraries.Libraries.FirstOrDefault(l =>
            l.RepositoryId == repository.Id && l.RelativePathInRepository == name);
        if (library is null)
            return new ToolError($"The library was written to '{libraryDir}', but could not be loaded from it. " +
                                 $"Load '{home.Root}' with mlqt_load.");

        var formatsWrites = RepositorySettings.FormatsWrites(repository.StyleSettings);
        return new CreateLibraryResult(name, libraryDir, library.Id, Loaded: true, PreviewOnly: false, null,
            home.Root, repository.Id, settingsPath, settingsCreated, formatsWrites,
            SettingsNote(home, settingsCreated, formatsWrites));
    }

    /// <summary>
    /// The repository a library created in <paramref name="directory"/> belongs to: always that folder,
    /// since a repository's libraries are the folders directly inside it. Refused where that cannot
    /// be - the folder is a library or lies inside one, or lies inside a repository higher up, whose settings a
    /// library this deep would not get, there or when the repository is next loaded.
    /// </summary>
    private (RepositoryHome? Home, ToolError? Error) RepositoryFor(string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (File.Exists(Path.Combine(root, "package.mo")) || File.Exists(Path.Combine(root, "package.moe")))
            return (null, new ToolError(
                $"'{directory}' is itself a library folder (it holds a package.mo). A new top-level library goes " +
                "beside another library, not inside it: pass the folder that holds it as directory."));

        // Deeper inside one too: a library's subfolders are its packages.
        for (var parent = Path.GetDirectoryName(root); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (File.Exists(Path.Combine(parent, "package.mo")) || File.Exists(Path.Combine(parent, "package.moe")))
                return (null, new ToolError(
                    $"'{directory}' is inside the library folder '{parent}' (it holds a package.mo), whose subfolders " +
                    "are its packages. A new top-level library goes beside another library, not inside it: pass the " +
                    "folder that holds that library as directory."));
        }

        for (var parent = Path.GetDirectoryName(root); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (Directory.Exists(Path.Combine(parent, ".mlqt")))
                return (null, new ToolError(
                    $"'{directory}' is inside the repository at '{parent}' (it has a .mlqt folder). A repository's " +
                    "libraries are the folders directly inside it, so a library created deeper would not be part " +
                    $"of it and would not get its style settings. Create the library in '{parent}' itself."));
        }

        return (new RepositoryHome(root, _repositories.Repositories.FirstOrDefault(r => SameFolder(r.LocalPath, root))), null);
    }

    /// <summary>The folder a new library is created in, and the repository registered there, if one is.</summary>
    private sealed record RepositoryHome(string Root, Repository? Registered);

    /// <summary>The settings in a <c>.mlqt/settings.json</c>; the defaults where there is none, or it cannot be read.</summary>
    private static StyleCheckingSettings ReadSettings(string settingsPath)
    {
        try
        {
            return File.Exists(settingsPath)
                ? StyleCheckingSettings.FromJson(File.ReadAllText(settingsPath)) ?? new StyleCheckingSettings()
                : new StyleCheckingSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return new StyleCheckingSettings();
        }
    }

    private static string SettingsNote(RepositoryHome home, bool created, bool formatsWrites)
    {
        if (created)
            return RepositorySettings.DefaultsInUse(home.Root);
        var where = $"The library is part of the repository at '{home.Root}' and uses its .mlqt/settings.json.";
        var formatting = formatsWrites
            ? " Classes written into it, and edits to them, are formatted with those rules."
            : " mlqt_write_class formats each class it writes with those rules, but they have ApplyFormattingRules " +
              "off, so mlqt_edit_class writes its changes as composed: turn it on, or change any other setting, " +
              "with mlqt_style_settings.";
        return where + formatting;
    }

    internal IReadOnlyList<LibrarySummary> ListLibraries(
        bool detailed = false)
        => _libraries.Libraries.Select(l => ToSummary(l, detailed)).ToList();

    internal IReadOnlyList<RepositorySummary> ListRepositories()
        => _repositories.Repositories.Select(r => new RepositorySummary(
            r.Id, r.Name, WireNames.Of(r.VcsType), r.LocalPath, r.VcsRootPath,
            r.CurrentBranch, r.CurrentRevision, r.IsLoaded, r.LibraryIds.Count,
            RepositorySettings.FormatsWrites(r.StyleSettings))).ToList();

    internal object UnloadLibrary(
        string? library = null,
        bool all = false)
    {
        if (all)
            return Reset();
        if (string.IsNullOrWhiteSpace(library))
            return new ToolError("Name the library to unload, or pass all=true to unload everything.");

        var (match, error) = EntityResolver.ResolveLibrary(_libraries, library);
        if (error is not null)
            return error;

        _libraries.RemoveLibrary(match!.Id);
        // Kept by path, so it would otherwise outlive the library: the same folder loaded later by
        // another route would come back with this one's origin.
        _session.ForgetOrigin(match);
        return new UnloadLibraryResult(true, match.Id, match.Name);
    }

    /// <summary>
    /// Back to an empty session: every repository and library unloaded, the findings and the session's
    /// analysis forgotten. A library the host supplied from memory is kept - only the host can supply it
    /// again - and named. The way to start new work on a server an earlier conversation, or another
    /// task, has used (B505).
    /// </summary>
    internal SessionResetResult Reset()
    {
        var kept = _libraries.Libraries.Where(IsSupplied).Select(l => l.Name).ToList();
        var repositories = _repositories.Repositories.Count;
        var unloaded = _libraries.Libraries.Where(l => !IsSupplied(l)).Select(l => l.Name).ToList();
        _repositories.ClearAllRepositories();
        foreach (var library in _libraries.Libraries.Where(l => !IsSupplied(l)).ToList())
            _libraries.RemoveLibrary(library.Id);
        _codeReview?.ClearLogMessages();
        _session.Reset();
        return new SessionResetResult(unloaded, kept, repositories);
    }

    /// <summary>
    /// Re-reads <paramref name="target"/>, or everything, from disk, and says which loaded libraries
    /// another copy took the place of. A reload can replace one as a load can - a working copy that gained
    /// readable source for a supplied library retires the supplied copy as it registers - and the session
    /// compared before and after is what says so, whichever branch did it.
    /// </summary>
    /// <param name="cancellationToken">Stops a reload of everything between repositories and libraries,
    /// never inside one, and throws; what was reloaded by then has its settings re-read and the analysis
    /// is reset, as a finished reload's are. A reload of one target runs to its end.</param>
    internal async Task<object> Reload(
        string? target = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var before = _libraries.Libraries.ToList();
        var answer = await ReloadInScope(target, cancellationToken);
        if (answer is not ReloadResult result)
            return answer;
        var replaced = DependencyLoader.ReplacedBetween(before, _libraries.Libraries.ToList());
        return replaced.Count == 0 ? result : result with { Replaced = replaced };
    }

    private async Task<object> ReloadInScope(string? target, CancellationToken cancellationToken)
    {
        // Single file.
        if (!string.IsNullOrWhiteSpace(target) &&
            target.EndsWith(".mo", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
        {
            var affected = await _libraries.ReloadFileAsync(target);
            await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);
            return new ReloadResult("file", new[] { Path.GetFileName(target) }, affected.Count, null);
        }

        if (!string.IsNullOrWhiteSpace(target))
        {
            var (repo, _) = EntityResolver.ResolveRepository(_repositories, target);
            if (repo is not null)
            {
                await ReloadRepositoryAsync(repo.Id);
                var settings = ReloadSettings([repo.Id]);
                ResetAnalysis();
                var libs = _libraries.Libraries.Where(l => l.RepositoryId == repo.Id).Select(l => l.Name).ToList();
                return new ReloadResult("repository", libs, 0, AnalysisResetNote + settings);
            }

            var (lib, _) = EntityResolver.ResolveLibrary(_libraries, target);
            if (lib is not null)
            {
                if (IsSupplied(lib))
                    return new ToolError(
                        $"'{lib.Name}' was supplied from memory by the host, so there is nothing on disk to re-read; " +
                        "it is still loaded, unchanged. Only the host that supplied it can replace it.");

                await ReloadLibraryAsync(lib);
                var settings = lib.RepositoryId is { } ownRepo ? ReloadSettings([ownRepo]) : string.Empty;
                ResetAnalysis();
                return new ReloadResult("library", new[] { lib.Name }, 0, AnalysisResetNote + settings);
            }

            return new ToolError(
                $"'{target}' is not a loaded .mo file, library or repository. Pass a .mo file path, a library " +
                "or repository name/id, or omit the argument to reload everything.");
        }

        // Reload everything: repositories first, then directly-loaded libraries. A supplied library is
        // left as it is - see IsSupplied - and named in the result rather than passed over in silence.
        var reloaded = new List<string>();
        var notReloaded = new List<string>();
        var repositoryIds = _repositories.Repositories.Select(r => r.Id).ToList();
        var repositoriesReloaded = new List<string>();
        try
        {
            foreach (var repoId in repositoryIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ReloadRepositoryAsync(repoId);
                repositoriesReloaded.Add(repoId);
                reloaded.AddRange(_libraries.Libraries.Where(l => l.RepositoryId == repoId).Select(l => l.Name));
            }
            foreach (var lib in _libraries.Libraries.Where(l => l.RepositoryId is null).ToList())
            {
                if (IsSupplied(lib))
                {
                    notReloaded.Add(lib.Name);
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                reloaded.Add(lib.Name);
                await ReloadLibraryAsync(lib);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped part way: what was reloaded is in the state a finished reload leaves it in.
            ReloadSettings(repositoriesReloaded);
            ResetAnalysis();
            throw;
        }
        var settingsNote = ReloadSettings(repositoryIds);
        ResetAnalysis();
        var note = notReloaded.Count == 0
            ? AnalysisResetNote
            : AnalysisResetNote + " Not reloaded, because the host supplied them from memory and there is nothing on " +
              $"disk to re-read: {string.Join(", ", notReloaded)}. They are still loaded, unchanged.";
        return new ReloadResult("all", reloaded.Distinct().ToList(), 0, note + settingsNote, notReloaded);
    }

    /// <summary>
    /// Reads each repository's <c>.mlqt/settings.json</c> again (<see cref="IRepositoryService.ReloadRepositorySettings"/>)
    /// and says, for the answer, whose settings changed and whose file could not be read. A reload
    /// re-read every library and none of the settings, so a change made outside the server - the desktop
    /// app, a hand edit, a pull - went on being ignored by every check and format until a reset.
    /// </summary>
    private string ReloadSettings(IEnumerable<string> repositoryIds)
    {
        var changed = new List<string>();
        var unreadable = new List<string>();
        foreach (var id in repositoryIds)
        {
            var name = _repositories.GetRepository(id)?.Name ?? id;
            switch (_repositories.ReloadRepositorySettings(id))
            {
                case SettingsReloadOutcome.Changed:
                    changed.Add(name);
                    break;
                case SettingsReloadOutcome.Unreadable:
                    unreadable.Add(name);
                    break;
            }
        }

        var note = string.Empty;
        if (changed.Count > 0)
            note += $" Style settings re-read from .mlqt/settings.json, which had changed: {string.Join(", ", changed)}.";
        if (unreadable.Count > 0)
            note += $" Could not read .mlqt/settings.json, so the settings in use were kept: {string.Join(", ", unreadable)}.";
        return note;
    }

    /// <summary>
    /// A library the host supplied from memory (<see cref="ILibraryDataService.AddLibraryFromSourceAsync"/>).
    /// Its <see cref="LoadedLibrary.SourcePath"/> is an <c>mlqt-readonly://</c> root, which names no files
    /// on disk: reloaded from it, the library was unloaded first and the load from the path then threw,
    /// so the session lost it. Only the host holding its text can supply it again.
    /// </summary>
    private static bool IsSupplied(LoadedLibrary library) =>
        library.ReadOnlySource == ReadOnlySourceKind.Supplied;

    /// <summary>
    /// Reloads the libraries this session has loaded from <paramref name="repositoryId"/>, and only those.
    /// <see cref="IRepositoryService.RefreshRepositoryAsync"/> loads every library it finds in the
    /// repository's folder, as the desktop app wants; but mlqt_create_library registers a folder that may
    /// hold other libraries and loads only the new one, and a reload then loaded all its neighbours too.
    /// The refresh is used whenever every library found there is loaded, so files added or removed are
    /// still re-discovered.
    /// </summary>
    private async Task ReloadRepositoryAsync(string repositoryId)
    {
        if (_repositories.GetRepository(repositoryId) is not { } repository)
            return;
        var loaded = _libraries.Libraries.Where(l => l.RepositoryId == repositoryId).ToList();
        var paths = loaded.Select(l => l.RelativePathInRepository).OfType<string>().ToList();
        if (loaded.Count == 0 || paths.Count != loaded.Count
            || repository.DiscoveredLibraries.Keys.All(p => paths.Contains(p, StringComparer.Ordinal)))
        {
            await _repositories.RefreshRepositoryAsync(repositoryId);
            return;
        }

        foreach (var library in loaded)
            _libraries.RemoveLibrary(library.Id);
        await _repositories.LoadLibrariesAsync(repositoryId, paths);
    }

    private async Task ReloadLibraryAsync(LoadedLibrary library)
    {
        // Repository-backed libraries are refreshed through the repository (re-discovers add/removed files).
        if (library.RepositoryId is { } repoId && _repositories.GetRepository(repoId) is not null)
        {
            await ReloadRepositoryAsync(repoId);
            return;
        }

        // Directly-loaded library: rebuild it from its source path (handles added/removed/edited
        // files). The path is reloaded the same way it was loaded, because that decision is made
        // from the path rather than remembered here.
        var path = library.SourcePath;
        var referenceOnly = library.IsReferenceOnly;
        _libraries.RemoveLibrary(library.Id);
        var reloaded = await _libraries.AddLibraryFromPathAsync(path);
        // A host's mark, which nothing reads back from the path: lost, a vendor's library became the
        // user's on reload - checked, formatted and editable.
        reloaded.IsReferenceOnly = referenceOnly;
    }

    private void ResetAnalysis()
    {
        _session.DependenciesAnalyzed = false;
        _session.ResourcesAnalyzed = false;
    }

    private const string AnalysisResetNote =
        "The dependency and external-resource analysis was reset by the reload; the next call that needs it " +
        "(mlqt_dependencies, mlqt_check's resources, mlqt_get_class's resources view, a rename, move or " +
        "delete) runs it again first.";

    private LibrarySummary ToSummary(LoadedLibrary l) => ToSummary(l, detailed: true);

    // Concise lists only the dependencies not loaded: those are the ones an agent has to act on.
    private LibrarySummary ToSummary(LoadedLibrary l, bool detailed) => new(
        l.Id, l.Name, WireNames.Of(l.SourceType), l.SourcePath,
        l.ModelIds.Count, l.TopLevelModelIds.Count, l.RepositoryId, l.Revision,
        detailed ? DeclaredDependencies(l) : DeclaredDependencies(l).Where(d => _libraries.Libraries.All(x => x.Name != d.Name)).ToList(),
        l.Version, l.ReadOnlySource is { } readOnlySource ? WireNames.Of(readOnlySource) : null,
        _session.LoadedAt(l).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        _session.OriginOf(l));

    // The library's declared dependencies (its top-level package's `uses(...)` annotation), so the caller
    // knows what else to load — most importantly the Modelica Standard Library, at the right version.
    private IReadOnlyList<LibraryDependency> DeclaredDependencies(LoadedLibrary l)
    {
        var deps = new List<LibraryDependency>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var topId in l.TopLevelModelIds)
        {
            if (_libraries.GetModelById(topId)?.Uses is not { } uses)
                continue;
            foreach (var (name, version) in uses)
                if (seen.Add(name))
                    deps.Add(new LibraryDependency(name, string.IsNullOrEmpty(version) ? null : version));
        }
        return deps;
    }
}
