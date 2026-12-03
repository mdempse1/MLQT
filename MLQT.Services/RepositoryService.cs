using MLQT.Services.Interfaces;
using MLQT.Services.DataTypes;
using MLQT.Services.Helpers;
using MLQT.Services.Checking;
using System.Text.Json;
using ModelicaGraph;
using ModelicaParser.Helpers;
using RevisionControl;
using RevisionControl.Interfaces;
using static MLQT.Services.LoggingService;

namespace MLQT.Services;

/// <summary>
/// Service implementation for managing repositories containing Modelica libraries.
/// </summary>
public class RepositoryService : IRepositoryService
{
    private readonly ILibraryDataService _libraryDataService;
    private readonly ISettingsService _settingsService;
    private readonly IFileMonitoringService _fileMonitoringService;
    private readonly GitRevisionControlSystem _git;
    private readonly SvnRevisionControlSystem _svn;
    private readonly List<Repository> _repositories = new();
    private readonly List<ProjectProfile> _projects = new();
    private readonly List<string> _loadWarnings = new();
    private string? _activeProjectId;
    private readonly object _lock = new();

    // The repositories whose libraries are being loaded, or are about to be - marked for all of them
    // before a project load starts its parallel loads, so each one ranks a copy of a library against
    // every copy that will be in the graph and not only those that happen to be there already. Under
    // _lock. See ReadableLibrariesInProject.
    private readonly HashSet<string> _libraryLoadsPending = new(StringComparer.Ordinal);

    // One readable load of a library name at a time - see LoadLibrariesCoreAsync.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _readableLoadGates =
        new(StringComparer.Ordinal);

    // One save at a time, each taking its contents once it is its turn, so the save that lands last
    // is always the newest (B447). See SaveRepositorySettingsAsync. Every write of the settings key
    // takes it - CreateAndSelectProjectAsync and the legacy migration in LoadRepositorySettingsAsync
    // as well (B452) - and nothing holding it may call anything that saves. Both of those run
    // MigrateLegacyRepositories on what they read before writing it back (B460).
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    // Whether memory owns the settings key: set by the first LoadRepositorySettingsAsync, or by a
    // save that found nothing saved. Until then a save leaves the key alone (B455).
    private volatile bool _settingsOwned;
    private readonly Dictionary<string, (List<VcsWorkingCopyFile> Changes, long Ticks)> _workingCopyCache = new();
    private readonly object _workingCopyCacheLock = new();
    private const long WorkingCopyCacheLifetimeMs = 300000; // 5 minutes — event-based invalidation handles real changes

    // The query each repository has in flight, and the invalidation it started under. See
    // GetWorkingCopyChanges (B293).
    private readonly Dictionary<string, (Task<List<VcsWorkingCopyFile>> Query, long Generation)> _workingCopyQueries = new();
    private readonly Dictionary<string, long> _workingCopyGenerations = new();

    // What each repository's last reload changed, until the VCS pipeline takes it (B499). Guarded by _lock.
    private readonly Dictionary<string, HashSet<string>> _changedByReload = new();
    private long _allWorkingCopiesGeneration;

    /// <summary>
    /// Asks the repository's VCS for its working-copy changes. A seam, so a test can count and slow
    /// the queries <see cref="GetWorkingCopyChanges"/> makes without a working copy that is slow.
    /// </summary>
    internal Func<Repository, List<VcsWorkingCopyFile>> QueryWorkingCopy { get; set; }

    private const string SettingsKey = "Repositories";

