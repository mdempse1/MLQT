using System.Reflection;
using System.ComponentModel;
using ModelContextProtocol.Server;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services.Checking;
using MLQT.Services.DataTypes;
using ModelicaParser.Helpers;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Tools;

/// <summary>
/// External-resource queries: files and directories referenced by models via loadResource,
/// modelica:// URIs, Bitmap, and external-function annotations. Requires mlqt_dependencies to
/// have been run (it populates the resource graph and validation warnings).
/// </summary>
[Obfuscation]
public sealed class ResourceTools
{
    private const int MaxWarningLimit = 1000;

    private readonly ILibraryDataService _libraries;
    private readonly IExternalResourceService _resources;
    private readonly SessionState _session;
    private readonly IRepositoryService? _repositories;

    public ResourceTools(
        ILibraryDataService libraries,
        IExternalResourceService resources,
        SessionState session,
        IRepositoryService? repositories = null)
    {
        _libraries = libraries;
        _resources = resources;
        _session = session;
        _repositories = repositories;
    }

    internal object GetClassResources(
        string classId)
    {
        if (_libraries.GetModelById(classId) is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (!_session.ResourcesAnalyzed)
            return ToolDiagnostics.NotAnalyzed(_libraries, "listing a class's external resources");

        var resources = _resources.GetResourcesForModel(classId).Select(ToDto).ToList();
        return new ClassResourcesResult(classId, _session.ResourcesAnalyzed, resources.Count, resources);
    }

    internal object FindResourceUsages(
        string resolvedFilePath)
    {
        if (string.IsNullOrWhiteSpace(resolvedFilePath))
            return new ToolError("resolvedFilePath must be a non-empty path.");
        if (!_session.ResourcesAnalyzed)
            return ToolDiagnostics.NotAnalyzed(_libraries, "looking up which classes reference a resource");

        var models = _resources.GetModelsReferencingResource(resolvedFilePath);
        return new ResourceUsagesResult(resolvedFilePath, _session.ResourcesAnalyzed, models.Count, models);
    }

    internal object GetResourceWarnings(
        int limit = 25,
        int offset = 0) => ResourceWarningsOf(null, null, limit, offset);

    /// <summary>
    /// The resource warnings of what <c>mlqt_check</c> was given: one class and everything inside it, one
    /// library, or with neither every library of the user's (<see cref="ReferenceOnlyScope.UsersLibraries"/>).
    /// A reference or read-only library, or a class of one, is refused as the other checks refuse it
    /// (<see cref="CheckScope"/>). This listed every warning loaded whatever the target, so naming a
    /// reference library was answered with the whole session's warnings.
    /// </summary>
    internal object ResourceWarningsOf(string? classId = null, string? libraryId = null, int limit = 25, int offset = 0)
    {
        var (scope, refused) = Scope(classId, libraryId);
        if (refused is not null)
            return refused;
        if (!_session.ResourcesAnalyzed)
            return ToolDiagnostics.NotAnalyzed(_libraries, "listing external-resource warnings");

        limit = Math.Clamp(limit, 1, MaxWarningLimit);
        offset = Math.Max(offset, 0);

        var all = _resources.GetWarnings().Where(w => scope!.Contains(w.ModelId)).ToList();
        var page = all.Skip(offset).Take(limit)
            .Select(w => new ResourceWarningDto(w.ModelId, w.ResourcePath, WireNames.Of(w.WarningType), w.Message))
            .ToList();

        return new ResourceWarningsResult(all.Count, _session.ResourcesAnalyzed, offset, page.Count, page);
    }

    /// <summary>
    /// What a resources check covers, or why it is refused; asked before the analysis runs, so a refusal
    /// costs nothing.
    /// </summary>
    internal (HashSet<string>? Scope, ToolError? Refused) Scope(string? classId, string? libraryId)
    {
        if (classId is not null && libraryId is not null)
            return (null, new ToolError("Give classId or libraryId, not both."));

        if (classId is not null)
        {
            if (_libraries.GetModelById(classId) is null)
                return (null, ToolDiagnostics.ClassNotFound(_libraries, classId));
            if (CheckScope.RefuseClass(_libraries, _repositories, classId) is { } notTheUsers)
                return (null, notTheUsers);
            return (_libraries.GetAllModels().Where(m => ModelicaName.IsInSubtree(m.Id, classId))
                .Select(m => m.Id).ToHashSet(StringComparer.Ordinal), null);
        }

        if (ToolDiagnostics.RequireLibrary(_libraries, "listing external-resource warnings") is { } noLib)
            return (null, noLib);

        if (libraryId is not null)
        {
            var (library, error) = EntityResolver.ResolveLibrary(_libraries, libraryId);
            if (error is not null)
                return (null, error);
            if (CheckScope.RefuseLibrary(library!, _repositories) is { } notTheUsers)
                return (null, notTheUsers);
            return (library!.ModelIds.ToHashSet(StringComparer.Ordinal), null);
        }

        var users = ReferenceOnlyScope.UsersLibraries(_libraries, _repositories);
        if (users.Count == 0)
            return (null, ToolDiagnostics.NoUsersLibrary("check"));
        return (users.SelectMany(l => l.ModelIds).ToHashSet(StringComparer.Ordinal), null);
    }

    private static ResourceRefDto ToDto(ExternalResourceReference r) => new(
        r.ModelId, r.RawPath, r.ResolvedPath, WireNames.Of(r.ReferenceType), r.ParameterName,
        r.IsAbsolutePath, r.FileExists, r.IsImageFile, r.IsDirectory);
}
