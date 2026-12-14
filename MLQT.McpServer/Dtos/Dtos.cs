namespace MLQT.McpServer.Dtos;

/// <summary>Trimmed, serialization-friendly projections of the MLQT domain types.
/// These deliberately omit UI-only fields (icon SVG, VCS status flags, MudBlazor tree data,
/// force-directed layout coordinates) so tool output stays compact and stable.</summary>

public sealed record LibrarySummary(
    string Id,
    string Name,
    string SourceType,
    string SourcePath,
    int ModelCount,
    int TopLevelModelCount,
    string? RepositoryId,
    string? Revision,
    // Libraries this one declares it depends on (from its `uses(...)` annotation), with the version it was
    // written against. Load these too (they are NOT loaded automatically) so type references resolve and
    // the views / validation / connector checks work across the whole model. Empty if none are declared.
    IReadOnlyList<LibraryDependency> Dependencies,
    // The library's version, from its read-only source or its top-level package's annotation. Null if unknown.
    string? Version,
    // Null for a library read from source. Otherwise why it is read-only - "RecoveredFromDocumentation"
    // (an encrypted library rebuilt from its help files) or "Supplied" (classes a host supplied that are
    // not the vendor's source): its classes answer every query and can never be edited.
    string? ReadOnlySource,
    // When it was loaded (UTC), so that a library this conversation did not load - one an earlier
    // conversation or another task using this server loaded - can be told apart (B505).
    string? LoadedAt = null,
    // How it came in: "explicit" when a caller named it (or its repository, or a host supplied it),
    // "search" when mlqt_load found it for a uses annotation. A search never replaces an explicit
    // library, and an explicit load replaces a searched one (B513).
    string? Origin = null);

/// <summary>A dependency a library declares via its <c>uses</c> annotation, e.g. Modelica 4.0.0.</summary>
public sealed record LibraryDependency(string Name, string? Version);

/// <param name="FormatsWrites">Whether an edit in this repository - mlqt_edit_class, or a move with
/// mlqt_refactor_class - is written formatted with its rules: its settings' ApplyFormattingRules. When
/// false, an edit is left as you wrote it: call mlqt_format on the class, or its library, when you have
/// finished. mlqt_write_class formats every class it writes either way.</param>
public sealed record RepositorySummary(
    string Id,
    string Name,
    string VcsType,
    string LocalPath,
    string VcsRootPath,
    string? CurrentBranch,
    string? CurrentRevision,
    bool IsLoaded,
    int LibraryCount,
    bool FormatsWrites = false);

public sealed record DiscoveredLibrarySummary(
    string LibraryName,
    string RelativePath,
    string FullPath);

/// <param name="FormatsWrites">As <see cref="RepositorySummary.FormatsWrites"/>; null when the
/// repository did not load.</param>
public sealed record LoadRepositoryResult(
    bool Success,
    string? RepositoryId,
    string? Name,
    string? VcsType,
    string? ErrorMessage,
    IReadOnlyList<DiscoveredLibrarySummary> DiscoveredLibraries,
    IReadOnlyList<LibrarySummary> LoadedLibraries,
    IReadOnlyList<string> Warnings,
    bool? FormatsWrites = null);

/// <summary>What <c>mlqt_session</c>'s reload returns: what scope was re-read from disk.</summary>
/// <param name="NotReloaded">Loaded libraries the reload left as they were: those a host supplied
/// from memory, which have nothing on disk to re-read.</param>
/// <param name="Replaced">Loaded libraries another copy took the place of in the reload - a supplied
/// library retired by readable source the reload found, say - as <c>mlqt_load</c> lists them. Null when
/// none was.</param>
public sealed record ReloadResult(
    string Scope,
    IReadOnlyList<string> ReloadedLibraries,
    int AffectedModelCount,
    string? Note,
    IReadOnlyList<string>? NotReloaded = null,
    IReadOnlyList<ReplacedLibraryItem>? Replaced = null);