    public RepositoryService(
        ILibraryDataService libraryDataService,
        ISettingsService settingsService,
        IFileMonitoringService fileMonitoringService)
    {
        _libraryDataService = libraryDataService;
        _settingsService = settingsService;
        _fileMonitoringService = fileMonitoringService;
        _git = new GitRevisionControlSystem();
        _svn = new SvnRevisionControlSystem();
        QueryWorkingCopy = repository => repository.VcsType switch
        {
            RepositoryVcsType.Git => _git.GetWorkingCopyChanges(repository.VcsRootPath),
            RepositoryVcsType.SVN => _svn.GetWorkingCopyChanges(repository.VcsRootPath),
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        // Invalidate working copy cache when repositories change (commits, branch switches, etc.)
        OnRepositoriesChanged += () => InvalidateWorkingCopyCache();
        // Invalidate when file system changes are detected
        _fileMonitoringService.OnPendingChangesUpdated += () => InvalidateWorkingCopyCache();
    }

    public IReadOnlyList<Repository> Repositories
    {
        get
        {
            lock (_lock)
            {
                return _repositories.ToList().AsReadOnly();
            }
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> LastLoadWarnings
    {
        get
        {
            lock (_lock)
            {
                return _loadWarnings.ToList().AsReadOnly();
            }
        }
    }

    private void AddLoadWarning(string message)
    {
        lock (_lock)
        {
            _loadWarnings.Add(message);
        }
    }

    public event Action? OnRepositoriesChanged;
    public event Action<string, bool>? OnRepositoryLoadStateChanged;
    public event Action<string>? OnProjectChanged;

    public (RepositoryVcsType vcsType, bool isLocal) DetectVcsType(string pathOrUrl)
    {
        // Check if it's a URL
        if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme == "http" || uri.Scheme == "https")
            {
                // Could be Git or SVN - check for common patterns
                if (pathOrUrl.EndsWith(".git") ||
                    pathOrUrl.Contains("github.com") ||
                    pathOrUrl.Contains("gitlab.com") ||
                    pathOrUrl.Contains("bitbucket.org"))
                {
                    return (RepositoryVcsType.Git, false);
                }
                // Assume SVN for other HTTP URLs
                return (RepositoryVcsType.SVN, false);
            }
            if (uri.Scheme == "svn" || uri.Scheme == "svn+ssh")
            {
                return (RepositoryVcsType.SVN, false);
            }
            if (uri.Scheme == "git" || uri.Scheme == "ssh")
            {
                return (RepositoryVcsType.Git, false);
            }
        }

        // Local path - ask the one place that answers "which VCS owns this directory". The headless
        // surfaces (baseline stamping, metrics, changed-model resolution) go through the same call,
        // so a library that is Git to `mlqt check` cannot be Local to the app.
        if (Directory.Exists(pathOrUrl))
        {
            var (vcs, _) = VcsLocator.Find(pathOrUrl, _git, _svn);
            return vcs switch
            {
                GitRevisionControlSystem => (RepositoryVcsType.Git, true),
                SvnRevisionControlSystem => (RepositoryVcsType.SVN, true),
                _ => (RepositoryVcsType.Local, true)
            };
        }

        return (RepositoryVcsType.Local, false);
    }

    /// <summary>
    /// Discovers the VCS working copy root for a local path.
    /// Returns the path itself when it is already the VCS root, or for Local (non-VCS) repos.
    /// </summary>
    public string FindVcsRoot(string localPath)
    {
        return DetectVcsRoot(localPath, DetectVcsType(localPath).vcsType);
    }

    /// <summary>
    /// Returns all repositories whose VcsRootPath matches the given path.
    /// Used to coordinate refreshes when a VCS operation affects all libraries in the same repo.
    /// </summary>
    private IEnumerable<Repository> GetRepositoriesWithVcsRoot(string vcsRootPath)
    {
        lock (_lock)
        {
            return _repositories
                .Where(r => string.Equals(r.VcsRootPath, vcsRootPath, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    private string DetectVcsRoot(string localPath, RepositoryVcsType vcsType)
    {
        if (vcsType == RepositoryVcsType.Git)
        {
            var root = _git.FindRepositoryRoot(localPath);
            if (root != null)
                return root;
        }
        else if (vcsType == RepositoryVcsType.SVN)
        {
            var root = _svn.FindRepositoryRoot(localPath);
            if (root != null)
                return root;
        }

        return localPath;
    }

    /// <param name="isReferenceOnly">Code the user has no say over — loaded so references resolve,
    /// never reported on or written to. Null asks the filesystem: a folder MLQT cannot write into is
    /// one it cannot keep settings in either, which is the common case for a tool's library folder
    /// under Program Files.</param>
    public async Task<AddRepositoryResult> AddRepositoryAsync(
        string pathOrUrl,
        string? checkoutPath = null,
        string? name = null,
        bool startMonitoring = true,
        CancellationToken cancellationToken = default,
        bool? isReferenceOnly = null)
    {
        var result = new AddRepositoryResult();

        try
        {
            LogProcessStart("RepositoryService", $"Adding repository: {pathOrUrl}");
            var (vcsType, isLocal) = DetectVcsType(pathOrUrl);
            Debug("RepositoryService", $"Detected VCS type: {vcsType}, isLocal: {isLocal}");

            var repository = new Repository
            {
                RemotePath = pathOrUrl,
                VcsType = vcsType,
                Name = name ?? Path.GetFileName(pathOrUrl.TrimEnd('/', '\\'))
            };

            // Handle checkout if needed
            if (isLocal)
            {
                repository.LocalPath = pathOrUrl;
            }
            else
            {
                if (string.IsNullOrEmpty(checkoutPath))
                {
                    result.ErrorMessage = "Checkout path required for remote repositories.";
                    return result;
                }

                repository.LocalPath = checkoutPath;

                // Clone/checkout the repository
                var checkoutSuccess = await Task.Run(() =>
                {
                    return vcsType switch
                    {
                        RepositoryVcsType.Git => _git.CheckoutRevision(pathOrUrl, "HEAD", checkoutPath),
                        RepositoryVcsType.SVN => _svn.CheckoutRevision(pathOrUrl, "HEAD", checkoutPath),
                        _ => false
                    };
                }, cancellationToken);

                if (!checkoutSuccess)
                {
                    result.ErrorMessage = "Failed to checkout repository.";
                    return result;
                }
            }

            // Detect the VCS working copy root (may differ from LocalPath for subdirectory repos)
            repository.VcsRootPath = DetectVcsRoot(repository.LocalPath, vcsType);

            // What the caller said, or what the filesystem says. A folder MLQT cannot write into is
            // one whose settings, baseline and accepted spellings could never be kept beside the code
            // — a tool's library folder under Program Files being the case this exists for.
            repository.IsReferenceOnly = isReferenceOnly
                ?? !DirectoryWritability.CanWriteInto(repository.LocalPath);
            if (repository.IsReferenceOnly && isReferenceOnly is null)
                Info("RepositoryService",
                    $"'{repository.Name}' is read-only on disk, so it is loaded for reference only");

            // Get current revision info
            await UpdateRevisionInfoAsync(repository);

            // Discover libraries
            var discoveredLibraries = await DiscoverLibrariesInPathAsync(repository.LocalPath);
            repository.DiscoveredLibraries = discoveredLibraries.ToDictionary(
                d => d.RelativePath,
                d => d.LibraryName);

            // A repository with nothing in it that MLQT can read is added successfully and then does
            // nothing, which looks exactly like a library that failed to load (B206). Say so, and say
            // what was looked for, so the user can see why their layout was not recognised rather
            // than being left with an empty tree and no account of it.
            if (discoveredLibraries.Count == 0)
            {
                var message = LibraryDiscovery.NothingFoundIn(repository.LocalPath);
                result.Warnings.Add(message);
                Warn("RepositoryService", message);
            }

            // Load settings if they exist, create a new settings class if they don't
            var settingsPath = SettingsPathOf(repository);
            if (File.Exists(settingsPath))
            {
                var (settings, readError) = ReadSettingsFile(settingsPath);
                repository.StyleSettings = settings ?? new StyleCheckingSettings();
                if (readError is not null)
                    Warn("RepositoryService",
                        $"Could not read .mlqt/settings.json for '{repository.Name}': {readError}. Using defaults.");

                // What is on disk now, so the saves that follow a load write nothing unless something
                // changes. For a file that did not parse this is the defaults being used in its place:
                // overwriting the user's file with them would lose whatever they meant (B310).
                repository.SettingsOnDisk = SerializeSettings(repository.StyleSettings);

                // Asked now rather than learned from a write: since B310 the save that follows does
                // not write a file whose settings are unchanged, so an unwritable one would go
                // unflagged - and the user unwarned - until the first change they tried to keep (B381).
                if (!repository.IsReferenceOnly && !CanWriteSettingsFile(settingsPath, repository.Name))
                    repository.IsSettingsReadOnly = true;
            }
            else
            {
                repository.StyleSettings = new StyleCheckingSettings();
                Info("RepositoryService", $"No settings.json found for '{repository.Name}' — using defaults");
            }

            repository.IsLoaded = true;
            repository.LastLoadedAt = DateTime.UtcNow;

            lock (_lock)
            {
                _repositories.Add(repository);
            }

            result.Success = true;
            result.Repository = repository;
            result.DiscoveredLibraries = discoveredLibraries;

            // Start file monitoring for this repository (unless we're in initial load).
            // Monitor VcsRootPath rather than LocalPath so that changes to any file in the
            // VCS working copy are detected, even when LocalPath is a subdirectory of the root.
            //
            // Never for a reference-only repository: watching it feeds its changes into a pipeline
            // that reloads, re-analyses and reformats — so a vendor's checkout being updated outside
            // MLQT ended in MLQT writing to it. The encrypted-library design note lists this guard
            // and it was not built.
            //
            // The repository's own folder is its scope within that, so a change is recorded for
            // the library it belongs to and not for every one checked out beside it (B325).
            _fileMonitoringService.SetRepositoryScope(repository.Id, repository.LocalPath);
            if (startMonitoring && !repository.IsReferenceOnly)
            {
                _fileMonitoringService.StartMonitoring(repository.Id, repository.VcsRootPath);
            }

            OnRepositoriesChanged?.Invoke();

            // Save settings
            await SaveRepositorySettingsAsync();

            // Worded as the repository dialog's alert is (B424). A readable file's settings are the
            // ones used - only changes to them are not kept - and a repository with no file uses
            // the defaults, so "global settings will be used instead" was true of neither.
            if (repository.IsSettingsReadOnly)
            {
                result.Warnings.Add(
                    $"Settings cannot be saved to the '{repository.Name}' repository " +
                    "(insufficient permissions). Changes will only apply to the current session.");
            }

            Info("RepositoryService", $"Successfully added repository: {repository.Name} with {discoveredLibraries.Count} libraries");
            LogProcessEnd("RepositoryService", $"Adding repository: {pathOrUrl}");
        }
        catch (Exception ex)
        {
            Error("RepositoryService", $"Failed to add repository: {pathOrUrl}", ex);
            result.ErrorMessage = ex.Message;
        }

        return result;
    }

    public async Task<List<DiscoveredLibraryInfo>> DiscoverLibrariesAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return new List<DiscoveredLibraryInfo>();

        return await DiscoverLibrariesInPathAsync(repository.LocalPath);
    }

    private async Task<List<DiscoveredLibraryInfo>> DiscoverLibrariesInPathAsync(string basePath)
    {
        var libraries = new List<DiscoveredLibraryInfo>();

        await Task.Run(() =>
        {
            // The "what counts as a library" rules are shared with the CLI via LibraryDiscovery so
            // the two can't drift; enrich each discovered path with its name and repo-relative path.
            foreach (var fullPath in LibraryDiscovery.DiscoverLibraryPaths(basePath))
            {
                var isFile = File.Exists(fullPath) && fullPath.EndsWith(".mo", StringComparison.OrdinalIgnoreCase);

                // An encrypted library's name comes from its versioned directory name or its
                // libraryinfo.mos — without that the fallback below would show it as "Battery 2.9.0",
                // version suffix and all.
                var libraryName = LibraryDiscovery.ReadLibraryName(fullPath);

                string relativePath;
                string fallbackName;
                if (string.Equals(fullPath, basePath, StringComparison.Ordinal))
                {
                    relativePath = "";
                    fallbackName = Path.GetFileName(basePath);
                }
                else if (isFile)
                {
                    var fileName = Path.GetFileName(fullPath);
                    relativePath = fileName;
                    fallbackName = fileName.Replace(".mo", "");
                }
                else
                {
                    var dirName = Path.GetFileName(fullPath);
                    relativePath = dirName;
                    fallbackName = dirName;
                }

                libraries.Add(new DiscoveredLibraryInfo
                {
                    RelativePath = relativePath,
                    LibraryName = libraryName ?? fallbackName,
                    FullPath = fullPath
                });
            }
        });

        return libraries;
    }

    /// <summary>
    /// Loads every repository's libraries in parallel, as a project load does. Every repository is
    /// marked pending first, so the copy of a library each load chooses is chosen against all of
    /// them - whichever starts first.
    /// </summary>
    private async Task LoadAllLibrariesAsync(CancellationToken cancellationToken)
    {
        var repositories = Repositories.ToList();
        lock (_lock)
        {
            foreach (var repository in repositories)
                _libraryLoadsPending.Add(repository.Id);
        }

        try
        {
            await Task.WhenAll(repositories.Select(repo =>
                Task.Run(() => LoadLibrariesAsync(repo.Id, null, cancellationToken), cancellationToken)));
        }
        finally
        {
            lock (_lock)
            {
                foreach (var repository in repositories)
                    _libraryLoadsPending.Remove(repository.Id);
            }
        }
    }

    public async Task LoadLibrariesAsync(
        string repositoryId,
        IEnumerable<string>? libraryPaths = null,
        CancellationToken cancellationToken = default)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return;

        bool markedPending;
        lock (_lock)
        {
            markedPending = _libraryLoadsPending.Add(repositoryId);
        }

        try
        {
            await LoadLibrariesCoreAsync(repository, libraryPaths, cancellationToken);
        }
        finally
        {
            if (markedPending)
            {
                lock (_lock)
                    _libraryLoadsPending.Remove(repositoryId);
            }
        }
    }

    private async Task LoadLibrariesCoreAsync(
        Repository repository,
        IEnumerable<string>? libraryPaths,
        CancellationToken cancellationToken)
    {
        var repositoryId = repository.Id;

        LogProcessStart("RepositoryService", $"Loading libraries from repository: {repository.Name}");
        OnRepositoryLoadStateChanged?.Invoke(repositoryId, true);

        // The tree is told once, after every library is recorded on this repository (B198). Each
        // library otherwise announces itself from AddLibraryFromPathAsync - before the loop below has
        // set its RepositoryId or added it to LibraryIds - and a repository's browser filters the tree
        // by exactly that membership. A browser that rebuilt on the announcement before the membership
        // landed showed the repository empty, and nothing announced again, so a newly added repository
        // stayed empty until a restart: one add in five, measured through the add dialog's path. The
        // project switch and the refresh already load under a scope like this; this nests inside theirs.
        using var treeNotifications = _libraryDataService.SuppressTreeDataChanged();

        try
        {
            // Not a library this repository has loaded already: asked to load its folder again, it
            // added a second copy of every library over the same class ids, and removing either copy
            // later left the other listing classes that were gone. A refresh removes them first, so
            // it still reloads them all.
            var alreadyLoaded = _libraryDataService.Libraries
                .Where(l => l.RepositoryId == repositoryId)
                .Select(l => l.RelativePathInRepository)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            var pathsToLoad = (libraryPaths?.ToList() ?? repository.DiscoveredLibraries.Keys.ToList())
                .Where(p => !alreadyLoaded.Contains(p))
                .ToList();

            Info("RepositoryService", $"Loading {pathsToLoad.Count} libraries from repository: {repository.Name}");

            var sourceType = repository.VcsType switch
            {
                RepositoryVcsType.Git => LibrarySourceType.Git,
                RepositoryVcsType.SVN => LibrarySourceType.SVN,
                _ => LibrarySourceType.Directory
            };

            // Asked once, before anything in this repository loads: every repository of a project
            // load is pending by now, so this is the whole project's answer and not a race between
            // parallel loads (B268).
            var readableLocations = ReadableLibrariesInProject().Select(c => (c.Name, c.Location)).ToList();
            var order = PlaceInProject(repository);

            // Load all libraries in parallel for much faster repository loading
            var tasks = pathsToLoad.Select(relativePath => Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                var fullPath = LibraryPath(repository, relativePath);

                try
                {
                    // An encrypted build of a library the project also has as source is not read at
                    // all. LibraryDataService would retire it on arrival anyway; this saves reading
                    // its documentation to find that out. See LibraryPrecedence.
                    var isEncrypted = EncryptedLibraryDetector.IsEncryptedLibraryRoot(fullPath);
                    var name = repository.DiscoveredLibraries.GetValueOrDefault(relativePath);
                    if (isEncrypted
                        && LibraryPrecedence.ReadableSourceFor(name, readableLocations) is { } source)
                    {
                        Info("RepositoryService",
                            $"Not loading encrypted library '{name}' at " +
                            $"{fullPath}: readable source for it is in the project at {source}");
                        return;
                    }

                    // Nor a readable copy of a library another repository also has, when that one
                    // outranks it: both would load into one graph under the same class ids, the
                    // browser would show one copy and the checker read the other.
                    //
                    // One library name at a time, from the choice to the copy being recorded on its
                    // repository, and asked again inside: a load that ran first is then seen loaded,
                    // and whichever order two loads of one library run in, the copy that outranks ends
                    // up the one in the graph. Copies that are only about to load are seen too - every
                    // repository of a project load is pending (ReadableLibrariesInProject) - so the
                    // losing copy of a project load is not read at all.
                    if (!isEncrypted && name is not null)
                    {
                        var gate = _readableLoadGates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
                        await gate.WaitAsync(cancellationToken);
                        try
                        {
                            var copy = (name, fullPath, repository.IsReferenceOnly, order);
                            if (LibraryPrecedence.ReadableCopyOutranking(copy, ReadableLibrariesInProject()) is { } winner)
                            {
                                Info("RepositoryService",
                                    $"Not loading library '{name}' at {fullPath}: the copy at {winner} is used " +
                                    "(a repository that is not reference-only, or higher in the project's list, wins)");
                                return;
                            }

                            RetireLoadedCopiesOutrankedBy(copy);
                            await LoadAndRecordAsync();
                        }
                        finally
                        {
                            gate.Release();
                        }

                        return;
                    }

                    await LoadAndRecordAsync();
                }
                catch (Exception ex)
                {
                    Error("RepositoryService", $"Failed to load library from {fullPath}", ex);
                }

                async Task LoadAndRecordAsync()
                {
                    Debug("RepositoryService", $"Loading library from: {fullPath}");

                    // A repository can contain an encrypted library alongside the source that uses
                    // it. AddLibraryFromPathAsync works out how to load whatever is here, so this
                    // does not have to know the kinds of library that exist.
                    var library = await _libraryDataService.AddLibraryFromPathAsync(fullPath);

                    library.RepositoryId = repositoryId;
                    library.RelativePathInRepository = relativePath;

                    // An encrypted library keeps its own source type even inside a version-controlled
                    // repository. It is what marks the library read-only — the formatter and the
                    // "format all files" path both key off it — so overwriting it with Git/SVN would
                    // put a library MLQT cannot read back on a write path.
                    if (library.SourceType != LibrarySourceType.EncryptedDirectory)
                        library.SourceType = sourceType;

                    library.Revision = repository.CurrentRevision;

                    lock (_lock)
                    {
                        if (!repository.LibraryIds.Contains(library.Id))
                        {
                            repository.LibraryIds.Add(library.Id);
                        }
                    }
                    Debug("RepositoryService", $"Successfully loaded library: {library.Name}");
                }
            }, cancellationToken)).ToList();

            await Task.WhenAll(tasks);

            await SaveRepositorySettingsAsync();
            LogProcessEnd("RepositoryService", $"Loading libraries from repository: {repository.Name}");
        }
        catch (Exception ex)
        {
            LogProcessFailed("RepositoryService", $"Loading libraries from repository: {repository.Name}", ex);
            throw;
        }
        finally
        {
            OnRepositoryLoadStateChanged?.Invoke(repositoryId, false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Removing a repository or a reference folder took its libraries out of the graph and left the
    /// copies it had been standing in for unloaded - another repository's copy of the same library,
    /// or the encrypted build a readable copy had replaced - until the whole project was loaded again.
    /// </remarks>
    public async Task<int> LoadLibrariesNoLongerProvidedAsync(CancellationToken cancellationToken = default)
    {
        var loadedNames = _libraryDataService.Libraries.Select(l => l.Name).ToHashSet(StringComparer.Ordinal);

        List<(Repository Repository, List<string> Paths)> missing;
        lock (_lock)
        {
            missing = _repositories
                .Select(r => (Repository: r, Paths: r.DiscoveredLibraries
                    .Where(d => !loadedNames.Contains(d.Value))
                    .Select(d => d.Key)
                    .ToList()))
                .Where(m => m.Paths.Count > 0)
                .ToList();
        }

        if (missing.Count == 0)
            return 0;

        var before = _libraryDataService.Libraries.Count;
        foreach (var (repository, paths) in missing)
        {
            Info("RepositoryService",
                $"Loading {paths.Count} librar{(paths.Count == 1 ? "y" : "ies")} of '{repository.Name}' that no " +
                $"other copy provides any longer: {string.Join(", ", paths.Select(p => repository.DiscoveredLibraries[p]))}");
        }

        // All of them pending at once, as a project load is, so each is ranked against the others.
        lock (_lock)
        {
            foreach (var (repository, _) in missing)
                _libraryLoadsPending.Add(repository.Id);
        }

        try
        {
            await Task.WhenAll(missing.Select(m => LoadLibrariesAsync(m.Repository.Id, m.Paths, cancellationToken)));
        }
        finally
        {
            lock (_lock)
            {
                foreach (var (repository, _) in missing)
                    _libraryLoadsPending.Remove(repository.Id);
            }
        }

        return Math.Max(0, _libraryDataService.Libraries.Count - before);
    }

    private static string LibraryPath(Repository repository, string relativePath) =>
        string.IsNullOrEmpty(relativePath)
            ? repository.LocalPath
            : Path.Combine(repository.LocalPath, relativePath);

    /// <summary>
    /// Every readable library that is in the graph or is about to be, with what ranks two copies of
    /// one (<see cref="LibraryPrecedence.ReadableCopyOutranking"/>): the discovered libraries, not
    /// encrypted, of each repository whose libraries are loading now, ranked by the repository; and
    /// every readable library already loaded, which covers the ones that arrived by the
    /// reference-library setting and have no repository.
    /// </summary>
    /// <remarks>
    /// <b>Only copies that are or will be loaded.</b> A repository merely discovered is not one: a
    /// copy that lost at the last project load was never loaded, and ranking against it after a
    /// repository was moved or switched to reference-only made a refresh of the other repository -
    /// which a VCS update does - skip its copy in favour of one nobody would load, leaving the library
    /// out of the graph until the project was loaded again.
    /// </remarks>
    private List<(string Name, string Location, bool IsReferenceOnly, int Order)> ReadableLibrariesInProject()
    {
        List<Repository> repositories;
        HashSet<string> pending;
        lock (_lock)
        {
            repositories = _repositories.ToList();
            pending = _libraryLoadsPending.ToHashSet(StringComparer.Ordinal);
        }

        var readable = new List<(string Name, string Location, bool IsReferenceOnly, int Order)>();
        for (var order = 0; order < repositories.Count; order++)
        {
            var repository = repositories[order];
            if (!pending.Contains(repository.Id))
                continue;

            foreach (var (relativePath, name) in repository.DiscoveredLibraries.ToList())
            {
                var fullPath = LibraryPath(repository, relativePath);
                if (!EncryptedLibraryDetector.IsEncryptedLibraryRoot(fullPath))
                    readable.Add((name, fullPath, repository.IsReferenceOnly, order));
            }
        }

        foreach (var library in _libraryDataService.Libraries)
        {
            if (!library.IsReadOnly)
                readable.Add(ReadableCopyOf(library, repositories));
        }

        return readable;
    }

    /// <summary>Where <paramref name="repository"/> stands in the project's list, top first.</summary>
    private int PlaceInProject(Repository repository)
    {
        lock (_lock)
        {
            var index = _repositories.IndexOf(repository);
            return index < 0 ? int.MaxValue : index;
        }
    }

    /// <summary>
    /// A loaded readable library as <see cref="LibraryPrecedence.ReadableCopyOutranking"/> ranks it:
    /// by its repository, or - with none - by its own <see cref="LoadedLibrary.IsReferenceOnly"/>
    /// (true for the reference-library setting's) and below every repository.
    /// </summary>
    private static (string Name, string Location, bool IsReferenceOnly, int Order) ReadableCopyOf(
        LoadedLibrary library, List<Repository> repositories)
    {
        var index = library.RepositoryId is null ? -1 : repositories.FindIndex(r => r.Id == library.RepositoryId);
        return index < 0
            ? (library.Name, library.SourcePath, library.IsReferenceOnly, int.MaxValue)
            : (library.Name, library.SourcePath, repositories[index].IsReferenceOnly, index);
    }

    /// <summary>
    /// Takes out every loaded readable copy of <paramref name="arriving"/>'s library that it outranks,
    /// before it loads: a repository added above one already loaded, or a project repository arriving
    /// after the reference-library setting loaded the same library. Taken out first, because both
    /// copies' classes share ids - removed afterwards, the loser would take the winner's nodes with it.
    /// </summary>
    private void RetireLoadedCopiesOutrankedBy((string Name, string Location, bool IsReferenceOnly, int Order) arriving)
    {
        List<Repository> repositories;
        lock (_lock)
        {
            repositories = _repositories.ToList();
        }

        foreach (var loaded in _libraryDataService.Libraries
                     .Where(l => !l.IsReadOnly && LibraryPrecedence.SameLibrary(l.Name, arriving.Name))
                     .ToList())
        {
            if (LibraryPrecedence.ReadableCopyOutranking(ReadableCopyOf(loaded, repositories), [arriving]) is null)
                continue;

            Info("RepositoryService",
                $"Unloading library '{loaded.Name}' at {loaded.SourcePath}: the copy at {arriving.Location} " +
                "outranks it (a repository that is not reference-only, or higher in the project's list, wins)");

            _libraryDataService.RemoveLibrary(loaded.Id);
            loaded.SupersededBy = arriving.Location;
            lock (_lock)
            {
                foreach (var repository in _repositories)
                    repository.LibraryIds.Remove(loaded.Id);
            }
        }
    }

    /// <inheritdoc />
    public bool MoveRepository(string repositoryId, int delta)
    {
        if (delta == 0)
            return false;

        lock (_lock)
        {
            var index = _repositories.FindIndex(r => r.Id == repositoryId);
            if (index < 0)
                return false;

            var target = index + delta;
            if (target < 0 || target >= _repositories.Count)
                return false;

            var repository = _repositories[index];
            _repositories.RemoveAt(index);
            _repositories.Insert(target, repository);

            Info("RepositoryService", $"Moved repository '{repository.Name}' from position {index + 1} to {target + 1}");
        }

        OnRepositoriesChanged?.Invoke();
        return true;
    }

    public void RemoveRepository(string repositoryId, bool unloadLibraries = true)
    {
        Repository? repository;
        lock (_lock)
        {
            repository = _repositories.FirstOrDefault(r => r.Id == repositoryId);
            if (repository == null)
                return;

            _repositories.Remove(repository);
            _changedByReload.Remove(repositoryId);
        }

        // Stop file monitoring for this repository, and forget it
        _fileMonitoringService.StopMonitoring(repositoryId);
        _fileMonitoringService.SetRepositoryScope(repositoryId, null);

        if (unloadLibraries)
        {
            foreach (var libraryId in repository.LibraryIds)
            {
                _libraryDataService.RemoveLibrary(libraryId);
            }

            RepositoryRemovedSinceProjectLoad = true;
        }

        OnRepositoriesChanged?.Invoke();

        SaveInBackground(nameof(RemoveRepository));
    }

    /// <inheritdoc />
    public bool RepositoryRemovedSinceProjectLoad { get; private set; }

    public async Task RefreshRepositoryAsync(string repositoryId, CancellationToken cancellationToken = default)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return;

        // Clear pending file changes for this repository since we're doing a full refresh
        _fileMonitoringService.ClearPendingChanges(repositoryId);

        // Update revision info
        await UpdateRevisionInfoAsync(repository);

        // Re-discover libraries
        var discoveredLibraries = await DiscoverLibrariesInPathAsync(repository.LocalPath);

        lock (_lock)
        {
            repository.DiscoveredLibraries = discoveredLibraries.ToDictionary(
                d => d.RelativePath,
                d => d.LibraryName);
            repository.LastLoadedAt = DateTime.UtcNow;
        }

        // Removed and reloaded under one tree announcement, as a project switch is (B293). Each library
        // announced on its own, and every open tree answered each with a working-copy status query
        // and a rebuild - sixteen of them for MSL's eight libraries, on top of everything else a VCS
        // operation sets off.
        //
        // Which classes the reload changed is kept for the VCS pipeline, which cannot otherwise tell
        // (B499, see ReloadedClassChanges): taken before the old classes go, answered once the new
        // ones are in.
        ReloadedClassChanges changes;
        using (_libraryDataService.SuppressTreeDataChanged())
        {
            changes = ReloadedClassChanges.Capture(_libraryDataService.CombinedGraph, ModelIdsOf(repository));

            foreach (var libraryId in repository.LibraryIds)
            {
                _libraryDataService.RemoveLibrary(libraryId);
            }

            await LoadLibrariesAsync(repositoryId, repository.DiscoveredLibraries.Keys.ToList(), cancellationToken);
        }

        var changed = await Task.Run(() =>
            changes.ClassesToReanalyse(_libraryDataService.CombinedGraph, ModelIdsOf(repository)), cancellationToken);
        lock (_lock)
        {
            if (!_changedByReload.TryGetValue(repositoryId, out var pending))
                _changedByReload[repositoryId] = pending = new HashSet<string>(StringComparer.Ordinal);
            pending.UnionWith(changed);
        }

        OnRepositoriesChanged?.Invoke();
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<string> TakeClassesChangedByReload(string repositoryId)
    {
        lock (_lock)
            return _changedByReload.Remove(repositoryId, out var changed) ? changed : [];
    }

    // Every class of the repository's libraries, as the library index has them now.
    private List<string> ModelIdsOf(Repository repository)
    {
        List<string> libraryIds;
        lock (_lock)
            libraryIds = [.. repository.LibraryIds];
        return [.. _libraryDataService.Libraries
            .Where(library => libraryIds.Contains(library.Id))
            .SelectMany(library => library.ModelIds)];
    }

    public Repository? GetRepository(string repositoryId)
    {
        lock (_lock)
        {
            return _repositories.FirstOrDefault(r => r.Id == repositoryId);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<Repository> GetRepositoriesSharingWorkingCopy(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return [];

        if (repository.VcsType == RepositoryVcsType.Local || string.IsNullOrEmpty(repository.VcsRootPath))
            return [repository];

        return [repository, .. GetRepositoriesWithVcsRoot(repository.VcsRootPath).Where(r => r.Id != repository.Id)];
    }

    public Repository? GetRepositoryForLibrary(string libraryId)
    {
        lock (_lock)
        {
            return _repositories.FirstOrDefault(r => r.LibraryIds.Contains(libraryId));
        }
    }

    /// <inheritdoc/>
    public async Task<bool> RelocateLibraryAsync(string libraryId, string directoryPath)
    {
        var library = _libraryDataService.Libraries.FirstOrDefault(l => l.Id == libraryId);
        if (library is null)
            return false;

        var repository = GetRepositoryForLibrary(libraryId);
        if (repository is not null && !string.IsNullOrEmpty(repository.LocalPath))
        {
            // The relative path as discovery writes it for the same directory, so a Refresh or a
            // project reload finds the key it would have made itself: empty for the repository's own
            // root, otherwise the path below it.
            var root = Path.GetFullPath(repository.LocalPath).TrimEnd(Path.DirectorySeparatorChar);
            var directory = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar);
            var relativePath = string.Equals(root, directory, StringComparison.OrdinalIgnoreCase)
                ? ""
                : Path.GetRelativePath(root, directory);

            lock (_lock)
            {
                var oldKey = library.RelativePathInRepository;
                var name = oldKey is not null && repository.DiscoveredLibraries.Remove(oldKey, out var known)
                    ? known
                    : library.Name;
                repository.DiscoveredLibraries[relativePath] = name;
                library.RelativePathInRepository = relativePath;
            }

            Info("RepositoryService",
                $"Library '{library.Name}' in '{repository.Name}' is now the directory {relativePath}");
        }

        _libraryDataService.RelocateLibrary(libraryId, directoryPath);

        // The saved project lists each repository's libraries by path; the old one names a file
        // that is gone.
        if (repository is not null)
            await SaveRepositorySettingsAsync();

        return true;
    }

    /// <inheritdoc />
    public async Task ApplyRepositorySettingsAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository is { IsReferenceOnly: false })
        {
            // A rule that is on by default is on whether or not the file mentions it, and a file that
            // does not mention it hides a gate from everyone reading the repository. Writing it down
            // is what makes a saved settings file the whole answer for that repository (B244) - and
            // it is done here, when the user applies this repository's settings, rather than on
            // every save, where it rewrote every committed file on the first launch after it
            // arrived (B310). No rule is on by default since 2026-10-29, so this records nothing
            // until one is.
            lock (_lock)
                repository.StyleSettings?.RecordDefaults();
        }

        await SaveRepositorySettingsAsync();
    }

    /// <summary>
    /// The name a repository's VCS is stored under in the settings store - spelled rather than taken
    /// from <c>ToString()</c>, which an obfuscated build renames (B502).
    /// </summary>
    internal static string VcsTypeName(RepositoryVcsType vcsType) => vcsType switch
    {
        RepositoryVcsType.Local => "Local",
        RepositoryVcsType.Git => "Git",
        RepositoryVcsType.SVN => "SVN",
        _ => ((int)vcsType).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>The settings as they are compared against <see cref="Repository.SettingsOnDisk"/>.</summary>
    private static string SerializeSettings(StyleCheckingSettings? settings)
        => settings?.ToJson() ?? "null";

    private static string SettingsPathOf(Repository repository)
        => Path.Combine(repository.LocalPath, ".mlqt", "settings.json");

    /// <summary>A settings file's settings, or null and why it could not be read.</summary>
    private static (StyleCheckingSettings? Settings, string? Error) ReadSettingsFile(string settingsPath)
    {
        try
        {
            return (StyleCheckingSettings.FromJson(File.ReadAllText(settingsPath)), null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or JsonException)
        {
            return (null, ex.Message);
        }
    }

    /// <inheritdoc/>
    public SettingsReloadOutcome ReloadRepositorySettings(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository is null)
            return SettingsReloadOutcome.NotFound;

        var settingsPath = SettingsPathOf(repository);
        if (!File.Exists(settingsPath))
        {
            // Gone since it was read (a branch without one, say): the defaults a first load would
            // have used. Never there: nothing has changed.
            if (repository.SettingsOnDisk is null)
                return SettingsReloadOutcome.Unchanged;
            lock (_lock)
            {
                repository.StyleSettings = new StyleCheckingSettings();
                repository.SettingsOnDisk = null;
                repository.IsSettingsReadOnly = false;
            }
            Info("RepositoryService", $"'{repository.Name}' no longer has a .mlqt/settings.json - using defaults");
            return SettingsReloadOutcome.Changed;
        }

        var (settings, error) = ReadSettingsFile(settingsPath);
        if (settings is null)
        {
            // Unlike a first load, the settings in use are kept: a file caught half-written, or broken
            // by a merge, is not a request to fall back to the defaults.
            Warn("RepositoryService",
                $"Could not re-read .mlqt/settings.json for '{repository.Name}': {error}. Keeping the settings in use.");
            return SettingsReloadOutcome.Unreadable;
        }

        // Compared with the file as last read or written, not with the settings in memory: a change
        // made this session that could not be saved (a read-only file) is not undone by a file that
        // has not itself changed.
        var json = SerializeSettings(settings);
        if (json == repository.SettingsOnDisk)
            return SettingsReloadOutcome.Unchanged;

        var readOnly = !repository.IsReferenceOnly && !CanWriteSettingsFile(settingsPath, repository.Name);
        lock (_lock)
        {
            repository.StyleSettings = settings;
            repository.SettingsOnDisk = json;
            repository.IsSettingsReadOnly = readOnly;
        }
        Info("RepositoryService", $"Re-read .mlqt/settings.json for '{repository.Name}': its settings changed on disk");
        return SettingsReloadOutcome.Changed;
    }

    /// <summary>
    /// Whether the existing settings file at <paramref name="settingsPath"/> can be written, found
    /// by opening it for writing and closing it again - <b>nothing is written</b>, so neither its
    /// content nor its modification time changes and a committed file is not left modified (B381).
    /// </summary>
    private static bool CanWriteSettingsFile(string settingsPath, string repositoryName)
    {
        try
        {
            using (new FileStream(settingsPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Warn("RepositoryService",
                $"Cannot write .mlqt/settings.json for '{repositoryName}': {ex.Message}. " +
                "Changes to its settings will only apply to the current session.");
            return false;
        }
    }

    /// <summary>
    /// The text a settings file holds for <paramref name="json"/>: in the endings of the file it
    /// replaces, and ending as it did - a new file with LF and a final newline.
    /// </summary>
    private static string SettingsFileText(string json, string? existing)
    {
        var newline = existing?.Contains("\r\n") == true ? "\r\n" : "\n";
        var text = json.Replace("\n", newline);
        if (existing is null || existing.EndsWith('\n'))
            text += newline;
        return text;
    }

    /// <summary>
    /// Writes a new <c>.mlqt/settings.json</c> under <paramref name="repositoryRoot"/> holding the default
    /// settings, with the defaults recorded, exactly as adding a repository with no settings file writes
    /// one - for a caller that makes a folder a repository before adding it, so the two files cannot
    /// differ. Does nothing if the file exists. Returns its path.
    /// </summary>
    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be written to.</exception>
    public static string WriteDefaultSettingsFile(string repositoryRoot)
    {
        var settingsPath = Path.Combine(repositoryRoot, ".mlqt", "settings.json");
        if (File.Exists(settingsPath))
            return settingsPath;
        var settings = new StyleCheckingSettings();
        settings.RecordDefaults();
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, SettingsFileText(SerializeSettings(settings), existing: null));
        return settingsPath;
    }

    /// <summary>
    /// Writes <paramref name="repo"/>'s <c>.mlqt/settings.json</c> if, and only if, its settings
    /// differ from what was last read from or written to it — or there is no file yet, in which case
    /// the defaults are recorded in the new one (B244): creating a file rewrites nothing anybody
    /// committed.
    ///
    /// <para><b>Written in the file's own line endings</b> and with its own final newline, so a change
    /// to one setting is a one-line diff on every platform rather than a whole-file one: the
    /// serializer's default is <c>Environment.NewLine</c>, which flipped a file between the endings of
    /// whichever machine saved it last.</para>
    /// </summary>
    private static void WriteSettingsFileIfChanged(Repository repo)
    {
        var settingsPath = Path.Combine(repo.LocalPath, ".mlqt", "settings.json");
        try
        {
            var existing = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
            if (existing is null)
                repo.StyleSettings?.RecordDefaults();

            var json = SerializeSettings(repo.StyleSettings);
            if (existing is not null && json == repo.SettingsOnDisk)
                return;

            var text = SettingsFileText(json, existing);

            // Nothing to write if the file already says exactly this, whoever wrote it.
            if (text != existing)
            {
                var settingsDir = Path.GetDirectoryName(settingsPath);
                if (settingsDir != null && !Directory.Exists(settingsDir))
                    Directory.CreateDirectory(settingsDir);
                File.WriteAllText(settingsPath, text);
            }

            repo.SettingsOnDisk = json;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Warn("RepositoryService",
                $"Could not write .mlqt/settings.json for '{repo.Name}': {ex.Message}. " +
                "Changes to its settings will only apply to the current session.");
            repo.IsSettingsReadOnly = true;
        }
    }

    /// <remarks>
    /// <para><b>Saves are serialised, and each takes its contents only once it is its turn (B447).</b>
    /// A save used to capture the project list and active id when it was called and write them
    /// whenever the store got round to it, so a save nobody awaited - creating or renaming a project,
    /// removing a repository - could land after a later one and put an older project list or active
    /// id back. Creating and renaming now await their save; removing a repository still does not (its
    /// callers are synchronous), and this is what makes that safe: a later save waits behind the
    /// earlier one and then reads the state as it is, so whichever write lands last is the newest.</para>
    ///
    /// <para><b>Nothing saved is overwritten before it has been loaded (B455).</b> A save writes the
    /// whole project list from memory, and before the first <see cref="LoadRepositorySettingsAsync"/>
    /// memory holds none of it - so a save then replaced every saved project with one empty Default,
    /// and a legacy <c>Repositories</c> list with nothing before the load could migrate it. Until the
    /// first load, a save writes the key only if nothing is saved there yet; otherwise it leaves it
    /// alone and writes only each repository's own <c>.mlqt/settings.json</c>, and the load that
    /// follows replaces memory with what is saved, as it always has.</para>
    /// </remarks>
    public async Task SaveRepositorySettingsAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            await SaveRepositorySettingsCoreAsync();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task SaveRepositorySettingsCoreAsync()
    {
        var settings = new RepositorySettingsCollection();

        lock (_lock)
        {
            // Build entries from current runtime repositories for the active project
            var activeEntries = new List<RepositorySettingsEntry>();
            foreach (var repo in _repositories)
            {
                activeEntries.Add(new RepositorySettingsEntry
                {
                    Id = repo.Id,
                    Name = repo.Name,
                    RemotePath = repo.RemotePath,
                    LocalPath = repo.LocalPath,
                    VcsRootPath = repo.VcsRootPath,
                    VcsType = VcsTypeName(repo.VcsType),
                    PreferredRevision = repo.CurrentRevision,
                    AutoLoad = true,
                    IsReferenceOnly = repo.IsReferenceOnly,
                    LibraryPaths = repo.DiscoveredLibraries.Keys.ToList()
                });

                // Nothing is written into a repository the user has no say over. Settings beside
                // someone else's library are settings nobody will read — and under a tool's install
                // folder the write fails anyway, once per repository per save.
                if (repo.IsReferenceOnly)
                    continue;

                // Save the formatting settings into the repository so that every user gets the same
                // - but only if they changed (B310).
                WriteSettingsFileIfChanged(repo);
            }

            // Ensure at least a default project exists
            if (_projects.Count == 0)
            {
                var defaultProject = new ProjectProfile { Name = "Default" };
                _projects.Add(defaultProject);
                _activeProjectId = defaultProject.Id;
            }

            // Keep the active project's in-memory ProjectProfile in sync with current runtime
            // repositories. Without this, switching projects would save stale (empty) repo
            // lists for the previously-active project, overwriting correctly persisted data.
            var activeInMemoryProject = _projects.FirstOrDefault(p => p.Id == _activeProjectId);
            if (activeInMemoryProject != null)
                activeInMemoryProject.Repositories = activeEntries;

            // Build the projects list, updating the active project with current runtime state
            foreach (var project in _projects)
            {
                if (project.Id == _activeProjectId)
                {
                    settings.Projects.Add(new ProjectProfile
                    {
                        Id = project.Id,
                        Name = project.Name,
                        Repositories = activeEntries
                    });
                }
                else
                {
                    settings.Projects.Add(project);
                }
            }

            settings.ActiveProjectId = _activeProjectId;
        }

        if (!_settingsOwned)
        {
            var stored = await _settingsService.GetAsync(SettingsKey, new RepositorySettingsCollection());
            if (stored.Projects.Count > 0 || stored.Repositories.Count > 0)
            {
                Warn("RepositoryService",
                    "Repository settings were not saved: the saved projects have not been loaded yet, " +
                    "and saving now would replace them.");
                return;
            }
        }

        await _settingsService.SetAsync(SettingsKey, settings);
        _settingsOwned = true;
    }

    public async Task LoadRepositorySettingsAsync(string? projectId = null, CancellationToken cancellationToken = default)
    {
        LogProcessStart("RepositoryService", "Loading repository settings");
        lock (_lock)
        {
            _loadWarnings.Clear();
        }
        RepositoryRemovedSinceProjectLoad = false;

        // The read and the legacy migration's write take the save gate (B452), so a save queued
        // before this load lands before it reads, and cannot land after the migration and put the
        // unmigrated contents back. Released before any repository is added below, because adding
        // one saves - and so takes the gate itself.
        RepositorySettingsCollection settings;
        await _saveGate.WaitAsync();
        try
        {
            settings = await _settingsService.GetAsync(SettingsKey, new RepositorySettingsCollection());

            if (MigrateLegacyRepositories(settings))
                await _settingsService.SetAsync(SettingsKey, settings);
        }
        finally
        {
            _saveGate.Release();
        }

        // If no projects at all, create a Default empty project
        if (settings.Projects.Count == 0)
        {
            var defaultProject = new ProjectProfile { Name = "Default" };
            settings.Projects.Add(defaultProject);
            settings.ActiveProjectId = defaultProject.Id;
        }

        // Store all projects
        lock (_lock)
        {
            _projects.Clear();
            _projects.AddRange(settings.Projects);
        }

        // Determine the active project.
        //
        // The fallback to the first project is for the *saved* active id naming a project that is no
        // longer there — a deleted or renamed project leaves exactly that state, and starting up on
        // some project beats refusing to start.
        //
        // It is deliberately NOT applied to an explicitly requested projectId (B192). Substituting a
        // different project for one the caller named is how "create a project, then Load Project"
        // came up holding the previously selected project and its repositories: the new project had
        // been created in memory and its save not yet awaited, so it was absent from the settings
        // just re-read here, `FirstOrDefault` found nothing, and the `??` quietly loaded the first
        // existing project instead. A caller that names a project either gets it or is told.
        var activeId = projectId ?? settings.ActiveProjectId ?? settings.Projects.First().Id;
        var activeProject = settings.Projects.FirstOrDefault(p => p.Id == activeId);
        if (activeProject is null)
        {
            if (projectId is not null)
            {
                var message =
                    $"Project '{projectId}' was asked for but is not in the saved settings; " +
                    $"loading '{settings.Projects.First().Name}' instead.";
                Warn("RepositoryService", message);
                AddLoadWarning(message);
            }

            activeProject = settings.Projects.First();
        }

        _activeProjectId = activeProject.Id;

        // From here memory holds the saved projects, so a save may write them (B455).
        _settingsOwned = true;

        Info("RepositoryService", $"Loading project '{activeProject.Name}' with {activeProject.Repositories.Count} repositories");

        foreach (var entry in activeProject.Repositories)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            if (!entry.AutoLoad)
            {
                Debug("RepositoryService", $"Skipping repository (AutoLoad=false): {entry.Name}");
                continue;
            }

            // Check if local path still exists
            if (!Directory.Exists(entry.LocalPath))
            {
                Warn("RepositoryService", $"Repository path no longer exists, skipping: {entry.LocalPath}");
                AddLoadWarning($"Repository '{entry.Name}' was not loaded: its path no longer exists ({entry.LocalPath}). " +
                    "Fix or remove it in Settings > Manage Repositories.");
                continue;
            }

            try
            {
                // Don't start monitoring during initial load - we'll start it after startup completes
                var result = await AddRepositoryAsync(
                    entry.LocalPath,
                    null,
                    entry.Name,
                    startMonitoring: false,
                    cancellationToken,
                    isReferenceOnly: entry.IsReferenceOnly);

                if (result.Success && result.Repository != null)
                {
                    // Restore the original ID to maintain consistency
                    lock (_lock)
                    {
                        result.Repository.Id = entry.Id;
                    }
                }
                else if (!result.Success)
                {
                    Warn("RepositoryService", $"Failed to add repository {entry.Name}: {result.ErrorMessage}");
                    AddLoadWarning($"Repository '{entry.Name}' could not be loaded: {result.ErrorMessage}");
                }
            }
            catch (Exception ex)
            {
                Error("RepositoryService", $"Exception while loading repository {entry.Name}", ex);
                AddLoadWarning($"Repository '{entry.Name}' could not be loaded: {ex.Message}");
            }
        }

        // Started now, while the libraries load, rather than when the formatter asks for it.
        StartWorkingCopyStatusQueries(cancellationToken);

        await LoadAllLibrariesAsync(cancellationToken);

        LogProcessEnd("RepositoryService", "Loading repository settings");
    }

    /// <summary>
    /// Asks each working copy for its status on the pool, now, so the answer is on its way while the
    /// libraries load.
    /// </summary>
    /// <remarks>
    /// <para>The first thing after the load is the formatter, and the first thing it does is ask which
    /// files changed. From a cold disk that is SVN reading every modified file and its committed copy:
    /// 86 seconds for a working copy of 17,372 modified files, during which nothing else was
    /// happening - the load, 23 seconds of it, was already over. Asked here, the two overlap, and the
    /// load reading the working files warms half of what SVN reads.</para>
    ///
    /// <para>Nobody waits for it. The formatter and the library browser join the query in flight
    /// (<see cref="GetWorkingCopyChanges"/> shares one per working copy), or find its answer cached.
    /// Nothing between here and the formatter invalidates the cache - the monitor has not started, and
    /// loading libraries changes no repository - so the answer is used rather than asked for again.
    /// Called from both ways a project is loaded: at startup and on a switch.</para>
    ///
    /// <para><b>It does not make a failure recoverable.</b> The version-control layer answers a status
    /// it could not read - a working copy locked by another client, say - with an empty or partial
    /// list rather than an exception, and that is cached like any other answer, for
    /// <see cref="WorkingCopyCacheLifetimeMs"/>. Starting early changes when that happens, not what
    /// happens; a real exception reaches every caller waiting on the query, the formatter included,
    /// which logs it and formats nothing.</para>
    ///
    /// <para>Reference-only repositories are left out: nothing asks for their status (B354). A load
    /// already cancelled starts nothing; a query once started runs to the end, since the svn process
    /// it waits on cannot be stopped from here.</para>
    /// </remarks>
    private void StartWorkingCopyStatusQueries(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        var wanted = Repositories
            .Where(r => !r.IsReferenceOnly && r.VcsType != RepositoryVcsType.Local)
            .GroupBy(r => WorkingCopyKey(r.Id), StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        foreach (var repository in wanted)
        {
            _ = Task.Run(() =>
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var changes = GetWorkingCopyChanges(repository.Id);
                    Info("RepositoryService",
                        $"Working-copy status of {repository.Name} read ahead of the formatter: "
                        + $"{changes.Count} change(s) in {timer.ElapsedMilliseconds}ms");
                }
                catch (Exception ex)
                {
                    // Every caller waiting on the query has the same exception; this is the record of it.
                    Warn("RepositoryService",
                        $"Reading the working-copy status of {repository.Name} ahead of the formatter failed: {ex.Message}");
                }
            });
        }
    }

    /// <summary>
    /// Moves a legacy top-level <c>Repositories</c> list into a project of its own. Every read of
    /// the settings key that may write it back goes through this (B460).
    /// </summary>
    /// <returns>Whether anything was migrated. The list is cleared, so a second call does nothing.</returns>
    /// <remarks>
    /// <para><b>Why after every read, not only when there are no projects.</b> Only the load
    /// migrated, and only over a file with no projects. Creating a project on the startup screen
    /// over a legacy file appended one, so the load that followed skipped the migration, and the
    /// next save - which writes projects and never <c>Repositories</c> - lost the legacy list. A
    /// file written that way holds both, and this recovers it too.</para>
    ///
    /// <para>The project is called "Default", or the first "Default N" no project uses. The active
    /// project is set to it only when the saved active id names no project; a caller that makes
    /// another project active sets that afterwards.</para>
    /// </remarks>
    private static bool MigrateLegacyRepositories(RepositorySettingsCollection settings)
    {
        if (settings.Repositories.Count == 0)
            return false;

        var name = "Default";
        for (var n = 2; !ProjectNameRules.IsAvailable(name, settings.Projects); n++)
            name = $"Default {n}";

        Info("RepositoryService", $"Migrating {settings.Repositories.Count} legacy repositories to project '{name}'");
        var migrated = new ProjectProfile
        {
            Name = name,
            Repositories = settings.Repositories.ToList()
        };
        settings.Projects.Add(migrated);
        if (!settings.Projects.Any(p => p.Id == settings.ActiveProjectId))
            settings.ActiveProjectId = migrated.Id;
        settings.Repositories.Clear();
        return true;
    }

    // ========== Project Profile Management ==========

    public IReadOnlyList<ProjectProfile> GetProjects()
    {
        lock (_lock)
        {
            return _projects.ToList().AsReadOnly();
        }
    }

    public ProjectProfile? GetActiveProject()
    {
        lock (_lock)
        {
            return _projects.FirstOrDefault(p => p.Id == _activeProjectId);
        }
    }

    /// <summary>
    /// Creates a project, makes it the active one, and persists both facts — <b>without loading
    /// anything and without touching any in-memory state</b>.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this exists (B192).</b> Creating a project on the startup screen has to append to
    /// the saved project list, and the only way to get that list into memory was
    /// <see cref="LoadRepositorySettingsAsync"/> — which also opens every repository of the currently
    /// active project and loads their libraries. So choosing "New Project" opened the previous
    /// session's repositories, and nothing unloads them afterwards: that method never clears
    /// <c>_repositories</c> or the graph, and only <see cref="SwitchProjectAsync"/> does. The user saw
    /// the old repositories under a project that should have been empty, no progress dialog (the new
    /// project genuinely has nothing to load), a UI still busy with the old project's analysis, and a
    /// stale title.</para>
    ///
    /// <para><b>Why it touches no in-memory state.</b> <see cref="SaveRepositorySettingsAsync"/>
    /// writes the active project's repository list from the loaded <c>_repositories</c>. Populating
    /// <c>_projects</c> here without loading repositories would leave those two describing different
    /// projects, and the next save — <see cref="CreateProjectAsync"/> makes one of its own — would write
    /// an empty list over a project that has repositories, or one project's repositories into
    /// another. Reading the settings, appending, and writing them back is the whole operation, and it
    /// leaves nothing half-done for a later save to act on.</para>
    ///
    /// <para>The caller loads the new project afterwards in the ordinary way, with
    /// <c>LoadRepositorySettingsAsync(project.Id)</c>.</para>
    /// </remarks>
    public async Task<ProjectProfile> CreateAndSelectProjectAsync(string name)
    {
        // The whole read-modify-write takes the save gate (B452): a save queued before it lands
        // first and is read here, rather than landing afterwards with a project list that has never
        // heard of this project. Nothing below saves, so the gate is not asked for twice.
        ProjectProfile project;
        await _saveGate.WaitAsync();
        try
        {
            var settings = await _settingsService.GetAsync(SettingsKey, new RepositorySettingsCollection());

            // Checked against what is saved, not against the in-memory list, because this path runs
            // before anything is loaded. The screens check first and show the reason; reaching here with
            // a name already taken means something got past them.
            var refusal = ProjectNameRules.Validate(name, settings.Projects);
            if (refusal is not null)
                throw new InvalidOperationException(refusal);

            project = new ProjectProfile { Name = ProjectNameRules.Normalise(name) };
            settings.Projects.Add(project);

            // After the new project is added, so the migrated one gets a name the user did not
            // choose - the startup dialog validated against a legacy file's empty project list, so
            // "Default" is a name it lets through (B460).
            MigrateLegacyRepositories(settings);
            settings.ActiveProjectId = project.Id;

            await _settingsService.SetAsync(SettingsKey, settings);
        }
        finally
        {
            _saveGate.Release();
        }

        Info("RepositoryService", $"Created project '{name}' and made it active; nothing loaded");
        return project;
    }

    /// <summary>
    /// Adds a project to the in-memory list and saves it before returning. If the save fails the
    /// project is taken out again and the exception propagates, so memory and the settings file
    /// still agree.
    ///
    /// <para><b>The save is awaited (B447).</b> It used to be started and not awaited, capturing the
    /// active id at the time; the panel then switched to the new project, and the create's save
    /// landing after the switch's put the previous project back as the active one.</para>
    ///
    /// <para>This one requires the project list to be loaded already, and it writes the currently
    /// loaded repositories out as part of saving. Use
    /// <see cref="CreateAndSelectProjectAsync"/> where nothing has been loaded yet — at startup, in
    /// particular.</para>
    /// </summary>
    public async Task<ProjectProfile> CreateProjectAsync(string name)
    {
        ProjectProfile project;
        lock (_lock)
        {
            var refusal = ProjectNameRules.Validate(name, _projects);
            if (refusal is not null)
                throw new InvalidOperationException(refusal);

            project = new ProjectProfile { Name = ProjectNameRules.Normalise(name) };
            _projects.Add(project);
        }

        try
        {
            await SaveRepositorySettingsAsync();
        }
        catch
        {
            lock (_lock)
            {
                _projects.Remove(project);
            }
            throw;
        }
        return project;
    }

    /// <summary>
    /// Renames a project. Throws when the new name is already another project's.
    /// </summary>
    /// <remarks>
    /// A uniqueness rule that only creation enforces is not a uniqueness rule: the same two projects
    /// can be made indistinguishable by renaming one of them into the other. The project being
    /// renamed is excluded from the comparison, so confirming a rename that changes nothing, or only
    /// changes case, is allowed.
    ///
    /// <para><b>The save is awaited (B447)</b>: started and not awaited, it carried the active id of
    /// the moment, and landing after a following switch's save it restored the old one. If it fails
    /// the old name is put back and the exception propagates.</para>
    /// </remarks>
    public async Task RenameProjectAsync(string projectId, string newName)
    {
        ProjectProfile? project;
        string oldName;
        lock (_lock)
        {
            project = _projects.FirstOrDefault(p => p.Id == projectId);
            if (project == null)
                return;

            var refusal = ProjectNameRules.Validate(newName, _projects, ignoringProjectId: projectId);
            if (refusal is not null)
                throw new InvalidOperationException(refusal);

            oldName = project.Name;
            project.Name = ProjectNameRules.Normalise(newName);
        }

        try
        {
            await SaveRepositorySettingsAsync();
        }
        catch
        {
            lock (_lock)
            {
                project.Name = oldName;
            }
            throw;
        }
    }

    /// <remarks>
    /// <para><b>The active project is refused, and the save is awaited (B442).</b> This used to remove
    /// whichever project it was given and start a save it did not await. For the active project that
    /// save was taken while the active id still named it, so it wrote an active id naming no project;
    /// the caller's switch to another project then saved twice, and the unawaited save could land
    /// after both and put the deleted id back - or, if that switch threw, leave the service itself
    /// with an active project that did not exist. The panel has only ever offered to delete an
    /// inactive project, so refusing the active one here costs nothing and makes the dangling id
    /// impossible rather than unlikely. Awaiting the save means no later save can be overtaken by
    /// this one; if it fails the project is put back, so memory and the settings file still agree.</para>
    /// </remarks>
    public async Task<bool> DeleteProjectAsync(string projectId)
    {
        ProjectProfile? project;
        int index;
        lock (_lock)
        {
            if (_projects.Count <= 1)
                return false;

            index = _projects.FindIndex(p => p.Id == projectId);
            if (index < 0)
                return false;

            if (projectId == _activeProjectId)
            {
                Warn("RepositoryService", $"Project '{projectId}' is the active project and was not deleted");
                return false;
            }

            project = _projects[index];
            _projects.RemoveAt(index);
        }

        try
        {
            await SaveRepositorySettingsAsync();
        }
        catch
        {
            lock (_lock)
            {
                _projects.Insert(Math.Min(index, _projects.Count), project);
            }
            throw;
        }
        return true;
    }

    public async Task SwitchProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        LogProcessStart("RepositoryService", $"Switching to project: {projectId}");

        // Look the project up before anything is saved, cleared or changed (B440). This used to be
        // done after the repositories and the graph were cleared and the active id set to the one
        // asked for, so a switch to a missing project left nothing loaded, an active id naming no
        // project, and that id written at the next save. Returning without raising OnProjectChanged
        // is how the caller learns the switch did not happen (SettingsRepositories.SwitchToProjectAsync).
        ProjectProfile? project;
        lock (_lock)
        {
            project = _projects.FirstOrDefault(p => p.Id == projectId);
        }
        if (project == null)
        {
            Warn("RepositoryService", $"Project '{projectId}' was not found; the current project stays open");
            LogProcessEnd("RepositoryService", "Switching project - project not found");
            return;
        }

        // Save current project's state before switching
        await SaveRepositorySettingsAsync();

        // Unload all current repositories and clear the graph completely
        // Using ClearAllLibraries instead of per-library RemoveLibrary to ensure
        // FileNodes are also removed from the graph (RemoveLibrary only removes ModelNodes,
        // leaving orphan FileNodes that would cause SaveAllLibrariesWithFormattingAsync
        // to delete .mo files from the old project's directories)
        lock (_lock)
        {
            _repositories.Clear();
            _changedByReload.Clear();
        }

        _fileMonitoringService.StopAllMonitoring();
        _libraryDataService.ClearAllLibraries();
        RepositoryRemovedSinceProjectLoad = false;

        OnRepositoriesChanged?.Invoke();

        // Set active project
        _activeProjectId = projectId;

        Info("RepositoryService", $"Loading project '{project.Name}' with {project.Repositories.Count} repositories");

        // One announcement for the whole switch. Without this every library in the new project told
        // the tree separately, and each of those costs every open tree a working-copy status query
        // and a full rebuild on the UI thread — four minutes of queued work for a project holding a
        // tool's library folder, and everything after the switch waiting behind it.
        using var treeNotifications = _libraryDataService.SuppressTreeDataChanged();

        // Load the new project's repos
        foreach (var entry in project.Repositories)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            if (!entry.AutoLoad || !Directory.Exists(entry.LocalPath))
                continue;

            try
            {
                var result = await AddRepositoryAsync(
                    entry.LocalPath,
                    null,
                    entry.Name,
                    startMonitoring: false,
                    cancellationToken,
                    isReferenceOnly: entry.IsReferenceOnly);

                if (result.Success && result.Repository != null)
                {
                    lock (_lock)
                    {
                        result.Repository.Id = entry.Id;
                    }
                }
            }
            catch (Exception ex)
            {
                Error("RepositoryService", $"Exception while loading repository {entry.Name}", ex);
            }
        }

        // As at startup: the formatter runs once the switch has loaded, and asks first thing.
        StartWorkingCopyStatusQueries(cancellationToken);

        await LoadAllLibrariesAsync(cancellationToken);

        // Save with new active project
        await SaveRepositorySettingsAsync();

        OnProjectChanged?.Invoke(projectId);
        LogProcessEnd("RepositoryService", $"Switching to project: {projectId}");
    }

    public void StartMonitoringAllRepositories()
    {
        var started = 0;
        lock (_lock)
        {
            foreach (var repository in _repositories)
            {
                // Reference-only repositories are not watched — see AddRepositoryAsync.
                if (repository.IsReferenceOnly)
                    continue;
                _fileMonitoringService.SetRepositoryScope(repository.Id, repository.LocalPath);
                _fileMonitoringService.StartMonitoring(repository.Id, repository.VcsRootPath);
                started++;
            }
        }
        Info("RepositoryService", $"Started file monitoring for {started} repositories");
    }

    /// <inheritdoc/>
    public void SetReferenceOnly(string repositoryId, bool isReferenceOnly)
    {
        var repository = GetRepository(repositoryId);
        if (repository is null || repository.IsReferenceOnly == isReferenceOnly)
            return;

        lock (_lock)
            repository.IsReferenceOnly = isReferenceOnly;

        // Watched exactly when it is the user's own code - see AddRepositoryAsync.
        if (isReferenceOnly)
        {
            _fileMonitoringService.StopMonitoring(repository.Id);
        }
        else
        {
            _fileMonitoringService.SetRepositoryScope(repository.Id, repository.LocalPath);
            _fileMonitoringService.StartMonitoring(repository.Id, repository.VcsRootPath);
        }

        // Nothing kept for it while it was reference only is worth keeping now, in either direction.
        InvalidateWorkingCopyCache(repository.Id);
        OnRepositoriesChanged?.Invoke();
    }

    public void ClearAllRepositories()
    {
        List<Repository> repositoriesToClear;
        lock (_lock)
        {
            repositoriesToClear = _repositories.ToList();
            _repositories.Clear();
            _changedByReload.Clear();
        }

        // Stop all file monitoring
        _fileMonitoringService.StopAllMonitoring();

        // Unload all libraries from cleared repositories
        foreach (var repo in repositoriesToClear)
        {
            foreach (var libraryId in repo.LibraryIds)
            {
                _libraryDataService.RemoveLibrary(libraryId);
            }
        }

        OnRepositoriesChanged?.Invoke();

        SaveInBackground(nameof(ClearAllRepositories));
    }

    /// <summary>
    /// Starts a save the caller does not wait for, and logs it if it fails (B447).
    /// </summary>
    /// <remarks>
    /// For <see cref="RemoveRepository"/> and <see cref="ClearAllRepositories"/> only, whose callers
    /// are synchronous (a dialog's Cancel, a button's click) and whose effects - monitoring stopped,
    /// libraries unloaded - cannot be undone if the save fails, so a caller could do nothing with a
    /// failure but show it. Serialised saves (<see cref="SaveRepositorySettingsAsync"/>) are what stop
    /// one of these landing after a later save; the log is what stops a failure disappearing into an
    /// unobserved task.
    /// </remarks>
    private void SaveInBackground(string operation)
    {
        _ = SaveRepositorySettingsAsync().ContinueWith(
            t => Error("RepositoryService", $"Saving the project list after {operation} failed", t.Exception!.GetBaseException()),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Refreshes the revision info of every repository sharing this one's working copy - an
    /// operation on the checkout moves all of them (B301, B324).
    /// </summary>
    private async Task UpdateWorkingCopyRevisionInfoAsync(Repository repository)
    {
        foreach (var repo in GetRepositoriesSharingWorkingCopy(repository.Id))
            await UpdateRevisionInfoAsync(repo);
    }

    private async Task UpdateRevisionInfoAsync(Repository repository)
    {
        await Task.Run(() =>
        {
            IRevisionControlSystem? vcs = repository.VcsType switch
            {
                RepositoryVcsType.Git => _git,
                RepositoryVcsType.SVN => _svn,
                _ => null
            };

            if (vcs != null)
            {
                repository.CurrentRevision = vcs.GetCurrentRevision(repository.VcsRootPath);
                repository.CurrentBranch = repository.VcsType == RepositoryVcsType.SVN
                    ? _svn.GetCurrentBranch(repository.VcsRootPath, repository.StyleSettings?.SvnBranchDirectories)
                    : vcs.GetCurrentBranch(repository.VcsRootPath);

                // Only asked when there is no branch, which is the only time it has an answer.
                repository.DetachedHeadLabel = repository.CurrentBranch is null
                    ? vcs.GetDetachedHeadLabel(repository.VcsRootPath)
                    : null;

                // A stopped rebase detaches HEAD, so it too is only asked for on no branch (B382).
                repository.RebaseInProgress = repository.CurrentBranch is null
                    ? vcs.GetRebaseInProgress(repository.VcsRootPath)
                    : null;

                if (repository.CurrentRevision != null)
                {
                    repository.RevisionDescription = vcs.GetRevisionDescription(
                        repository.VcsRootPath,
                        repository.CurrentRevision);
                }
            }
        });
    }

    public List<VcsLogEntry> GetLogEntries(string repositoryId, VcsLogOptions? options = null)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null || repository.VcsType == RepositoryVcsType.Local)
        {
            return new List<VcsLogEntry>();
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        if (repository.VcsType == RepositoryVcsType.SVN)
            return _svn.GetLogEntries(repository.VcsRootPath, options, repository.StyleSettings?.SvnBranchDirectories);

        return vcs.GetLogEntries(repository.VcsRootPath, options);
    }

    public List<VcsChangedFile> GetChangedFiles(string repositoryId, string revision)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null || repository.VcsType == RepositoryVcsType.Local)
        {
            return new List<VcsChangedFile>();
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        return vcs.GetChangedFiles(repository.VcsRootPath, revision);
    }

    public async Task<VcsUpdateResult> UpdateRepositoryAsync(string repositoryId, CancellationToken cancellationToken = default)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
        {
            return new VcsUpdateResult
            {
                Success = false,
                ErrorMessage = "Repository not found."
            };
        }

        if (repository.VcsType == RepositoryVcsType.Local)
        {
            return new VcsUpdateResult
            {
                Success = true,
                HasChanges = false,
                NewRevision = null
            };
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        var result = await Task.Run(() => vcs.UpdateToLatest(repository.VcsRootPath), cancellationToken);

        // Update the revision info of every repository in the working copy, which all moved (B301).
        if (result.Success && result.HasChanges)
        {
            foreach (var repo in GetRepositoriesWithVcsRoot(repository.VcsRootPath))
                await UpdateRevisionInfoAsync(repo);
            OnRepositoriesChanged?.Invoke();
        }

        return result;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para><b>One query per repository at a time, shared by everyone who asks while it runs</b>
    /// (B293). Every caller that missed the cache used to start its own, and after a VCS operation
    /// they all miss it at once: the reload raises an event per library, each open tree answers with
    /// a status query, and the baseline refresh adds its own. On MSL, after Format All and a revert
    /// had rewritten every file, that was 55 LibGit2Sharp status scans of one working copy running
    /// together - one of them on the UI thread - and the window froze for two and a half minutes. A
    /// single scan took under a third of a second.</para>
    ///
    /// <para><b>A caller only joins a query started since the last invalidation.</b> One that
    /// began before it may have read the working copy before the change it was told about, so an
    /// invalidation makes the next caller start afresh - and only that one; the rest join it. For
    /// the same reason a query's answer is cached only if nothing was invalidated while it ran.</para>
    ///
    /// <para><b>One per working copy, not per repository</b> (B330). The query is of the checkout,
    /// so two libraries checked out in one tree asked the same question twice, at once - and for Git
    /// each slow status is followed by an index refresh that takes <c>index.lock</c>, so the two
    /// raced for it. The cache, the query in flight and the invalidations are all keyed by
    /// <see cref="WorkingCopyKey"/>.</para>
    /// </remarks>
    public List<VcsWorkingCopyFile> GetWorkingCopyChanges(string repositoryId)
    {
        TaskCompletionSource<List<VcsWorkingCopyFile>>? owned = null;
        Task<List<VcsWorkingCopyFile>>? joined = null;
        long generation;

        // Worked out before the cache lock is taken: it takes the repository list's own lock.
        var key = WorkingCopyKey(repositoryId);

        lock (_workingCopyCacheLock)
        {
            if (_workingCopyCache.TryGetValue(key, out var cached)
                && Environment.TickCount64 - cached.Ticks < WorkingCopyCacheLifetimeMs)
                return cached.Changes;

            generation = WorkingCopyGeneration(key);
            if (_workingCopyQueries.TryGetValue(key, out var inFlight) && inFlight.Generation == generation)
            {
                joined = inFlight.Query;
            }
            else
            {
                // Asynchronous continuations, so nothing waiting on this runs on the owner's thread
                // before the owner has finished with its own answer.
                owned =new TaskCompletionSource<List<VcsWorkingCopyFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
                _workingCopyQueries[key] = (owned.Task, generation);
            }
        }

        // Waited for outside the lock: the owner takes it again to publish its answer, and waiting
        // while holding it was a deadlock the first version of this had.
        if (owned == null)
            return joined!.GetAwaiter().GetResult();

        try
        {
            var repository = GetRepository(repositoryId);
            var changes = repository == null || repository.VcsType == RepositoryVcsType.Local
                ? new List<VcsWorkingCopyFile>()
                : QueryWorkingCopy(repository);

            lock (_workingCopyCacheLock)
            {
                if (WorkingCopyGeneration(key) == generation)
                    _workingCopyCache[key] = (changes, Environment.TickCount64);
            }

            owned.SetResult(changes);
            return changes;
        }
        catch (Exception ex)
        {
            owned.SetException(ex);
            throw;
        }
        finally
        {
            lock (_workingCopyCacheLock)
            {
                if (_workingCopyQueries.TryGetValue(key, out var current) && current.Query == owned.Task)
                    _workingCopyQueries.Remove(key);
            }
        }
    }

    /// <summary>How many times this working copy's status has been invalidated. Read and changed
    /// only under <see cref="_workingCopyCacheLock"/>.</summary>
    private long WorkingCopyGeneration(string key) =>
        _allWorkingCopiesGeneration + _workingCopyGenerations.GetValueOrDefault(key);

    /// <summary>
    /// What a repository's working-copy status is cached and shared under: its checkout, for a
    /// repository under version control, so every library in one tree shares one answer (B330). A
    /// local repository, or one no longer known, is its own.
    /// </summary>
    /// <remarks>
    /// Case-insensitive, as <see cref="GetRepositoriesSharingWorkingCopy"/> matches roots.
    /// </remarks>
    private string WorkingCopyKey(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        return repository == null || repository.VcsType == RepositoryVcsType.Local || string.IsNullOrEmpty(repository.VcsRootPath)
            ? $"repository:{repositoryId}"
            : $"{repository.VcsType}:{repository.VcsRootPath.ToUpperInvariant()}";
    }

    /// <inheritdoc/>
    public void InvalidateWorkingCopyCache(string? repositoryId = null)
    {
        var key = repositoryId == null ? null : WorkingCopyKey(repositoryId);
        lock (_workingCopyCacheLock)
        {
            if (key != null)
            {
                _workingCopyCache.Remove(key);
                _workingCopyGenerations[key] = _workingCopyGenerations.GetValueOrDefault(key) + 1;
            }
            else
            {
                _workingCopyCache.Clear();
                _allWorkingCopiesGeneration++;
            }
        }

        // Anything that invalidates this cache is saying the working copy's VCS status may have
        // moved — a commit, a revert, an update, a file changing on disk. Announcing it lets the
        // things derived from that status follow along instead of each caller having to remember
        // them. A commit is the case that showed this was missing: it changes no file content, so
        // nothing else fires, and the baseline classification silently kept the pre-commit answer.
        OnWorkingCopyStatusChanged?.Invoke(repositoryId);
    }

    /// <inheritdoc/>
    public event Action<string?>? OnWorkingCopyStatusChanged;

    public List<VcsBranchInfo> GetBranches(string repositoryId, bool includeRemote = false)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null || repository.VcsType == RepositoryVcsType.Local)
        {
            return new List<VcsBranchInfo>();
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        if (repository.VcsType == RepositoryVcsType.SVN)
            return _svn.GetBranches(repository.VcsRootPath, includeRemote, repository.StyleSettings?.SvnBranchDirectories);

        return vcs.GetBranches(repository.VcsRootPath, includeRemote);
    }

    public async Task<VcsCommitResult> CommitAsync(string repositoryId, string message, IEnumerable<string>? filesToCommit = null, IProgress<string>? progress = null)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
        {
            return new VcsCommitResult
            {
                Success = false,
                ErrorMessage = "Repository not found."
            };
        }

        if (repository.VcsType == RepositoryVcsType.Local)
        {
            return new VcsCommitResult
            {
                Success = false,
                ErrorMessage = "Cannot commit to a local directory without version control."
            };
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        var result = await Task.Run(() => vcs.Commit(repository.VcsRootPath, message, filesToCommit, progress));

        // Every repository in the working copy is now at the new revision, not only this one (B324).
        if (result.Success)
        {
            await UpdateWorkingCopyRevisionInfoAsync(repository);
            OnRepositoriesChanged?.Invoke();
        }

        return result;
    }

    public async Task<VcsOperationResult> RevertFilesAsync(string repositoryId, IEnumerable<string> filesToRevert)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
        {
            return new VcsOperationResult
            {
                Success = false,
                ErrorMessage = "Repository not found."
            };
        }

        if (repository.VcsType == RepositoryVcsType.Local)
        {
            return new VcsOperationResult
            {
                Success = false,
                ErrorMessage = "Cannot revert files in a local directory without version control."
            };
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        var result = await Task.Run(() => vcs.RevertFiles(repository.VcsRootPath, filesToRevert));

        // Update revision info only — the caller (LibraryBrowser) reloads only the specific
        // reverted .mo files via LibraryDataService.ReloadFileAsync, which is far cheaper than
        // RefreshRepositoryAsync (which reloads every library from scratch).
        // Pending file monitor changes are intentionally left intact so OnVcsFilesChanged can
        // do targeted formatting and analysis instead of falling back to re-analysing everything.
        if (result.Success)
        {
            await UpdateRevisionInfoAsync(repository);
            OnRepositoriesChanged?.Invoke();
        }

        return result;
    }

    public async Task<VcsOperationResult> SwitchBranchAsync(string repositoryId, string branchName)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
        {
            return new VcsOperationResult
            {
                Success = false,
                ErrorMessage = "Repository not found."
            };
        }

        if (repository.VcsType == RepositoryVcsType.Local)
        {
            return new VcsOperationResult
            {
                Success = false,
                ErrorMessage = "Cannot switch branches in a local directory without version control."
            };
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        var result = await Task.Run(() => vcs.SwitchBranch(repository.VcsRootPath, branchName));

        // Refresh all repositories that share this VCS root (they all switched branches)
        if (result.Success)
        {
            foreach (var repo in GetRepositoriesWithVcsRoot(repository.VcsRootPath))
            {
                await UpdateRevisionInfoAsync(repo);
                await RefreshRepositoryAsync(repo.Id);
            }
            OnRepositoriesChanged?.Invoke();
        }

        return result;
    }

    public async Task<VcsOperationResult> CreateBranchAsync(string repositoryId, string branchName, bool switchToBranch = true)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
        {
            return new VcsOperationResult
            {
                Success = false,
                ErrorMessage = "Repository not found."
            };
        }

        if (repository.VcsType == RepositoryVcsType.Local)
        {
            return new VcsOperationResult
            {
                Success = false,
                ErrorMessage = "Cannot create branches in a local directory without version control."
            };
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        var result = repository.VcsType == RepositoryVcsType.SVN
            ? await Task.Run(() => _svn.CreateBranch(repository.VcsRootPath, branchName, switchToBranch, repository.StyleSettings?.SvnBranchDirectories))
            : await Task.Run(() => vcs.CreateBranch(repository.VcsRootPath, branchName, switchToBranch));

        // A switch moves the whole working copy, so every repository in it is now on the new branch.
        // Refreshing only this one left a sibling library's CurrentBranch naming the old branch,
        // which is what its Push and Force Push then pushed (B324).
        if (result.Success && switchToBranch)
        {
            await UpdateWorkingCopyRevisionInfoAsync(repository);
            OnRepositoriesChanged?.Invoke();
        }

        return result;
    }

    public string? GetFileContentAtRevision(string repositoryId, string filePath, string? revision = null)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
        {
            return null;
        }

        if (repository.VcsType == RepositoryVcsType.Local)
        {
            // For local directories, just read the current file
            var fullPath = Path.Combine(repository.LocalPath, filePath);
            return File.Exists(fullPath) ? ModelicaFileEncoding.ReadAllTextOnly(fullPath) : null;
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        // Decoded here, through the same funnel a file on disk goes through. The VCS layer hands
        // back what was stored because it knows nothing about Modelica (B264).
        return VcsFileText.Decode(vcs.GetFileBytesAtRevision(repository.VcsRootPath, filePath, revision));
    }

    public string? GetPreviousRevision(string repositoryId, string revision)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null || string.IsNullOrWhiteSpace(revision))
            return null;