/// <summary>Result of mlqt_create_library: the new top-level library's name, on-disk path and whether it was
/// loaded into the session (with its id), and the repository whose style settings it takes.</summary>
/// <param name="RepositoryPath">The repository the library is created in: the folder it was created in, which
/// holds the <c>.mlqt/settings.json</c> its checks and formatting use.</param>
/// <param name="RepositoryId">The repository's id, once it is registered in the session; null when the library
/// was not loaded, or only previewed.</param>
/// <param name="SettingsPath">The repository's <c>.mlqt/settings.json</c>.</param>
/// <param name="SettingsCreated">True when there was no settings file and one holding the default settings
/// was written (or, with preview, would be).</param>
/// <param name="FormatsWrites">As <see cref="RepositorySummary.FormatsWrites"/>, for the settings the library
/// takes.</param>
public sealed record CreateLibraryResult(
    string Name,
    string Path,
    string? LibraryId,
    bool Loaded,
    bool PreviewOnly,
    string? PackageContent,
    string? RepositoryPath = null,
    string? RepositoryId = null,
    string? SettingsPath = null,
    bool SettingsCreated = false,
    bool FormatsWrites = false,
    string? Note = null);

public sealed record ClassInfo(
    string Id,
    string Name,
    string ClassType,
    bool IsPartial,
    bool IsPackage,
    string? ElementPrefix,
    string? ParentModelName,
    bool IsNested,
    string? FilePath,
    int StartLine,
    int StopLine,
    string? Version,
    IReadOnlyDictionary<string, string>? Uses,
    bool HasExperimentAnnotation,
    bool CanBeStoredStandalone,
    bool HasParserErrors,
    bool HasFatalParseFailure,
    bool? Writable,
    bool RecoveredFromDocumentation = false,
    // Null for a class read from source; otherwise why it is read-only: "RecoveredFromDocumentation"
    // or "Supplied" (a class a host supplied that is not the vendor's source, read in full).
    string? ReadOnlySource = null);

public sealed record ClassSourceResult(
    string Id,
    string ClassType,
    bool AnnotationsIncluded,
    string Source,
    // Set when the annotation strip cut lines, so the text's numbering is not the class's; null when
    // none was cut and the numbers match.
    string? Note = null);

public sealed record ClassListItem(
    string Id,
    string Name,
    string ClassType,
    string? ParentModelName);

public sealed record ClassListResult(
    int Total,
    int Offset,
    int Count,
    IReadOnlyList<ClassListItem> Items,
    // Set when the reply's character budget, not the limit, ended the page.
    string? Note = null);

/// <summary>A search hit enriched with the class's description and a short documentation snippet, so the
/// caller can judge relevance (e.g. "use this for kinematic loops") without a follow-up call per result.</summary>
public sealed record ClassSearchItem(
    string Id,
    string Name,
    string ClassType,
    string? ParentModelName,
    string? Description,
    string? DocSnippet);

public sealed record ClassSearchResult(
    int Total,
    int Count,
    IReadOnlyList<ClassSearchItem> Items,
    int Offset = 0,
    // Set when the reply's character budget, not the limit, ended the page.
    string? Note = null);

public sealed record PackageTreeNode(
    string Id,
    string Name,
    string ClassType,
    int ChildCount,
    IReadOnlyList<PackageTreeNode>? Children);

/// <summary>What <c>mlqt_browse</c> returns. <see cref="Count"/> is every class in <see cref="Tree"/>, and
/// stays at or below maxNodes, and within the reply's size limit, bar the starting classes, which are always listed. When <see cref="Truncated"/>,
/// <see cref="Note"/> names the packages left unexpanded, so the caller knows where to browse next.</summary>
public sealed record PackageTreeResult(
    int Count,
    bool Truncated,
    string? Note,
    IReadOnlyList<PackageTreeNode> Tree);

/// <summary>Uniform error payload returned by tools when a request cannot be satisfied
/// (e.g. no library loaded, class id not found). Tools return this instead of throwing so the
/// consuming agent gets an actionable message rather than a transport-level error.</summary>
public sealed record ToolError(string Error);

/// <summary>What <c>mlqt_session</c>'s unload returns.</summary>
public sealed record UnloadLibraryResult(bool Success, string UnloadedLibraryId, string Name);

/// <summary>What a reset unloaded, the libraries a host supplied that it kept, and how many repositories it
/// removed.</summary>
public sealed record SessionResetResult(IReadOnlyList<string> Unloaded, IReadOnlyList<string> Kept, int RepositoriesRemoved);

/// <summary>What <c>mlqt_dependencies</c> returns: the classes referencing one resource.</summary>
public sealed record ResourceUsagesResult(string ResolvedFilePath, bool ResourcesAnalyzed, int Count, IReadOnlyList<string> Models);

/// <summary>What <c>mlqt_get_guidance</c> returns.</summary>
public sealed record GuidanceResult(string Topic, string Guidance, IReadOnlyList<string> AvailableTopics);