        // A local directory has no history, so nothing came before anything.
        IRevisionControlSystem? vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => null
        };

        return vcs?.GetPreviousRevision(repository.VcsRootPath, revision);
    }

    /// <inheritdoc/>
    public int CountCommitsOnNoBranch(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        return repository?.VcsType == RepositoryVcsType.Git
            ? _git.CountCommitsOnNoBranch(repository.VcsRootPath)
            : 0;
    }

    /// <inheritdoc/>
    public async Task<VcsRebaseInProgress?> GetRebaseInProgressAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository?.VcsType != RepositoryVcsType.Git)
            return null;

        var rebase = await Task.Run(() => _git.GetRebaseInProgress(repository.VcsRootPath));
        foreach (var each in GetRepositoriesWithVcsRoot(repository.VcsRootPath))
            each.RebaseInProgress = rebase;
        return rebase;
    }

    public async Task<VcsOperationResult> CheckoutRevisionAsync(string repositoryId, string revision, CancellationToken cancellationToken = default)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
        {
            return new VcsOperationResult { Success = false, ErrorMessage = "Repository not found." };
        }

        if (repository.VcsType == RepositoryVcsType.Local)
        {
            return new VcsOperationResult { Success = false, ErrorMessage = "Cannot checkout a revision in a local directory without version control." };
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        var success = await Task.Run(() => vcs.CheckoutRevision(repository.VcsRootPath, revision, repository.VcsRootPath), cancellationToken);

        if (success)
        {
            // Refresh all repositories that share this VCS root
            foreach (var repo in GetRepositoriesWithVcsRoot(repository.VcsRootPath))
                await UpdateRevisionInfoAsync(repo);
            OnRepositoriesChanged?.Invoke();
            return new VcsOperationResult { Success = true };
        }

        return new VcsOperationResult { Success = false, ErrorMessage = $"Failed to checkout revision {revision}." };
    }

    public async Task<VcsMergeResult> MergeBranchAsync(string repositoryId, string sourceBranch)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
        {
            return new VcsMergeResult
            {
                Success = false,
                ErrorMessage = "Repository not found."
            };
        }

        if (repository.VcsType == RepositoryVcsType.Local)
        {
            return new VcsMergeResult
            {
                Success = false,
                ErrorMessage = "Cannot merge branches in a local directory without version control."
            };
        }

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        var result = await Task.Run(() => vcs.MergeBranch(repository.VcsRootPath, sourceBranch));

        // Refresh all repositories that share this VCS root (merge affects the full working copy)
        if (result.Success || result.HasConflicts)
        {
            foreach (var repo in GetRepositoriesWithVcsRoot(repository.VcsRootPath))
                await UpdateRevisionInfoAsync(repo);
            OnRepositoriesChanged?.Invoke();
        }

        return result;
    }

    public async Task<VcsOperationResult> CleanWorkspaceAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return new VcsOperationResult { Success = false, ErrorMessage = "Repository not found." };

        if (repository.VcsType == RepositoryVcsType.Local)
            return new VcsOperationResult { Success = false, ErrorMessage = "Clean workspace is not supported for local directories." };

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        var success = await Task.Run(() => vcs.CleanWorkspace(repository.VcsRootPath));
        return new VcsOperationResult
        {
            Success = success,
            ErrorMessage = success ? null : "Failed to clean working copy."
        };
    }

    public async Task<VcsOperationResult> ResolveConflictAsync(string repositoryId, string filePath, ConflictResolutionChoice choice)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return new VcsOperationResult { Success = false, ErrorMessage = "Repository not found." };

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        return await Task.Run(() => vcs.ResolveConflict(repository.VcsRootPath, filePath, choice));
    }

    public async Task<VcsOperationResult> PushAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return new VcsOperationResult { Success = false, ErrorMessage = "Repository not found." };

        if (repository.VcsType == RepositoryVcsType.Local)
            return new VcsOperationResult { Success = false, ErrorMessage = "Push is not supported for local directories." };

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        // No branch named: the push acts on the branch HEAD is on at the moment it runs. The stored
        // CurrentBranch can be stale - a sibling library switched the checkout, or another tool did -
        // and git pushes the branch it is given, not HEAD (B324).
        var result = await Task.Run(() => vcs.Push(repository.VcsRootPath));
        if (result.Success)
            await UpdateWorkingCopyRevisionInfoAsync(repository);
        return result;
    }

    public async Task<(string? ours, string? theirs)> GetConflictVersionsAsync(string repositoryId, string filePath)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return (null, null);

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        // Decoded here rather than in RevisionControl, which returns what was stored because it
        // knows nothing about Modelica and should not start now (B240).
        var (ours, theirs) = await Task.Run(() => vcs.GetConflictVersions(repository.VcsRootPath, filePath));
        return (VcsFileText.Decode(ours), VcsFileText.Decode(theirs));
    }

    public async Task<VcsMergeResult> RebaseAsync(string repositoryId, string targetBranch)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return new VcsMergeResult { ErrorMessage = "Repository not found." };

        if (repository.VcsType != RepositoryVcsType.Git)
            return new VcsMergeResult { ErrorMessage = "Rebase is only supported for Git repositories." };

        return await Task.Run(() => _git.Rebase(repository.VcsRootPath, targetBranch));
    }

    public async Task<VcsMergeResult> ContinueRebaseAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return new VcsMergeResult { ErrorMessage = "Repository not found." };

        return await Task.Run(() => _git.ContinueRebase(repository.VcsRootPath));
    }

    public async Task<VcsOperationResult> AbortRebaseAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return new VcsOperationResult { ErrorMessage = "Repository not found." };

        var result = await Task.Run(() => _git.AbortRebase(repository.VcsRootPath));
        if (result.Success)
        {
            foreach (var repo in GetRepositoriesWithVcsRoot(repository.VcsRootPath))
                await UpdateRevisionInfoAsync(repo);
        }
        return result;
    }

    public async Task<VcsOperationResult> ForcePushAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null)
            return new VcsOperationResult { ErrorMessage = "Repository not found." };

        if (repository.VcsType == RepositoryVcsType.Local)
            return new VcsOperationResult { ErrorMessage = "Push is not supported for local directories." };

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        // HEAD's branch, never the stored name: a force push of a stale name rewinds the remote's copy
        // of a branch this checkout is no longer on, and the lease passes against a fresh fetch (B324).
        var result = await Task.Run(() => vcs.ForcePush(repository.VcsRootPath));
        if (result.Success)
            await UpdateWorkingCopyRevisionInfoAsync(repository);
        return result;
    }

    public async Task<bool> IsBranchPushedAsync(string repositoryId)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null || repository.VcsType == RepositoryVcsType.Local)
            return false;

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        return await Task.Run(() => vcs.IsBranchPushed(repository.VcsRootPath));
    }

    public async Task<string?> GetPullRequestUrlAsync(string repositoryId, string? baseBranch = null)
    {
        var repository = GetRepository(repositoryId);
        if (repository == null || repository.VcsType == RepositoryVcsType.Local)
            return null;

        IRevisionControlSystem vcs = repository.VcsType switch
        {
            RepositoryVcsType.Git => _git,
            RepositoryVcsType.SVN => _svn,
            _ => throw new InvalidOperationException("Unsupported VCS type")
        };

        return await Task.Run(() => vcs.GetPullRequestUrl(repository.VcsRootPath, baseBranch));
    }
}
