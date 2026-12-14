using System.Reflection;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using ModelicaGraph;
using ModelicaGraph.Analysis;
using ModelicaGraph.DataTypes;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;
using ModelicaParser.Visitors;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Tools;

/// <summary>
/// Editing tools that change the source of loaded classes: replace one class's body in place
/// (mlqt_write_class) or rename a class and every reference to it (mlqt_refactor_class's rename). Both write the
/// affected .mo file(s), reload them, and (when analysis has run) refresh the dependency graph.
/// mlqt_refactor_class's rename is precise — it rewrites only the exact identifier tokens that resolve to the class
/// (via the shared reference locator), not textual matches.
/// </summary>
[Obfuscation]
public sealed class EditTools
{
    private static readonly Regex IdentifierRegex = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly ILibraryDataService _libraries;
    private readonly IRepositoryService? _repositories;
    private readonly IExternalResourceService _resources;
    private readonly SessionState _session;

    public EditTools(ILibraryDataService libraries, IExternalResourceService resources, SessionState session,
        IRepositoryService? repositories = null)
    {
        _libraries = libraries;
        _repositories = repositories;
        _resources = resources;
        _session = session;
    }

    internal async Task<object> UpdateClassSource(
        string classId,
        string newSource,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "update this class") is { } readOnlyClass)
            return readOnlyClass;

        if (string.IsNullOrWhiteSpace(newSource))
            return new ToolError("new_source must be a non-empty, complete Modelica class definition.");

        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (node.IsParseFailurePlaceholder)
            return new ToolError($"Class '{classId}' failed to parse; its source range is unknown and cannot be updated.");

        var (models, errors) = ModelicaParserHelper.ExtractModelsWithErrors(newSource);
        if (errors.Count > 0)
            return new ToolError(
                $"new_source has {errors.Count} syntax error(s): {DescribeErrors(errors)}. Provide one " +
                "complete, valid class definition (e.g. 'model X ... end X;').");

        var topLevel = models.Where(m => !m.IsNested).ToList();
        if (topLevel.Count != 1)
            return new ToolError(
                $"new_source must define exactly ONE top-level class; found {topLevel.Count}. Update one class at a time.");
        if (!string.Equals(topLevel[0].Name, node.Name, StringComparison.Ordinal))
            return new ToolError(
                $"new_source renames the class from '{node.Name}' to '{topLevel[0].Name}'. Replacing a class keeps " +
                "its name - to rename it (updating references too) use mlqt_refactor_class's rename. Keep the " +
                "class name the same here.");

        var ctx = ModelFilePersistence.ResolveFileOwner(_libraries, classId);
        if (ctx is null)
            return new ToolError($"Could not locate the source file for '{classId}'.");

        if (DuplicateDeclarations.Introduced(_libraries, classId, node.Definition.ModelicaCode ?? string.Empty, newSource) is { } twice)
            return new ToolError($"new_source is refused: {twice}. Nothing was changed.");

        var owner = ctx.FileOwner;
        var ownerCode = owner.Definition.ModelicaCode ?? string.Empty;

        string newOwnerCode;
        if (node.Id == owner.Id)
        {
            newOwnerCode = newSource;
        }
        else
        {
            var oldClassCode = node.Definition.ModelicaCode ?? string.Empty;
            if (CountOccurrences(ownerCode, oldClassCode) != 1)
                return new ToolError(
                    "Could not uniquely locate the class within its file (its cached source may be stale). " +
                    "Reload the library and retry.");
            newOwnerCode = ReplaceFirst(ownerCode, oldClassCode, newSource);
        }

        var fileContent = EditFormatting.Apply(_libraries, _session, owner.Id, owner.Id, owner.ContainingFileId,
            WithinClause.Ensure(newOwnerCode, owner.ParentModelName, owner.FileText), owner.ParentModelName);

        // Whether the file would come out different, as it would be written. A preview said false
        // whatever it held, and a write said true though the text was what the file already held - so
        // neither told a caller whether the class had changed.
        var onDisk = File.Exists(ctx.FilePath) ? await ModelicaFileEncoding.ReadAllTextOnlyAsync(ctx.FilePath) : null;
        var changed = onDisk is null || ModelicaFileEncoding.ForFileText(onDisk, fileContent) != onDisk;

        if (preview)
            return new UpdateClassSourceResult(classId, ctx.FilePath, PreviewOnly: true, Changed: changed, 0, fileContent);

        if (FileWritability.RequireWritable(_libraries, ctx.FilePath, "update this class") is { } readOnly)
            return readOnly;

        await ModelicaFileEncoding.WriteAllTextAsync(ctx.FilePath, fileContent);
        var affected = await _libraries.ReloadFileAsync(ctx.FilePath);
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);

        return new UpdateClassSourceResult(classId, ctx.FilePath, PreviewOnly: false, Changed: changed, affected.Count, null);
    }

    internal async Task<object> CreateClass(
        string parentId,
        string source,
        bool? standalone = null,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, parentId, "create a class here") is { } readOnlyClass)
            return readOnlyClass;

        if (string.IsNullOrWhiteSpace(source))
            return new ToolError("source must be a complete Modelica class definition.");
        if (WithinClause.Has(source))
            return new ToolError("Provide just the class definition, without a 'within' clause (parentId says where it goes).");

        var (models, errors) = ModelicaParserHelper.ExtractModelsWithErrors(source);
        if (errors.Count > 0)
            return new ToolError($"source has {errors.Count} syntax error(s): {DescribeErrors(errors)}. Provide one complete, valid class.");
        var topLevel = models.Where(m => !m.IsNested).ToList();
        if (topLevel.Count != 1)
            return new ToolError($"source must define exactly ONE top-level class; found {topLevel.Count}.");

        var className = topLevel[0].Name;
        if (string.IsNullOrEmpty(className) || !IdentifierRegex.IsMatch(className))
            return new ToolError($"The class name '{className}' is not a valid Modelica identifier.");

        var parent = _libraries.GetModelById(parentId);
        if (parent is null)
            return ToolDiagnostics.ClassNotFound(_libraries, parentId);

        var newId = $"{parentId}.{className}";
        if (_libraries.GetModelById(newId) is not null)
            return new ToolError($"A class '{newId}' already exists. Use mlqt_write_class with replace=true to replace it, or choose another name.");

        var ctx = ModelFilePersistence.ResolveFileOwner(_libraries, parentId);
        if (ctx is null)
            return new ToolError($"Could not locate the source file for parent '{parentId}'.");

        var parentIsDirectoryPackage =
            ctx.FileOwner.Id == parentId &&
            string.Equals(Path.GetFileName(ctx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase);
        var standaloneAble = !StartsWithElementPrefix(source);

        bool useStandalone;
        if (standalone == true)
        {
            if (!parentIsDirectoryPackage)
                return new ToolError($"Parent '{parentId}' is not a directory package, so a standalone file cannot be created under it. Use standalone=false to nest it, or omit standalone.");
            if (!standaloneAble)
                return new ToolError("A class with a replaceable/redeclare/inner/outer prefix cannot be stored standalone; use standalone=false.");
            useStandalone = true;
        }
        else if (standalone == false)
        {
            useStandalone = false;
        }
        else
        {
            useStandalone = parentIsDirectoryPackage && standaloneAble;
        }

        // A package stored standalone becomes a directory package (its own folder + package.mo) rather than
        // a single .mo file, so classes added to it can in turn be stored one-per-file all the way down.
        var isPackage = string.Equals(topLevel[0].ClassType, "package", StringComparison.Ordinal);
        var packageMembers = isPackage
            ? models.Where(m => m.IsNested && string.Equals(m.ParentModelName, className, StringComparison.Ordinal))
                    .Select(m => m.Name).ToList()
            : new List<string>();

        return useStandalone
            ? await CreateStandaloneAsync(newId, className, source, ctx.FilePath, isPackage, packageMembers, preview)
            : await CreateNestedAsync(newId, className, source, parent, ctx, parentIsDirectoryPackage, preview);
    }

    private async Task<object> CreateStandaloneAsync(
        string newId, string className, string source, string packageMoPath, bool isPackage,
        IReadOnlyList<string> packageMembers, bool preview)
    {
        var dir = Path.GetDirectoryName(packageMoPath)!;
        var parentId = ModelicaName.EnclosingPackageOf(newId);

        // newId decides where the class lands, so the file's clause names its parent — replacing any
        // the caller sent with the source rather than adding a second one beside it.
        var content = EditFormatting.Apply(_libraries, _session, parentId, newId, existingFileId: null,
            WithinClause.Set(source.TrimEnd(), parentId) + "\n", parentId);

        if (isPackage)
            return await CreateStandalonePackageAsync(newId, className, content, dir, packageMoPath, packageMembers, preview);

        var newFilePath = Path.Combine(dir, className + ".mo");
        if (File.Exists(newFilePath))
            return new ToolError($"A file already exists at '{newFilePath}'.");

        if (preview)
            return new CreateClassResult(newId, newFilePath, "standalone", PreviewOnly: true, Created: false, content);

        if (FileWritability.PreflightWritable(_libraries, new[] { newFilePath }, $"create class '{newId}'") is { } readOnly)
            return readOnly;

        await ModelicaFileEncoding.WriteAllTextAsync(newFilePath, content);
        var listedIn = AppendToPackageOrder(dir, className);
        var affected = await _libraries.ReloadFileAsync(newFilePath);
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);
        return new CreateClassResult(newId, newFilePath, "standalone", PreviewOnly: false, Created: true, null, listedIn);
    }

    // Create a sub-package as a directory package: <parentDir>/<Name>/package.mo (+ its own package.order),
    // registered in the parent's package.order. This keeps the one-class-per-file structure recursive.
    private async Task<object> CreateStandalonePackageAsync(
        string newId, string className, string content, string parentDir, string parentPackageMoPath,
        IReadOnlyList<string> packageMembers, bool preview)
    {
        var packageDir = Path.Combine(parentDir, className);
        var newPackageMo = Path.Combine(packageDir, "package.mo");
        if (Directory.Exists(packageDir))
            return new ToolError($"A directory already exists at '{packageDir}'.");

        if (preview)
            return new CreateClassResult(newId, newPackageMo, "directory-package", PreviewOnly: true, Created: false, content);

        // The new package.mo lives in a not-yet-created folder, so writability is judged from the parent's
        // package.mo (whether we can write into the parent directory at all). That file is not written,
        // so whether it changed on disk since it was read is no reason to refuse.
        if (FileWritability.PreflightWritable(libraries: null, new[] { parentPackageMoPath }, $"create package '{newId}'") is { } readOnly)
            return readOnly;

        Directory.CreateDirectory(packageDir);
        await ModelicaFileEncoding.WriteAllTextAsync(newPackageMo, content);
        await ModelicaFileEncoding.WriteAllTextAsync(Path.Combine(packageDir, "package.order"),
            packageMembers.Count > 0 ? string.Join("\n", packageMembers) + "\n" : string.Empty);
        var listedIn = AppendToPackageOrder(parentDir, className); // register the package in its parent's package.order
        var affected = await _libraries.ReloadFileAsync(newPackageMo);
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);
        return new CreateClassResult(newId, newPackageMo, "directory-package", PreviewOnly: false, Created: true, null, listedIn);
    }

    private async Task<object> CreateNestedAsync(
        string newId, string className, string source, ModelNode parent,
        ModelFilePersistence.FileOwnerContext ctx, bool parentIsDirectoryPackage, bool preview)
    {
        var parentCode = parent.Definition.ModelicaCode ?? string.Empty;
        var inserted = InsertNestedClass(parentCode, parent.Name, source);
        if (inserted is null)
            return new ToolError($"Could not find the end of parent class '{parent.Id}' to insert into.");

        string newOwnerCode;
        if (parent.Id == ctx.FileOwner.Id)
        {
            newOwnerCode = inserted;
        }
        else
        {
            var ownerCode = ctx.FileOwner.Definition.ModelicaCode ?? string.Empty;
            if (CountOccurrences(ownerCode, parentCode) != 1)
                return new ToolError("Could not uniquely locate the parent within its file (cached source may be stale). Reload the library and retry.");
            newOwnerCode = ReplaceFirst(ownerCode, parentCode, inserted);
        }

        var fileContent = WithinClause.Ensure(newOwnerCode, ctx.FileOwner.ParentModelName, ctx.FileOwner.FileText);

        var (_, errs) = ModelicaParserHelper.ParseWithErrors(fileContent);
        if (errs.Count > 0)
            return new ToolError($"Inserting the class would make '{ctx.FilePath}' unparseable ({DescribeErrors(errs)}). Nothing was written.");

        fileContent = EditFormatting.Apply(_libraries, _session, ctx.FileOwner.Id, ctx.FileOwner.Id,
            ctx.FileOwner.ContainingFileId, fileContent, ctx.FileOwner.ParentModelName);

        if (preview)
            return new CreateClassResult(newId, ctx.FilePath, "nested", PreviewOnly: true, Created: false, fileContent);

        if (FileWritability.RequireWritable(_libraries, ctx.FilePath, $"create class '{newId}'") is { } readOnly)
            return readOnly;

        await ModelicaFileEncoding.WriteAllTextAsync(ctx.FilePath, fileContent);
        var listedIn = parentIsDirectoryPackage ? AppendToPackageOrder(Path.GetDirectoryName(ctx.FilePath)!, className) : null;
        var affected = await _libraries.ReloadFileAsync(ctx.FilePath);
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);
        return new CreateClassResult(newId, ctx.FilePath, "nested", PreviewOnly: false, Created: true, null, listedIn);
    }

    internal async Task<object> DeleteClass(
        string classId,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "delete this class") is { } readOnlyClass)
            return readOnlyClass;

        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);

        var ctx = ModelFilePersistence.ResolveFileOwner(_libraries, classId);
        if (ctx is null)
            return new ToolError($"Could not locate the source file for '{classId}'.");

        var isFileOwner = ctx.FileOwner.Id == classId;
        if (isFileOwner && string.Equals(Path.GetFileName(ctx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase))
            return await DeleteDirectoryPackageAsync(classId, node, ctx, preview);

        var graph = _libraries.CombinedGraph;
        var depsChecked = _session.DependenciesAnalyzed;
        var dangling = depsChecked
            ? graph.GetModelUsedBy(classId).Select(m => m.Id).OrderBy(x => x, StringComparer.Ordinal).ToList()
            : new List<string>();
        var note = depsChecked
            ? (dangling.Count > 0
                ? $"{dangling.Count} class(es) still reference '{classId}' and will not resolve after deletion — update or remove them."
                : null)
            : "Dependencies were not analyzed, so references to this class were not checked. Run mlqt_dependencies first to see what would break.";

        string storage;
        string? newOwnerContent = null;
        if (isFileOwner)
        {
            storage = "standalone-file";
        }
        else
        {
            storage = "nested";
            var ownerCode = ctx.FileOwner.Definition.ModelicaCode ?? string.Empty;
            var classCode = node.Definition.ModelicaCode ?? string.Empty;
            if (string.IsNullOrEmpty(classCode) || CountOccurrences(ownerCode, classCode) != 1)
                return new ToolError("Could not uniquely locate the class within its file (cached source may be stale). Reload the library and retry.");
            var content = WithinClause.Ensure(CollapseBlankLines(ReplaceFirst(ownerCode, classCode, "")), ctx.FileOwner.ParentModelName, ctx.FileOwner.FileText);
            var (_, errs) = ModelicaParserHelper.ParseWithErrors(content);
            if (errs.Count > 0)
                return new ToolError($"Removing the class would make '{ctx.FilePath}' unparseable ({DescribeErrors(errs)}). Nothing was deleted.");
            newOwnerContent = content;
        }

        if (preview)
            return new DeleteClassResult(classId, ctx.FilePath, storage, PreviewOnly: true, Deleted: false, depsChecked, dangling, note);

        if (FileWritability.RequireWritable(_libraries, ctx.FilePath, $"delete class '{classId}'") is { } readOnly)
            return readOnly;

        List<string> affected;
        if (isFileOwner)
        {
            File.Delete(ctx.FilePath);
            RemoveFromPackageOrder(Path.GetDirectoryName(ctx.FilePath)!, node.Name);
            affected = await _libraries.ReloadFileAsync(ctx.FilePath);
        }
        else
        {
            await ModelicaFileEncoding.WriteAllTextAsync(ctx.FilePath, newOwnerContent!);
            if (string.Equals(Path.GetFileName(ctx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase))
                RemoveFromPackageOrder(Path.GetDirectoryName(ctx.FilePath)!, node.Name);
            affected = await _libraries.ReloadFileAsync(ctx.FilePath);
        }
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);

        return new DeleteClassResult(classId, ctx.FilePath, storage, PreviewOnly: false, Deleted: true, depsChecked, dangling, note);
    }

    internal async Task<object> MoveClass(
        string classId,
        string newParentId,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "move this class") is { } readOnlyClass)
            return readOnlyClass;
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, newParentId, "move a class into this package") is { } readOnlyTarget)
            return readOnlyTarget;

        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (node.IsParseFailurePlaceholder)
            return new ToolError($"Class '{classId}' failed to parse and cannot be moved.");
        if (_libraries.GetModelById(newParentId) is null)
            return ToolDiagnostics.ClassNotFound(_libraries, newParentId);

        var oldLeaf = node.Name;
        if (string.Equals(newParentId, node.ParentModelName, StringComparison.Ordinal))
            return new ToolError($"'{classId}' is already a child of '{newParentId}'.");
        if (ModelicaName.IsInSubtree(newParentId, classId))
            return new ToolError("A class cannot be moved into itself or one of its own descendants.");

        var newId = $"{newParentId}.{oldLeaf}";
        if (_libraries.GetModelById(newId) is not null)
            return new ToolError($"A class '{newId}' already exists at the destination. Choose a different parent or rename first.");

        if (!_session.DependenciesAnalyzed)
            return ToolDiagnostics.NotAnalyzed(_libraries, "moving a class (references are re-qualified via the dependency graph)");

        var graph = _libraries.CombinedGraph;
        var srcCtx = ModelFilePersistence.ResolveFileOwner(_libraries, classId);
        var tgtCtx = ModelFilePersistence.ResolveFileOwner(_libraries, newParentId);
        if (srcCtx is null || tgtCtx is null)
            return new ToolError("Could not locate the source or destination file.");
        if (srcCtx.FileOwner.Id == classId &&
            string.Equals(Path.GetFileName(srcCtx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase))
            return await MoveDirectoryPackageAsync(classId, node, newParentId, newId, srcCtx, preview);

        // Old -> new id map for the class and all its descendants (their ids all change with the move).
        var descendants = _libraries.GetAllModels().Select(m => m.Id)
            .Where(id => ModelicaName.IsInSubtree(id, classId))
            .ToList();
        var targetSet = new HashSet<string>(descendants, StringComparer.Ordinal);
        string MapId(string oldId) => newId + oldId[classId.Length..];

        // Files whose references to the class (or its descendants) must be re-qualified.
        var fileIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in descendants)
            foreach (var dep in graph.GetModelUsedBy(d))
                if (dep.ContainingFileId is not null)
                    fileIds.Add(dep.ContainingFileId);
        if (node.ContainingFileId is not null) fileIds.Add(node.ContainingFileId);
        if (tgtCtx.FileOwner.ContainingFileId is not null) fileIds.Add(tgtCtx.FileOwner.ContainingFileId);

        var refPaths = fileIds
            .Select(id => graph.GetNode<FileNode>(id)?.FilePath)
            .Where(p => !string.IsNullOrEmpty(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        // Plan the re-qualification (replace each reference's whole dotted name with the mapped new id).
        var requalified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var requalCount = 0;
        var shared = new ReferenceLocator.Shared();
        var fullNames = NameCapture.ForFullNames(graph, TopLevelOf(newId));
        var blocked = new List<string>();
        foreach (var path in refPaths)
        {
            // Normalize line endings to match the parse-tree offsets (ParseWithErrors normalizes internally),
            // so span-based reference edits align even when the file on disk uses CRLF.
            var text = ModelicaParserHelper.NormalizeLineEndings(await ModelicaFileEncoding.ReadAllTextOnlyAsync(path));
            var (tree, _) = ModelicaParserHelper.ParseWithErrors(text);
            var locator = new ReferenceLocator(graph, targetSet, shared);
            locator.Visit(tree);
            var edits = RequalifyingEdits(locator.Sites, MapId, classId);
            blocked.AddRange(FullNameProblems(locator.Sites, path, fullNames, classId, newId));
            if (edits.Count == 0)
                continue;

            requalified[path] = ApplyReplacements(text, edits);
            requalCount += edits.Count;
        }

        if (blocked.Count > 0)
            return FullNameRefusal($"Moving '{classId}' to '{newId}'", newId, blocked);

        var allWritePaths = new HashSet<string>(requalified.Keys, StringComparer.OrdinalIgnoreCase)
        {
            srcCtx.FilePath, tgtCtx.FilePath
        };

        if (preview)
        {
            var pv = $"Would move '{classId}' -> '{newId}', re-qualifying {requalCount} reference(s) across " +
                     $"{requalified.Count} file(s). References inside the moved class to former siblings are " +
                     "not re-qualified and will be reported after the move.";
            return new MoveClassResult(classId, newId, srcCtx.FileOwner.Id == classId ? "standalone" : "nested",
                PreviewOnly: true, Moved: false, requalCount, requalified.Count, Array.Empty<string>(), pv);
        }

        // The files whose references are rewritten are composed from disk; only the class's own file and
        // its target are composed from the graph, so only they are refused for an outside change.
        if (ReadOnlyClassGuard.RefuseReferenceFiles(_libraries, _repositories, allWritePaths, $"move '{classId}'") is { } reference)
            return reference;
        if (FileWritability.PreflightWritable(libraries: null, allWritePaths, $"move '{classId}'") is { } readOnly)
            return readOnly;
        if (FileWritability.PreflightWritable(_libraries, [srcCtx.FilePath, tgtCtx.FilePath], $"move '{classId}'") is { } stale)
            return stale;

        // 1) Write + reload the re-qualified referencing files (the class itself still exists as oldId).
        var touched = new List<string>();
        foreach (var (path, content) in requalified)
        {
            await ModelicaFileEncoding.WriteAllTextAsync(path, content);
            touched.AddRange(await _libraries.ReloadFileAsync(path));
        }

        // 2) Relocate storage: take the (now re-qualified) class code, remove it from the source, and
        //    place it under the new parent.
        var moved = _libraries.GetModelById(classId) ?? node;
        var classCode = moved.Definition.ModelicaCode ?? string.Empty;
        // Its file's header goes with it if it headed one (B445); a nested class has none.
        var fileText = srcCtx.FileOwner.Id == classId ? moved.FileText : null;
        var srcCtx2 = ModelFilePersistence.ResolveFileOwner(_libraries, classId) ?? srcCtx;

        var removeResult = await RemoveClassStorageAsync(moved, srcCtx2);
        if (removeResult is ToolError removeErr)
            return removeErr;
        touched.AddRange((List<string>)removeResult);

        var tgtCtx2 = ModelFilePersistence.ResolveFileOwner(_libraries, newParentId) ?? tgtCtx;
        var addResult = await AddClassStorageAsync(newParentId, oldLeaf, classCode, tgtCtx2, fileText, descendants);
        if (addResult is ToolError addErr)
            return addErr;
        touched.AddRange((List<string>)addResult);

        await GraphRefresh.RefreshAfterEditAsync(touched, _libraries, _resources, _session);

        var brokenAfter = ProbeUnresolvedReferences(_libraries.GetModelById(newId));
        var storageKind = srcCtx.FileOwner.Id == classId ? "standalone" : "nested";
        var note = brokenAfter.Count > 0
            ? $"Moved. {brokenAfter.Count} reference(s) inside the moved class no longer resolve (they pointed " +
              "to former siblings) — re-qualify them manually. Verify with a model checker."
            : "Moved and references re-qualified. Verify with a model checker.";
        return new MoveClassResult(classId, newId, storageKind, PreviewOnly: false, Moved: true,
            requalCount, allWritePaths.Count, brokenAfter, note);
    }

    // Move a whole directory package under a new parent (a directory package): re-qualify references to
    // its subtree, rewrite the moved files' within clauses, relocate the folder, and update both
    // package.orders. The leaf name is unchanged, so no declaration rename.
    private async Task<object> MoveDirectoryPackageAsync(
        string classId, ModelNode node, string newParentId, string newId,
        ModelFilePersistence.FileOwnerContext ctx, bool preview)
    {
        var oldLeaf = node.Name;
        var oldParent = node.ParentModelName;
        if (string.IsNullOrEmpty(oldParent))
            return new ToolError("Moving a top-level package is not supported. Rename it or restructure manually.");

        var tgtCtx = ModelFilePersistence.ResolveFileOwner(_libraries, newParentId);
        if (tgtCtx is null || tgtCtx.FileOwner.Id != newParentId ||
            !string.Equals(Path.GetFileName(tgtCtx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase))
            return new ToolError($"Destination '{newParentId}' must be a directory package to hold a moved package directory.");

        var graph = _libraries.CombinedGraph;
        var dir = Path.GetDirectoryName(ctx.FilePath)!;
        var oldParentDir = Path.GetDirectoryName(dir)!;
        var newParentDir = Path.GetDirectoryName(tgtCtx.FilePath)!;
        var newDir = Path.Combine(newParentDir, oldLeaf);
        if (Directory.Exists(newDir))
            return new ToolError($"A directory '{newDir}' already exists at the destination.");

        var descendants = Descendants(classId);
        var targetSet = new HashSet<string>(descendants, StringComparer.Ordinal);
        string MapId(string oldId) => newId + oldId[classId.Length..];
        var subtreeFiles = new HashSet<string>(SubtreeFilePaths(descendants), StringComparer.OrdinalIgnoreCase);

        var refPaths = new HashSet<string>(subtreeFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var d in descendants)
            foreach (var dep in graph.GetModelUsedBy(d))
            {
                var p = dep.ContainingFileId is null ? null : graph.GetNode<FileNode>(dep.ContainingFileId)?.FilePath;
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    refPaths.Add(p);
            }

        var changed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var requalCount = 0;
        var shared = new ReferenceLocator.Shared();
        var fullNames = NameCapture.ForFullNames(graph, TopLevelOf(newId));
        var blocked = new List<string>();
        foreach (var path in refPaths)
        {
            // Normalize line endings to match the parse-tree offsets (ParseWithErrors normalizes internally),
            // so span-based reference edits align even when the file on disk uses CRLF.
            var text = ModelicaParserHelper.NormalizeLineEndings(await ModelicaFileEncoding.ReadAllTextOnlyAsync(path));
            var (tree, _) = ModelicaParserHelper.ParseWithErrors(text);
            var locator = new ReferenceLocator(graph, targetSet, shared);
            locator.Visit(tree);
            var edits = RequalifyingEdits(locator.Sites, MapId, classId);
            blocked.AddRange(FullNameProblems(locator.Sites, path, fullNames, classId, newId));
            if (edits.Count > 0)
            {
                text = ApplyReplacements(text, edits);
                requalCount += edits.Count;
            }
            // Rewriting the oldParent prefix fixes both the package.mo's own 'within oldParent;' and every
            // descendant's 'within oldParent.leaf...;' (which becomes newParent.leaf... = newId...).
            if (subtreeFiles.Contains(path))
                text = RewriteWithinPrefix(text, oldParent, newParentId);
            changed[path] = text;
        }

        foreach (var (path, content) in changed)
        {
            var (_, errs) = ModelicaParserHelper.ParseWithErrors(content);
            if (errs.Count > 0)
                return new ToolError($"Moving would leave '{path}' unparseable ({DescribeErrors(errs)}). Nothing was changed.");
        }

        if (blocked.Count > 0)
            return FullNameRefusal($"Moving '{classId}' to '{newId}'", newId, blocked);

        var note = $"Moved package directory {Quoted(oldLeaf)} from '{oldParent}' to '{newParentId}', re-qualifying " +
                   $"{requalCount} reference(s). Verify with a model checker.";
        if (preview)
            return new MoveClassResult(classId, newId, "directory-package", PreviewOnly: true, Moved: false,
                requalCount, changed.Count, Array.Empty<string>(), note);

        if (ReadOnlyClassGuard.RefuseReferenceFiles(_libraries, _repositories, changed.Keys, $"move package '{classId}'") is { } reference)
            return reference;
        if (FileWritability.PreflightWritable(libraries: null, changed.Keys, $"move package '{classId}'") is { } readOnly)
            return readOnly;

        Directory.Move(dir, newDir);

        var oldPaths = new List<string>();
        var newPaths = new List<string>();
        foreach (var (path, content) in changed)
        {
            var target = subtreeFiles.Contains(path) ? newDir + path[dir.Length..] : path;
            await ModelicaFileEncoding.WriteAllTextAsync(target, content);
            if (subtreeFiles.Contains(path)) { oldPaths.Add(path); newPaths.Add(target); }
            else newPaths.Add(path);
        }

        RemoveFromPackageOrder(oldParentDir, oldLeaf);
        AppendToPackageOrder(newParentDir, oldLeaf);

        var affected = new List<string>();
        foreach (var p in oldPaths) affected.AddRange(await _libraries.ReloadFileAsync(p));
        foreach (var p in newPaths) affected.AddRange(await _libraries.ReloadFileAsync(p));
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);

        return new MoveClassResult(classId, newId, "directory-package", PreviewOnly: false, Moved: true,
            requalCount, changed.Count, Array.Empty<string>(), note);
    }

    // Rename a whole directory package: re-qualify references to it and its subtree, rewrite the descendant
    // files' within clauses and the package's declaration, rename the folder, and update package.order.
    private async Task<object> RenameDirectoryPackageAsync(
        string classId, string newId, string oldLeaf, string newLeaf,
        ModelFilePersistence.FileOwnerContext ctx, bool preview)
    {
        var graph = _libraries.CombinedGraph;
        var dir = Path.GetDirectoryName(ctx.FilePath)!;
        var parentDir = Path.GetDirectoryName(dir)!;
        var newDir = Path.Combine(parentDir, newLeaf);
        if (Directory.Exists(newDir))
            return new ToolError($"A directory '{newDir}' already exists. Choose a different name.");

        var descendants = Descendants(classId);
        var targetSet = new HashSet<string>(descendants, StringComparer.Ordinal);
        string MapId(string oldId) => newId + oldId[classId.Length..];
        var subtreeFiles = new HashSet<string>(SubtreeFilePaths(descendants), StringComparer.OrdinalIgnoreCase);

        // Every file that references the subtree (external + internal), by file id -> path.
        var refPaths = new HashSet<string>(subtreeFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var d in descendants)
            foreach (var dep in graph.GetModelUsedBy(d))
            {
                var p = dep.ContainingFileId is null ? null : graph.GetNode<FileNode>(dep.ContainingFileId)?.FilePath;
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    refPaths.Add(p);
            }

        // Build the new content of every changed file: re-qualify references, then (for subtree files)
        // rewrite the within clause, and for the package's own package.mo rename the declaration.
        var changed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var requalCount = 0;
        var shared = new ReferenceLocator.Shared();
        var fullNames = NameCapture.ForFullNames(graph, TopLevelOf(newId));
        var blocked = new List<string>();
        foreach (var path in refPaths)
        {
            // Normalize line endings to match the parse-tree offsets (ParseWithErrors normalizes internally),
            // so span-based reference edits align even when the file on disk uses CRLF.
            var text = ModelicaParserHelper.NormalizeLineEndings(await ModelicaFileEncoding.ReadAllTextOnlyAsync(path));
            var (tree, _) = ModelicaParserHelper.ParseWithErrors(text);
            var locator = new ReferenceLocator(graph, targetSet, shared);
            locator.Visit(tree);
            var edits = RequalifyingEdits(locator.Sites, MapId, classId);
            blocked.AddRange(FullNameProblems(locator.Sites, path, fullNames, classId, newId));
            if (edits.Count > 0)
            {
                text = ApplyReplacements(text, edits);
                requalCount += edits.Count;
            }

            if (subtreeFiles.Contains(path))
            {
                text = RewriteWithinPrefix(text, classId, newId);
                if (string.Equals(path, ctx.FilePath, StringComparison.OrdinalIgnoreCase))
                    text = RenameDefinitionTokens(text, classId, newLeaf, graph);
            }

            changed[path] = text;
        }

        // Parse-check every result before touching disk.
        foreach (var (path, content) in changed)
        {
            var (_, errs) = ModelicaParserHelper.ParseWithErrors(content);
            if (errs.Count > 0)
                return new ToolError($"Renaming would leave '{path}' unparseable ({DescribeErrors(errs)}). Nothing was changed.");
        }

        if (blocked.Count > 0)
            return FullNameRefusal($"Renaming '{classId}' to '{newId}'", newId, blocked);

        var note = $"Renamed the package directory '{Path.GetFileName(dir)}' -> '{newLeaf}' and re-qualified " +
                   $"{requalCount} reference(s). Verify with a model checker.";
        if (preview)
        {
            var previews = changed.Select(kv => new RenameFileChange(kv.Key, 0, kv.Value)).ToList();
            // Changed says what the rename would do, as every preview's does: the directory always moves.
            return new RenameClassResult(classId, newId, PreviewOnly: true, Changed: true, changed.Count, requalCount, previews, note);
        }

        if (ReadOnlyClassGuard.RefuseReferenceFiles(_libraries, _repositories, changed.Keys, $"rename package '{classId}'") is { } reference)
            return reference;
        if (FileWritability.PreflightWritable(libraries: null, changed.Keys, $"rename package '{classId}'") is { } readOnly)
            return readOnly;

        Directory.Move(dir, newDir);

        // Write each file's new content (subtree files now live under newDir).
        var oldPaths = new List<string>();
        var newPaths = new List<string>();
        foreach (var (path, content) in changed)
        {
            var target = subtreeFiles.Contains(path) ? newDir + path[dir.Length..] : path;
            await ModelicaFileEncoding.WriteAllTextAsync(target, content);
            if (subtreeFiles.Contains(path)) { oldPaths.Add(path); newPaths.Add(target); }
            else newPaths.Add(path);
        }

        RenameInPackageOrder(parentDir, oldLeaf, newLeaf);

        var affected = new List<string>();
        foreach (var p in oldPaths) affected.AddRange(await _libraries.ReloadFileAsync(p)); // gone -> remove old ids
        foreach (var p in newPaths) affected.AddRange(await _libraries.ReloadFileAsync(p)); // add/update
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);

        var changes = changed.Keys.Select(p => new RenameFileChange(p, 0, null)).ToList();
        return new RenameClassResult(classId, newId, PreviewOnly: false, Changed: true, changed.Count, requalCount, changes, note);
    }

    // Rewrite the leading 'within <name>;' clause: if <name> is oldPrefix or under it, swap that prefix.
    private static string RewriteWithinPrefix(string text, string oldPrefix, string newPrefix)
    {
        var m = Regex.Match(text, @"within\s+([A-Za-z_][A-Za-z0-9_.]*)\s*;");
        if (!m.Success)
            return text;
        var name = m.Groups[1].Value;
        if (ModelicaName.ReRoot(name, oldPrefix, newPrefix) is not { } replacement)
            return text;
        var g = m.Groups[1];
        return text[..g.Index] + replacement + text[(g.Index + name.Length)..];
    }

    private static string TopLevelOf(string id) => ModelicaName.RootLibraryOf(id);

    // A class name in quotes for a message - unless it is a quoted identifier, which has its own.
    private static string Quoted(string name) => name.StartsWith('\'') ? name : $"'{name}'";

    /// <summary>
    /// Whether <paramref name="site"/> still means its class, as written, once <paramref name="movedId"/>
    /// and everything inside it has moved - in which case a re-qualifying edit leaves it alone.
    /// </summary>
    /// <remarks>
    /// <para>Each segment of the reference names a class. One that does not move, or moves along with
    /// the class it is declared in, is still found the same way. One that moves away from the class it
    /// is declared in - the moved class itself, seen from outside - is not, unless an import clause
    /// brought it in: that clause names the moved class and is re-qualified with it.</para>
    /// <para>So <c>Medium.State</c> under a base's replaceable <c>Medium</c> is left as written when
    /// the base moves (its extends clause is re-qualified, and the full name would fix it to the
    /// base's default, undoing every <c>redeclare</c>), but <c>Params p</c> in a model extending
    /// <c>PartialPlant</c> is re-qualified when <c>PartialPlant.Params</c> moves out of it - left as
    /// written, it named a class that no longer existed. And <c>Widget w</c> under <c>import
    /// Root.Src.Widget;</c> is left as it is, where re-qualifying it refused every move into an
    /// encapsulated class that imports what it uses.</para>
    /// <para>One helper, so the three operations that re-qualify cannot disagree about it.</para>
    /// </remarks>
    private static bool StillMeansItsClass(ReferenceSite site, string movedId)
    {
        if (site.SegmentIds.Count == 0)
            return false;
        for (var i = 0; i < site.SegmentIds.Count; i++)
        {
            var id = site.SegmentIds[i];
            if (!ModelicaName.IsInSubtree(id, movedId)
                || ModelicaName.IsInSubtree(ModelicaName.EnclosingPackageOf(id), movedId))
                continue;
            if (i == 0 && site.FirstSegmentBinding is NameBinding.Import or NameBinding.AliasImport)
                continue;
            return false;
        }
        return true;
    }

    /// <summary>
    /// The sites among <paramref name="sites"/> where the full name a re-qualifying edit writes would
    /// not mean its target - described for a refusal - from <see cref="NameCapture.ForFullNames"/>.
    /// </summary>
    /// <remarks>
    /// A move writes <c>Root.Dst.Widget</c>, which is looked up from where it is written like any
    /// name: if that class declares something called <c>Root</c>, that is what it means, and inside
    /// an <c>encapsulated</c> class it means nothing at all. Skipped are the sites no edit touches
    /// (<see cref="StillMeansItsClass"/>), an import clause's name, which is always looked up from
    /// the top, and a global name, whose leading dot the edit keeps. A reference inside the moving
    /// class is looked up from where it is going, not where it was.
    /// </remarks>
    private static IEnumerable<string> FullNameProblems(
        IEnumerable<ReferenceSite> sites, string path, NameCapture fullNames, string movedId, string newId)
        => sites
            .Where(s => !StillMeansItsClass(s, movedId) && !s.InImport && !s.Text.StartsWith('.') && s.ScopeId.Length > 0)
            .Select(s => fullNames.FullNameProblemAt(
                    ModelicaName.ReRoot(s.ScopeId, movedId, newId) ?? s.ScopeId,
                    id => ModelicaName.ReRoot(id, newId, movedId) ?? id) is { } problem
                ? $"line {s.Line} of {Path.GetFileName(path)}, in {s.ScopeId}: {problem}"
                : null)
            .OfType<string>();

    private static ToolError FullNameRefusal(string operation, string newId, List<string> blocked)
    {
        var sites = blocked.Distinct().ToList();
        return new ToolError(
            $"{operation} is refused: {sites.Count} reference(s) would be written as '{newId}' (or a name " +
            $"below it), which would not mean it where they are written: " +
            string.Join("; ", sites.Take(10)) + (sites.Count > 10 ? "; ..." : "") +
            ". Nothing was changed. Rename the conflicting element, or add an import, first.");
    }

    /// <summary>
    /// The edits that re-qualify a moved class's references: each site's whole dotted name replaced by
    /// its target's new id - except a site that still means its class as written
    /// (<see cref="StillMeansItsClass"/>).
    /// </summary>
    private static List<(int StartIndex, int StopIndex, string Replacement)> RequalifyingEdits(
        IEnumerable<ReferenceSite> sites, Func<string, string> mapId, string movedId)
        => [.. sites.Where(s => !StillMeansItsClass(s, movedId)).Select(s => (s.StartIndex, s.StopIndex, mapId(s.TargetId)))];

    // Rename a class's own declaration name tokens (package X ... end X) to newLeaf.
    private static string RenameDefinitionTokens(string text, string classId, string newLeaf, DirectedGraph graph)
    {
        var (tree, _) = ModelicaParserHelper.ParseWithErrors(text);
        var locator = new ReferenceLocator(graph, new[] { classId });
        locator.Visit(tree);
        var def = locator.Definitions.FirstOrDefault(d => d.Id == classId);
        if (def is null)
            return text;
        var spans = def.NameTokens.Select(t => (t.StartIndex, t.StopIndex)).ToList();
        return ApplySpans(text, spans, newLeaf);
    }

    private static void RenameInPackageOrder(string directory, string oldName, string newName)
    {
        var path = Path.Combine(directory, "package.order");
        if (!File.Exists(path))
            return;
        var lines = ModelicaFileEncoding.ReadAllLinesOnly(path)
            .Select(l => string.Equals(l.Trim(), oldName, StringComparison.Ordinal) ? newName : l)
            .ToList();
        ModelicaFileEncoding.WriteAllLines(path, lines);
    }

    // Delete a whole directory package: its directory (recursively), its parent's package.order entry, and
    // all its models from the graph. Reports references from OUTSIDE the subtree as dangling.
    private async Task<object> DeleteDirectoryPackageAsync(
        string classId, ModelNode node, ModelFilePersistence.FileOwnerContext ctx, bool preview)
    {
        var dir = Path.GetDirectoryName(ctx.FilePath)!;
        var parentDir = Path.GetDirectoryName(dir)!;
        var descendants = Descendants(classId);
        var subtreeFiles = SubtreeFilePaths(descendants);

        var depsChecked = _session.DependenciesAnalyzed;
        var dangling = depsChecked ? ExternalDangling(classId, descendants) : new List<string>();
        var note = depsChecked
            ? (dangling.Count > 0
                ? $"{dangling.Count} class(es) outside '{classId}' still reference it (or its members) and will " +
                  "not resolve after deletion — update or remove them."
                : null)
            : "Dependencies were not analyzed, so external references were not checked. Run mlqt_dependencies first.";

        if (preview)
            return new DeleteClassResult(classId, dir, "directory-package", PreviewOnly: true, Deleted: false, depsChecked, dangling, note);

        if (FileWritability.PreflightWritable(_libraries, subtreeFiles, $"delete package '{classId}'") is { } readOnly)
            return readOnly;

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            return new ToolError($"Could not delete the package directory '{dir}': {ex.Message}. Nothing was changed.");
        }

        RemoveFromPackageOrder(parentDir, node.Name);

        var affected = new List<string>();
        foreach (var path in subtreeFiles)
            affected.AddRange(await _libraries.ReloadFileAsync(path)); // file is gone -> its models are removed
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);

        return new DeleteClassResult(classId, dir, "directory-package", PreviewOnly: false, Deleted: true, depsChecked, dangling, note);
    }

    // The class and every descendant (its whole subtree).
    private List<string> Descendants(string classId) => _libraries.GetAllModels()
        .Select(m => m.Id)
        .Where(id => ModelicaName.IsInSubtree(id, classId))
        .ToList();

    // Distinct source files that hold the subtree's models.
    private List<string> SubtreeFilePaths(IEnumerable<string> ids)
    {
        var graph = _libraries.CombinedGraph;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var fileId = _libraries.GetModelById(id)?.ContainingFileId;
            var path = fileId is null ? null : graph.GetNode<FileNode>(fileId)?.FilePath;
            if (!string.IsNullOrEmpty(path))
                paths.Add(path);
        }
        return paths.ToList();
    }

    // References to any subtree member from OUTSIDE the subtree.
    private List<string> ExternalDangling(string classId, IReadOnlyCollection<string> descendants)
    {
        var graph = _libraries.CombinedGraph;
        var inside = new HashSet<string>(descendants, StringComparer.Ordinal);
        var external = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var id in descendants)
            foreach (var user in graph.GetModelUsedBy(id))
                if (!inside.Contains(user.Id))
                    external.Add(user.Id);
        return external.ToList();
    }

    // Removes a class from disk (delete its standalone file, or cut it from its containing package.mo).
    // Returns the affected model ids, or a ToolError.
    private async Task<object> RemoveClassStorageAsync(ModelNode node, ModelFilePersistence.FileOwnerContext ctx)
    {
        if (ctx.FileOwner.Id == node.Id)
        {
            File.Delete(ctx.FilePath);
            RemoveFromPackageOrder(Path.GetDirectoryName(ctx.FilePath)!, node.Name);
            return await _libraries.ReloadFileAsync(ctx.FilePath);
        }

        var ownerCode = ctx.FileOwner.Definition.ModelicaCode ?? string.Empty;
        var classCode = node.Definition.ModelicaCode ?? string.Empty;
        if (string.IsNullOrEmpty(classCode) || CountOccurrences(ownerCode, classCode) != 1)
            return new ToolError("Could not uniquely locate the class within its source file to move it.");
        var content = WithinClause.Ensure(CollapseBlankLines(ReplaceFirst(ownerCode, classCode, "")), ctx.FileOwner.ParentModelName, ctx.FileOwner.FileText);
        await ModelicaFileEncoding.WriteAllTextAsync(ctx.FilePath, content);
        if (string.Equals(Path.GetFileName(ctx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase))
            RemoveFromPackageOrder(Path.GetDirectoryName(ctx.FilePath)!, node.Name);
        return await _libraries.ReloadFileAsync(ctx.FilePath);
    }

    // Places 'classCode' under newParentId (standalone file if the parent is a directory package and the
    // class allows it, else nested in the parent's package.mo). Returns affected model ids or a ToolError.
    /// <param name="movedIds">The class's and its nested classes' ids before the move, for the
    /// repository's excluded-from-formatting list, which names them by those.</param>
    private async Task<object> AddClassStorageAsync(
        string newParentId, string leaf, string classCode, ModelFilePersistence.FileOwnerContext tgtCtx,
        FileLevelText? fileText = null, IReadOnlyList<string>? movedIds = null)
    {
        var parentIsDirectoryPackage = tgtCtx.FileOwner.Id == newParentId &&
            string.Equals(Path.GetFileName(tgtCtx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase);
        var useStandalone = parentIsDirectoryPackage && !StartsWithElementPrefix(classCode);

        if (useStandalone)
        {
            var dir = Path.GetDirectoryName(tgtCtx.FilePath)!;
            var newFilePath = Path.Combine(dir, leaf + ".mo");
            // The move destination decides the clause, so replace whatever the class arrived with.
            await ModelicaFileEncoding.WriteAllTextAsync(
                newFilePath, EditFormatting.Apply(_libraries, _session, newParentId, $"{newParentId}.{leaf}",
                    existingFileId: null, WithinClause.Set(classCode.TrimEnd(), newParentId, fileText) + "\n", newParentId,
                    movedIds));
            AppendToPackageOrder(dir, leaf);
            return await _libraries.ReloadFileAsync(newFilePath);
        }

        var parentNode = _libraries.GetModelById(newParentId)!;
        var parentCode = parentNode.Definition.ModelicaCode ?? string.Empty;
        // Into a file another class heads, which has a header of its own: the moved class's goes
        // with it, directly above it (B445).
        var inserted = InsertNestedClass(parentCode, parentNode.Name, fileText?.AroundNested(classCode) ?? classCode);
        if (inserted is null)
            return new ToolError($"Could not find the end of destination '{newParentId}' to insert into.");

        string newOwnerCode;
        if (parentNode.Id == tgtCtx.FileOwner.Id)
        {
            newOwnerCode = inserted;
        }
        else
        {
            var ownerCode = tgtCtx.FileOwner.Definition.ModelicaCode ?? string.Empty;
            if (CountOccurrences(ownerCode, parentCode) != 1)
                return new ToolError("Could not uniquely locate the destination within its file.");
            newOwnerCode = ReplaceFirst(ownerCode, parentCode, inserted);
        }
        await ModelicaFileEncoding.WriteAllTextAsync(tgtCtx.FilePath, EditFormatting.Apply(
            _libraries, _session, tgtCtx.FileOwner.Id, tgtCtx.FileOwner.Id, tgtCtx.FileOwner.ContainingFileId,
            WithinClause.Ensure(newOwnerCode, tgtCtx.FileOwner.ParentModelName, tgtCtx.FileOwner.FileText),
            tgtCtx.FileOwner.ParentModelName, movedIds));
        if (parentIsDirectoryPackage)
            AppendToPackageOrder(Path.GetDirectoryName(tgtCtx.FilePath)!, leaf);
        return await _libraries.ReloadFileAsync(tgtCtx.FilePath);
    }

    // Best-effort: the component/extends types declared directly in a class that do not resolve in the
    // class's current scope. After a move this surfaces references to former siblings that are no longer
    // visible. Uses the same resolution as mlqt_check's references check.
    private List<string> ProbeUnresolvedReferences(ModelNode? classNode)
    {
        var tree = classNode?.Definition.EnsureParsed();
        if (classNode is null || tree is null)
            return new List<string>();

        var iface = ClassInterfaceExtractor.Extract(tree);
        var imports = iface.Elements
            .Where(e => e.Kind == ClassElementKind.Import)
            .Select(e => e.Name)
            .ToList();

        var broken = new List<string>();
        foreach (var e in iface.Elements)
        {
            if (e.Kind is not (ClassElementKind.Component or ClassElementKind.Extends))
                continue;
            var type = e.Type;
            if (string.IsNullOrWhiteSpace(type) || TypeResolver.IsPredefined(type))
                continue;
            var clean = type!.TrimStart('.').Trim();
            if (TypeResolver.Resolve(_libraries.CombinedGraph, classNode.Id, type, imports) is null && !broken.Contains(clean))
                broken.Add(clean);
        }
        return broken;
    }

    internal async Task<object> RenameClass(
        string classId,
        string newName,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "rename this class") is { } readOnlyClass)
            return readOnlyClass;

        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (node.IsParseFailurePlaceholder)
            return new ToolError($"Class '{classId}' failed to parse and cannot be renamed.");
        if (string.IsNullOrWhiteSpace(newName) || !IdentifierRegex.IsMatch(newName))
            return new ToolError($"newName '{newName}' is not a valid Modelica identifier (letters/digits/_, not starting with a digit).");

        var oldLeaf = node.Name;
        if (string.Equals(newName, oldLeaf, StringComparison.Ordinal))
            return new ToolError("newName is the same as the current name.");

        var parent = node.ParentModelName;
        var newId = string.IsNullOrEmpty(parent) ? newName : $"{parent}.{newName}";
        if (_libraries.GetModelById(newId) is not null)
            return new ToolError($"A class named '{newId}' already exists. Choose a different name.");

        if (!_session.DependenciesAnalyzed)
            return ToolDiagnostics.NotAnalyzed(_libraries,
                "renaming a class (referencing files are located via the dependency graph)");

        var dirCtx = ModelFilePersistence.ResolveFileOwner(_libraries, classId);
        if (dirCtx is not null && dirCtx.FileOwner.Id == classId &&
            string.Equals(Path.GetFileName(dirCtx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase))
            return await RenameDirectoryPackageAsync(classId, newId, oldLeaf, newName, dirCtx, preview);

        // A class stored in a file of its own name has to take the file with it, and a directory
        // package lists its children by name in package.order (MLS 13.4), so both follow the rename
        // (B456). A file that was never named after its class keeps its name; a library's own file
        // is where the library was loaded from, so it is not renamed either.
        var ownFile = dirCtx is not null && dirCtx.FileOwner.Id == classId && !string.IsNullOrEmpty(parent) &&
                      string.Equals(Path.GetFileNameWithoutExtension(dirCtx.FilePath), oldLeaf, StringComparison.Ordinal)
            ? dirCtx.FilePath
            : null;
        var renamedFile = ownFile is null ? null : Path.Combine(Path.GetDirectoryName(ownFile)!, newName + ".mo");
        if (renamedFile is not null && File.Exists(renamedFile) &&
            !string.Equals(renamedFile, ownFile, StringComparison.OrdinalIgnoreCase))
            return new ToolError($"A file '{renamedFile}' already exists, so '{Path.GetFileName(ownFile)}' cannot be " +
                                 "renamed with its class. Choose a different name. Nothing was changed.");
        var orderDirectory = dirCtx is null ? null
            : dirCtx.FileOwner.Id == classId && !string.IsNullOrEmpty(parent) ? Path.GetDirectoryName(dirCtx.FilePath)
            : dirCtx.FileOwner.Id == parent &&
              string.Equals(Path.GetFileName(dirCtx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(dirCtx.FilePath)
                : null;

        var graph = _libraries.CombinedGraph;

        // Files to edit: the class's own file (its declaration) + the file of every class that uses it.
        // A reference to a class inside the renamed one spells the renamed name too - `Pkg.State`,
        // `Root.Pkg.State` - so every class below it is a target, and every class using one of them is
        // a file to edit. Only the class itself was, which left each such reference naming a class
        // that no longer existed.
        //
        // A replaceable class is renamed with everything that redeclares it: every class derived from
        // its parent that declares one of the same name (`redeclare package Medium = ...`), and every
        // `redeclare` in a modification of such a class. Left as they were, they redeclared an
        // element that no longer existed, and the files still parsed.
        var (renamed, derivedFromParent) = RenamedWithRedeclarations(graph, classId);
        var targets = graph.ModelNodes
            .Where(m => renamed.Any(r => ModelicaName.IsInSubtree(m.Id, r)))
            .Select(m => m.Id)
            .ToHashSet(StringComparer.Ordinal);

        var fileIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in renamed)
            if (graph.GetNode<ModelNode>(r)?.ContainingFileId is { } own)
                fileIds.Add(own);
        // A redeclare can sit any number of modifications deep - `h(b(redeclare package Medium = W))` in
        // a class that only uses Holder, whose component is the Base being modified - so for a
        // replaceable class, every class reaching a derived one through its users is looked in, not
        // only the direct users. Those files were never opened, and kept a redeclare of a name gone.
        var modifiedThrough = IsReplaceable(graph, classId) ? UsersReaching(graph, derivedFromParent) : derivedFromParent;
        foreach (var target in targets.Concat(modifiedThrough))
            foreach (var dependent in graph.GetModelUsedBy(target))
                if (dependent.ContainingFileId is not null)
                    fileIds.Add(dependent.ContainingFileId);

        var paths = fileIds
            .Select(id => graph.GetNode<FileNode>(id)?.FilePath)
            .Where(p => !string.IsNullOrEmpty(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();
        if (paths.Count == 0)
            return new ToolError($"Could not locate any source file for '{classId}'.");

        // Plan the precise edits per file: the declaration name tokens + resolved usage leaf tokens.
        var planned = new List<(string path, string newContent, int count)>();
        var shared = new ReferenceLocator.Shared();
        // One checker per renamed class: it remembers what each class on the way out answers, and most
        // references share the packages around them.
        var checkers = renamed.ToDictionary(r => r, r => new NameCapture(graph, newName, r), StringComparer.Ordinal);
        var clashes = renamed
            .Select(r => (Parent: ModelicaName.EnclosingPackageOf(r), Checker: checkers[r]))
            .Where(c => c.Parent.Length > 0)
            .Select(c => c.Checker.CapturedAt(c.Parent) is { } clash ? $"{c.Parent} already has {clash}" : null)
            .OfType<string>()
            .Distinct()
            .ToList();
        var captured = new List<string>();
        foreach (var path in paths)
        {
            // Normalize line endings to match the parse-tree offsets (ParseWithErrors normalizes internally),
            // so span-based reference edits align even when the file on disk uses CRLF.
            var text = ModelicaParserHelper.NormalizeLineEndings(await ModelicaFileEncoding.ReadAllTextOnlyAsync(path));
            var (tree, _) = ModelicaParserHelper.ParseWithErrors(text);

            var locator = new ReferenceLocator(graph, targets, shared);
            locator.Visit(tree);

            var spans = new List<(int start, int stop)>();
            foreach (var def in locator.Definitions)
                if (renamed.Contains(def.Id))
                    foreach (var token in def.NameTokens)
                        spans.Add((token.StartIndex, token.StopIndex));
            foreach (var site in locator.Sites)
            {
                if (RenamedSegment(site, renamed, oldLeaf) is not { } segment)
                    continue;
                spans.Add((segment.Name.StartIndex, segment.Name.StopIndex));

                // A reference that starts with the new name is looked up from where it is written:
                // something of that name met first takes it over (NameCapture). Not an import clause's
                // name, nor a global one: both are looked up from the top.
                if (segment.Index == 0 && !site.InImport && !site.Text.StartsWith('.') &&
                    checkers[segment.Renamed].CapturedAt(site.ScopeId) is { } capturer)
                    captured.Add($"line {site.Line} of {Path.GetFileName(path)}, in {site.ScopeId}: {newName} " +
                                 $"would mean {capturer}");
            }
            foreach (var redeclaration in locator.Redeclarations)
                if (renamed.Contains(redeclaration.TargetId)
                    && string.Equals(redeclaration.Name.Text, oldLeaf, StringComparison.Ordinal))
                    spans.Add((redeclaration.Name.StartIndex, redeclaration.Name.StopIndex));

            if (spans.Count == 0)
                continue;

            var newContent = ApplySpans(text, spans, newName);

            var (_, resultErrors) = ModelicaParserHelper.ParseWithErrors(newContent);
            if (resultErrors.Count > 0)
                return new ToolError(
                    $"Renaming would leave '{path}' unparseable ({DescribeErrors(resultErrors)}). No files " +
                    "were changed.");

            planned.Add((path, newContent, spans.Count));
        }

        if (clashes.Count > 0 || captured.Count > 0)
        {
            var references = captured.Distinct().ToList();
            var problems = new List<string>();
            if (clashes.Count > 0)
                problems.Add(string.Join("; ", clashes) + ", which the renamed class would sit beside");
            if (references.Count > 0)
                problems.Add($"{references.Count} reference(s) would change meaning, because something already " +
                             "called that is found first where they are written: " +
                             string.Join("; ", references.Take(10)) + (references.Count > 10 ? "; ..." : ""));
            return new ToolError($"Renaming '{classId}' to '{newName}' is refused: {string.Join(". ", problems)}. " +
                                 "Nothing was changed. Choose another name.");
        }

        if (planned.Count == 0)
            return new ToolError(
                $"No references to '{classId}' were found to rename. (Has mlqt_dependencies run since the class was loaded?)");

        var total = planned.Sum(p => p.count);
        var note = $"Precise rename of the declaration and of every reference that spells {Quoted(oldLeaf)} as " +
                   "the class's name - its own, and those to the classes and components inside it " +
                   $"({oldLeaf}.Child, {oldLeaf}.constant) - and, for a replaceable class, every redeclaration " +
                   "of it. Names inside strings, such as modelica:// links in documentation, are not " +
                   "rewritten; review those and verify with a model checker.";
        if (renamedFile is not null)
            note = $"The file '{Path.GetFileName(ownFile)}' is renamed to '{Path.GetFileName(renamedFile)}' with its class. " + note;

        if (preview)
        {
            var previewChanges = planned.Select(p => new RenameFileChange(p.path, p.count, p.newContent)).ToList();
            // A rename with nothing to rewrite was refused above, so a preview always would change files.
            return new RenameClassResult(classId, newId, PreviewOnly: true, Changed: true,
                planned.Count, total, previewChanges, note);
        }

        if (ReadOnlyClassGuard.RefuseReferenceFiles(_libraries, _repositories, planned.Select(p => p.path), $"rename '{classId}'") is { } reference)
            return reference;
        if (FileWritability.PreflightWritable(libraries: null, planned.Select(p => p.path), $"rename '{classId}'") is { } readOnly)
            return readOnly;

        // Moved before it is written, so the write keeps the file's own encoding and line endings.
        if (renamedFile is not null)
            File.Move(ownFile!, renamedFile);
        string WrittenTo(string path) =>
            renamedFile is not null && string.Equals(path, ownFile, StringComparison.OrdinalIgnoreCase) ? renamedFile : path;

        // Before the files are reloaded, as every other edit does: a reload reads the package.order
        // beside the file, and read before this it kept the old name.
        if (orderDirectory is not null)
            RenameInPackageOrder(orderDirectory, oldLeaf, newName);

        var affected = new List<string>();
        foreach (var (path, newContent, _) in planned)
        {
            await ModelicaFileEncoding.WriteAllTextAsync(WrittenTo(path), newContent);
            if (!string.Equals(WrittenTo(path), path, StringComparison.Ordinal))
                affected.AddRange(await _libraries.ReloadFileAsync(path)); // gone -> its old ids are removed
            affected.AddRange(await _libraries.ReloadFileAsync(WrittenTo(path)));
        }
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);

        var changes = planned.Select(p => new RenameFileChange(WrittenTo(p.path), p.count, null)).ToList();
        return new RenameClassResult(classId, newId, PreviewOnly: false, Changed: true,
            planned.Count, total, changes, note);
    }

    /// <summary>
    /// Rename a component - a parameter, constant, variable or connector - declared in
    /// <paramref name="classId"/>, and every place that names it: references in that class, in the
    /// classes derived from it and in every class reaching it through a component, modifications that
    /// set it, and named arguments that pass it. Text is rewritten only where the name resolves to this
    /// element (<see cref="ElementReferenceLocator"/>), so another element, a class or an iterator that
    /// happens to share the name is left alone.
    /// </summary>
    /// <remarks>
    /// <para>Renaming a parameter to satisfy a naming rule took a replace in each class and in every
    /// caller by hand; a replace-all on <c>Ti</c> could not be done for the class <c>TipIn</c> it would
    /// also have hit, and a hand rename that chose a name already declared (<c>rearLoad</c>) surfaced
    /// only when the model failed to build.</para>
    ///
    /// <para><b>Refused</b>, with nothing written: a new name already declared in the class or in any
    /// class derived from it (where the two would be one name declared twice), a reference that a
    /// <c>for</c> iterator of the new name would take over, a file in a read-only library, and a result
    /// that does not parse.</para>
    /// </remarks>
    internal async Task<object> RenameComponent(
        string classId,
        string component,
        string newName,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "rename a component of this class") is { } readOnlyClass)
            return readOnlyClass;

        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (node.IsParseFailurePlaceholder)
            return new ToolError($"Class '{classId}' failed to parse, so its components cannot be renamed.");
        component = component.Trim();
        newName = newName.Trim();
        if (!IdentifierRegex.IsMatch(newName))
            return new ToolError($"newName '{newName}' is not a valid Modelica identifier (letters/digits/_, not starting with a digit).");
        if (string.Equals(newName, component, StringComparison.Ordinal))
            return new ToolError("newName is the same as the current name.");

        var graph = _libraries.CombinedGraph;
        var members = ClassElementResolver.Collect(graph, node, includeProtected: true, includeInherited: true);
        var element = members.FirstOrDefault(m => m.Element.Kind != ClassElementKind.Extends
                                                  && m.Element.Kind != ClassElementKind.Import
                                                  && m.Element.Name == component);
        if (element is null)
            return new ToolError($"'{classId}' has no component named '{component}'.");
        if (element.Element.Kind == ClassElementKind.Class)
            return new ToolError($"'{component}' is a class. Rename it with mlqt_refactor_class's 'rename' on '{classId}.{component}'.");
        if (element.OwnerId != classId)
            return new ToolError($"'{component}' is inherited: it is declared in '{element.OwnerId}'. Rename it there, " +
                                 "which renames it in every class that inherits it too.");
        // An inner and its outers are matched by name when a model is instantiated, never by a reference
        // this could follow: renaming one would leave the others looking for a name nothing declares.
        if (element.Element.Prefixes.Any(p => p is "inner" or "outer"))
            return new ToolError($"'{component}' is declared {string.Join(" ", element.Element.Prefixes.Where(p => p is "inner" or "outer"))}, " +
                                 "and an inner and its outers find each other by name when the model is built, not through a " +
                                 "reference a rename can follow. Rename it with mlqt_edit_class's replace in each class that " +
                                 "declares it inner or outer, together.");

        if (!_session.DependenciesAnalyzed)
            return ToolDiagnostics.NotAnalyzed(_libraries, "renaming a component (the classes using it are found from the dependency graph)");

        // A name already declared where the renamed one is seen: in the class itself, or in a class derived
        // from it, the two would be one name declared twice - the `rearLoad` a hand rename found only when
        // the model would not build.
        var reach = UsersReaching(graph, [classId]);
        foreach (var id in graph.ModelNodes.Where(m => ModelicaName.IsInSubtree(m.Id, classId)).Select(m => m.Id))
            reach.Add(id);
        var taken = new List<string>();
        if (members.Any(m => m.Element.Name == newName && m.Element.Kind is not (ClassElementKind.Extends or ClassElementKind.Import)))
            taken.Add(classId);
        var derivedClasses = new List<ModelNode>();
        foreach (var id in reach.Where(id => id != classId))
        {
            if (graph.GetNode<ModelNode>(id) is not { } derived
                || !ClassElementResolver.BaseClasses(graph, derived).Any(b => b.Id == classId))
                continue;
            derivedClasses.Add(derived);
            if (ClassElementResolver.Collect(graph, derived, includeProtected: true, includeInherited: true)
                .Any(m => m.Element.Name == newName && m.OwnerId != classId
                          && m.Element.Kind is not (ClassElementKind.Extends or ClassElementKind.Import)))
                taken.Add(id);
        }
        if (taken.Count > 0)
            return new ToolError($"Renaming '{component}' to '{newName}' is refused: '{newName}' is already declared " +
                                 $"in {string.Join(", ", taken.Take(10).Select(t => $"'{t}'"))}" +
                                 (taken.Count > 10 ? ", ..." : "") + ", where the renamed component is seen too. " +
                                 "Nothing was changed. Choose another name.");

        // A name the classes that see the component already use for something else - a package's constant,
        // an import alias, a class - would mean the component once it is called that: an element of the
        // class is found before anything further out. `Real y = g` reading P's g read the renamed component.
        // A constant is seen by the classes nested in these too, as the ones further out are.
        var roots = new List<ModelNode> { node };
        roots.AddRange(derivedClasses);
        var seeing = new List<ModelNode>(roots);
        if (element.Element.Variability == "constant")
            seeing.AddRange(graph.ModelNodes.Where(m => roots.Any(r => m.Id != r.Id && ModelicaName.IsInSubtree(m.Id, r.Id))).ToList());
        var takenOver = seeing
            .Select(c => (c.Id, Lines: ElementReferenceLocator.UsesOfName(c.Definition.ModelicaCode ?? string.Empty, newName)))
            .Where(c => c.Lines.Count > 0)
            .Select(c => $"{c.Id} (line {string.Join(", ", c.Lines.Take(5))})")
            .ToList();
        if (takenOver.Count > 0)
            return new ToolError($"Renaming '{component}' to '{newName}' is refused: '{newName}' already means something else " +
                                 $"where the component is seen, and would mean the component instead, in {string.Join("; ", takenOver.Take(10))}. " +
                                 "Nothing was changed. Choose another name.");

        // Only the files that could name it: those holding a class that reaches it, and that spell the name.
        var word = new Regex($@"(?<![A-Za-z0-9_']){Regex.Escape(component)}(?![A-Za-z0-9_'])", RegexOptions.CultureInvariant);
        var paths = reach
            .Select(id => graph.GetNode<ModelNode>(id)?.ContainingFileId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(id => graph.GetNode<FileNode>(id)?.FilePath)
            .Where(p => !string.IsNullOrEmpty(p) && File.Exists(p))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var planned = new List<(string Path, string NewContent, int Count)>();
        var captured = new List<string>();
        var readOnlyFiles = new List<string>();
        var shared = new ReferenceLocator.Shared();
        foreach (var path in paths)
        {
            var text = ModelicaParserHelper.NormalizeLineEndings(await ModelicaFileEncoding.ReadAllTextOnlyAsync(path));
            if (!word.IsMatch(text))
                continue;
            var (tree, _) = ModelicaParserHelper.ParseWithErrors(text);
            var sites = ElementReferenceLocator.Locate(graph, tree, classId, component, shared);
            if (sites.Count == 0)
                continue;

            // Only a reference's first segment is looked up where it is written, so only it can be taken
            // over: by an iterator of the new name, or - written in a class that is neither the declaring
            // one nor derived from it, a nested function say - by anything that name already means there.
            foreach (var site in sites.Where(s => s.FirstSegment))
            {
                if (site.Iterators.Contains(newName))
                    captured.Add($"line {site.Line} of {Path.GetFileName(path)}, in {site.ScopeId} (a 'for' iterator)");
                else if (site.ScopeId != classId && !derivedClasses.Any(d => d.Id == site.ScopeId)
                         && graph.GetNode<ModelNode>(site.ScopeId) is { } scope
                         && (ClassElementResolver.ReferencesIn(graph, scope).Resolve(newName) is not null
                             || TypeResolver.Resolve(graph, scope.Id, newName, null) is not null))
                    captured.Add($"line {site.Line} of {Path.GetFileName(path)}, in {site.ScopeId}, where '{newName}' is declared already");
            }
            if (sites.Any(s => _libraries.GetModelById(s.ScopeId) is { } scope && _libraries.GetOwningLibrary(scope.Id)?.IsReadOnly == true))
                readOnlyFiles.Add(path);

            var spans = sites.Select(s => (s.Name.StartIndex, s.Name.StopIndex)).Distinct().ToList();
            var newContent = ApplySpans(text, spans, newName);
            var (_, errors) = ModelicaParserHelper.ParseWithErrors(newContent);
            if (errors.Count > 0)
                return new ToolError($"Renaming would leave '{path}' unparseable ({DescribeErrors(errors)}). No files were changed.");
            planned.Add((path, newContent, spans.Count));
        }

        if (captured.Count > 0)
            return new ToolError($"Renaming '{component}' to '{newName}' is refused: something already called '{newName}' " +
                                 $"would take over the renamed reference at {string.Join("; ", captured.Take(10))}. " +
                                 "Nothing was changed. Choose another name.");
        if (readOnlyFiles.Count > 0)
            return new ToolError($"Renaming '{component}' would change read-only libraries' files: " +
                                 $"{string.Join(", ", readOnlyFiles.Take(10))}. Nothing was changed.");
        if (planned.Count == 0)
            return new ToolError($"'{component}' was not found written in '{classId}'s file. (Has the file changed since it was loaded? mlqt_session's reload re-reads it.)");

        var total = planned.Sum(p => p.Count);
        const string note =
            "Every place that names the component is rewritten: its declaration, references to it in this class, " +
            "in classes derived from it and through components of it, modifications that set it, and named " +
            "arguments that pass it. Text in strings - an icon label's %name, documentation - is not; review those, " +
            "and verify with a model checker.";

        if (preview)
            return new RenameComponentResult(classId, component, newName, PreviewOnly: true, Changed: true,
                planned.Count, total, [.. planned.Select(p => new RenameFileChange(p.Path, p.Count, p.NewContent))], note);

        if (ReadOnlyClassGuard.RefuseReferenceFiles(_libraries, _repositories, planned.Select(p => p.Path), $"rename '{classId}.{component}'") is { } reference)
            return reference;
        if (FileWritability.PreflightWritable(libraries: null, planned.Select(p => p.Path), $"rename '{classId}.{component}'") is { } notWritable)
            return notWritable;

        var affected = new List<string>();
        foreach (var (path, newContent, _) in planned)
        {
            // In place, as a class rename is: only the identifiers change, so nothing is reformatted.
            await ModelicaFileEncoding.WriteAllTextAsync(path, newContent);
            affected.AddRange(await _libraries.ReloadFileAsync(path));
        }
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);

        return new RenameComponentResult(classId, component, newName, PreviewOnly: false, Changed: true,
            planned.Count, total, [.. planned.Select(p => new RenameFileChange(p.Path, p.Count, null))], note);
    }

    /// <summary>
    /// The segment of <paramref name="site"/> that names one of the <paramref name="renamed"/> classes -
    /// its position and which one - or null when the reference does not spell it.
    /// </summary>
    /// <remarks>
    /// Decided by the class each segment names (<see cref="ReferenceSite.SegmentIds"/>), not by its
    /// text: <c>Pkg</c> in <c>Pkg.State</c> and in <c>Root.Pkg.State</c> names the renamed class,
    /// while <c>Interfaces</c> in <c>Interfaces.RealInput</c> under <c>import Interfaces =
    /// Lib.Blocks.Interfaces;</c> is an alias - the import clause is what is renamed, and rewriting the
    /// alias's use too left a name nothing defined. A short class of the same name declared locally
    /// names that short class, which is not renamed.
    /// </remarks>
    private static (NameSegment Name, int Index, string Renamed)? RenamedSegment(
        ReferenceSite site, IReadOnlySet<string> renamed, string oldLeaf)
    {
        for (var i = 0; i < site.Segments.Count && i < site.SegmentIds.Count; i++)
        {
            if (!renamed.Contains(site.SegmentIds[i])
                || !string.Equals(site.Segments[i].Text, oldLeaf, StringComparison.Ordinal))
                continue;
            if (i == 0 && site.FirstSegmentBinding == NameBinding.AliasImport)
                return null;
            return (site.Segments[i], i, site.SegmentIds[i]);
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="classId"/> is declared <c>replaceable</c> in the class around it - the only
    /// kind of class a modification can redeclare.
    /// </summary>
    private static bool IsReplaceable(DirectedGraph graph, string classId)
    {
        if (graph.GetNode<ModelNode>(ModelicaName.EnclosingPackageOf(classId)) is not { } parent)
            return false;
        var leaf = ModelicaName.LeafOf(classId);
        return ClassElementResolver.Collect(graph, parent, includeProtected: true, includeInherited: false)
            .Any(e => e.Element.Kind == ClassElementKind.Class
                      && string.Equals(e.Element.Name, leaf, StringComparison.Ordinal)
                      && e.Element.Prefixes.Contains("replaceable"));
    }

    // Every class that uses one of `start`, directly or through classes that do - and `start` itself.
    private static HashSet<string> UsersReaching(DirectedGraph graph, IEnumerable<string> start)
    {
        var reached = new HashSet<string>(start, StringComparer.Ordinal);
        var frontier = new Queue<string>(reached);
        while (frontier.Count > 0)
            foreach (var user in graph.GetModelUsedBy(frontier.Dequeue()))
                if (reached.Add(user.Id))
                    frontier.Enqueue(user.Id);
        return reached;
    }

    /// <summary>
    /// The classes renamed with <paramref name="classId"/> - itself, and each class of the same name
    /// that a class derived from its parent declares (a redeclaration of it) - and those derived
    /// classes, whose users may redeclare it in a modification.
    /// </summary>
    private static (HashSet<string> Renamed, HashSet<string> DerivedFromParent) RenamedWithRedeclarations(
        DirectedGraph graph, string classId)
    {
        var renamed = new HashSet<string>(StringComparer.Ordinal) { classId };
        var derived = new HashSet<string>(StringComparer.Ordinal);
        var parentId = ModelicaName.EnclosingPackageOf(classId);
        if (parentId.Length == 0 || graph.GetNode<ModelNode>(parentId) is not { } parentNode)
            return (renamed, derived);

        var leaf = ModelicaName.LeafOf(classId);
        derived.Add(parentNode.Id);
        var frontier = new Queue<ModelNode>([parentNode]);
        while (frontier.Count > 0)
        {
            var current = frontier.Dequeue();
            foreach (var user in graph.GetModelUsedBy(current.Id))
            {
                if (derived.Contains(user.Id)
                    || !ClassElementResolver.DirectBases(graph, user).Any(b => b.Base.Id == current.Id))
                    continue;
                derived.Add(user.Id);
                frontier.Enqueue(user);
                if (graph.GetNode<ModelNode>($"{user.Id}.{leaf}") is { } redeclared)
                    renamed.Add(redeclared.Id);
            }
        }
        return (renamed, derived);
    }

    // Replace each [start, stop] span (inclusive) with 'replacement', applying right-to-left so earlier
    // offsets stay valid. Spans must not overlap (declaration tokens and usage leaves never do).
    private static string ApplySpans(string text, List<(int start, int stop)> spans, string replacement)
    {
        var builder = new StringBuilder(text);
        foreach (var (start, stop) in spans.OrderByDescending(s => s.start))
            builder.Remove(start, stop - start + 1).Insert(start, replacement);
        return builder.ToString();
    }

    // Apply per-span text replacements (each with its own replacement string), right-to-left.
    private static string ApplyReplacements(string text, List<(int start, int stop, string replacement)> edits)
    {
        var builder = new StringBuilder(text);
        foreach (var (start, stop, replacement) in edits.OrderByDescending(e => e.start))
            builder.Remove(start, stop - start + 1).Insert(start, replacement);
        return builder.ToString();
    }

    private static string CollapseBlankLines(string s)
        => Regex.Replace(s.Replace("\r\n", "\n"), "\n{3,}", "\n\n");

    private static void RemoveFromPackageOrder(string directory, string className)
    {
        var path = Path.Combine(directory, "package.order");
        if (!File.Exists(path))
            return;
        var lines = ModelicaFileEncoding.ReadAllLinesOnly(path)
            .Where(l => !string.Equals(l.Trim(), className, StringComparison.Ordinal))
            .ToList();
        ModelicaFileEncoding.WriteAllLines(path, lines);
    }

    private static string DescribeErrors(IReadOnlyList<ParserError> errors)
    {
        var shown = errors.Take(5).Select(e => $"line {e.Line}:{e.CharPosition} {e.Message}");
        return string.Join("; ", shown) + (errors.Count > 5 ? $" (+{errors.Count - 5} more)" : "");
    }

    private static readonly string[] ElementPrefixes = { "replaceable", "redeclare", "inner", "outer", "final" };

    private static bool StartsWithElementPrefix(string source)
    {
        var firstToken = source.TrimStart().Split(new[] { ' ', '\t', '\r', '\n' }, 2)[0];
        return ElementPrefixes.Contains(firstToken);
    }

    // Insert 'source' as a nested class into 'parentCode', just before the parent's closing
    // 'end {parentLeaf};'. Returns null if the closing cannot be located.
    private static string? InsertNestedClass(string parentCode, string parentLeaf, string source)
    {
        var matches = Regex.Matches(parentCode, $@"\bend\s+{Regex.Escape(parentLeaf)}\b");
        if (matches.Count == 0)
            return null;
        var at = matches[^1].Index; // the parent's own closing 'end'
        var indented = IndentBlock(source.Trim(), "  ");
        return parentCode[..at] + indented + "\n" + parentCode[at..];
    }

    private static string IndentBlock(string code, string indent)
        => string.Join("\n", code.Replace("\r\n", "\n").Split('\n').Select(l => l.Length == 0 ? l : indent + l));

    /// <summary>
    /// Bring classes a script wrote - a <c>.mo</c> file, or a folder of them - into a package as
    /// <c>mlqt_write_class</c> would have written them: each in a file of its own named for it, with the
    /// package's within clause, formatted with the repository's rules, and listed in package.order. A
    /// file the script wrote straight into the package's folder is adopted where it is.
    /// </summary>
    /// <remarks>
    /// <para>A data generator writes <c>.mo</c> files directly, and they then sat outside MLQT: package.order
    /// written by hand, the library reloaded, the files formatted, each a step of its own. Passing their
    /// text through <c>mlqt_write_class</c> instead carries every generated file through the agent.</para>
    ///
    /// <para><b>All or none</b>: a file that does not parse, holds more than one class, or would overwrite
    /// a class without <paramref name="replace"/> refuses the whole import, listing every such file - half
    /// a generated data set is worse than none. A write that fails partway puts back every file already
    /// written, package.order included. A file already as it would be written is not rewritten. Everything
    /// written is reloaded once, at the end.</para>
    /// </remarks>
    internal async Task<object> ImportClasses(string parentId, string path, bool replace = false, bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, parentId, "import classes into this package") is { } readOnlyParent)
            return readOnlyParent;
        if (_libraries.GetModelById(parentId) is null)
            return ToolDiagnostics.ClassNotFound(_libraries, parentId);

        var ctx = ModelFilePersistence.ResolveFileOwner(_libraries, parentId);
        if (ctx is null || ctx.FileOwner.Id != parentId
            || !string.Equals(Path.GetFileName(ctx.FilePath), "package.mo", StringComparison.OrdinalIgnoreCase))
            return new ToolError($"'{parentId}' is not a package stored as a directory (a folder with a package.mo), " +
                                 "so it cannot hold classes in files of their own. Import into one that is, or write the " +
                                 "classes into it with mlqt_write_class.");
        var directory = Path.GetDirectoryName(ctx.FilePath)!;

        // A relative path is relative to the server's working directory, which the agent cannot see.
        if (!Path.IsPathFullyQualified(path))
            return new ToolError($"'{path}' is a relative path; give importFrom as a full path.");

        List<string> files;
        if (File.Exists(path) && path.EndsWith(".mo", StringComparison.OrdinalIgnoreCase))
            files = [Path.GetFullPath(path)];
        else if (Directory.Exists(path))
            files = [.. Directory.GetFiles(path, "*.mo")
                .Where(f => !string.Equals(Path.GetFileName(f), "package.mo", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFullPath)
                .Order(StringComparer.Ordinal)];
        else
            return new ToolError($"'{path}' is neither a .mo file nor a folder.");
        if (files.Count == 0)
            return new ToolError($"'{path}' holds no .mo files to import (package.mo is not one: a sub-package is not imported).");

        var graph = _libraries.CombinedGraph;
        var planned = new List<(string Name, string Id, string Target, string Content, string Action)>();
        var problems = new List<string>();
        foreach (var file in files)
        {
            var text = ModelicaParserHelper.NormalizeLineEndings(await ModelicaFileEncoding.ReadAllTextOnlyAsync(file));
            var (models, errors) = ModelicaParserHelper.ExtractModelsWithErrors(text);
            var top = models.Where(m => !m.IsNested).ToList();
            if (errors.Count > 0)
            {
                problems.Add($"{Path.GetFileName(file)}: {DescribeErrors(errors)}");
                continue;
            }
            if (top.Count != 1)
            {
                problems.Add($"{Path.GetFileName(file)} holds {top.Count} classes; a file of its own holds one");
                continue;
            }

            var name = top[0].Name;
            var id = $"{parentId}.{name}";
            var target = Path.GetFullPath(Path.Combine(directory, name + ".mo"));
            var inPlace = string.Equals(file, target, PathComparison);
            // No check for replaceable, redeclare, inner or outer: a file's grammar has no place for them,
            // so a file whose class carries one has already been refused as not parsing.
            if (string.Equals(Path.GetDirectoryName(file), directory, PathComparison) && !inPlace)
            {
                problems.Add($"{Path.GetFileName(file)} holds '{name}', so in '{parentId}' it has to be called {name}.mo");
                continue;
            }

            var existing = _libraries.GetModelById(id);
            var existingFile = existing?.ContainingFileId is { } fileId ? graph.GetNode<FileNode>(fileId)?.FilePath : null;
            if (existing is not null && !string.Equals(existingFile, target, PathComparison))
            {
                problems.Add($"'{id}' already exists, stored in '{existingFile}'; replace it with mlqt_write_class");
                continue;
            }
            if (existing is not null && !inPlace && !replace)
            {
                problems.Add($"'{id}' already exists; pass replace=true to replace it");
                continue;
            }

            // The file's own text outside the class - a licence header - goes with it, above the within
            // clause as it was; set from the stripped body, it came out below the clause.
            var fileText = FileLevelText.Read(text, top[0].StartIndex, top[0].StopIndex);
            var content = EditFormatting.Apply(_libraries, _session, parentId, id, existing?.ContainingFileId,
                WithinClause.Set(top[0].SourceCode.TrimEnd(), parentId, fileText) + "\n", parentId);

            // A file already as it would be written is left alone: importing a package's own folder after
            // a generator rewrote some of it rewrote every file in it.
            var original = File.Exists(target) ? await ModelicaFileEncoding.ReadAllTextOnlyAsync(target) : null;
            var unchanged = original is not null && ModelicaFileEncoding.ForFileText(original, content) == original;
            planned.Add((name, id, target, content,
                unchanged ? "unchanged" : existing is null ? "created" : inPlace ? "adopted" : "replaced"));
        }

        // On Windows two names differing only in case are one file.
        var duplicates = planned.GroupBy(p => p.Name, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        foreach (var name in duplicates)
            problems.Add($"more than one file holds '{name}'");
        if (problems.Count > 0)
            return new ToolError($"Nothing was imported into '{parentId}': {string.Join("; ", problems)}.");

        if (preview)
            return new WriteClassResult(true, [.. planned.Select(p => new WrittenClassItem(p.Id, p.Action, p.Target, p.Content))]);

        // The files written are the classes' and package.order - not package.mo, which nothing here writes.
        var orderPath = Path.Combine(directory, "package.order");
        var toWrite = planned.Where(p => p.Action != "unchanged").ToList();
        // Composed from the files as they are now, not from the graph: a file the generator rewrote is
        // what is being imported, so there is no change outside MLQT for the write to undo.
        if (FileWritability.PreflightWritable(libraries: null,
                toWrite.Select(p => p.Target).Concat(File.Exists(orderPath) ? [orderPath] : []),
                $"import classes into '{parentId}'") is { } notWritable)
            return notWritable;

        // All or none once writing starts, too: what each file held, to put back if one write fails.
        var before = new Dictionary<string, string?>(PathComparer);
        foreach (var p in toWrite)
            before[p.Target] = File.Exists(p.Target) ? await ModelicaFileEncoding.ReadAllTextOnlyAsync(p.Target) : null;
        var orderBefore = File.Exists(orderPath) ? await ModelicaFileEncoding.ReadAllTextOnlyAsync(orderPath) : null;

        var written = new List<WrittenClassItem>();
        try
        {
            foreach (var p in planned)
            {
                if (p.Action != "unchanged")
                    await ModelicaFileEncoding.WriteAllTextAsync(p.Target, p.Content);
                written.Add(new WrittenClassItem(p.Id, p.Action, p.Target, null, AppendToPackageOrder(directory, p.Name)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Every file is put back that can be, and any that could not is named.
            var stuck = new List<string>();
            var undo = before.Select(b => (b.Key, b.Value));
            if (orderBefore is not null)
                undo = undo.Append((orderPath, orderBefore));
            foreach (var (target, text) in undo)
            {
                try
                {
                    if (text is null)
                    {
                        if (File.Exists(target))
                            File.Delete(target);
                    }
                    else
                        await ModelicaFileEncoding.WriteAllTextAsync(target, text);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    stuck.Add($"'{target}' ({e.Message})");
                }
            }
            return stuck.Count == 0
                ? new ToolError($"Nothing was imported into '{parentId}': a write failed ({ex.Message}), and every file " +
                                "already written was put back.")
                : new ToolError($"Importing into '{parentId}' failed ({ex.Message}), and {string.Join(", ", stuck)} could not " +
                                "be put back. Check the package's folder before going on.");
        }

        // Once, after every file is in place and listed: a reload reads the package.order beside the file.
        var affected = new List<string>();
        foreach (var p in planned)
            affected.AddRange(await _libraries.ReloadFileAsync(p.Target));
        await GraphRefresh.RefreshAfterEditAsync(affected, _libraries, _resources, _session);
        return new WriteClassResult(false, written);
    }

    // How the file system compares paths: without case on Windows, with it elsewhere.
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // Keep a directory package's package.order in sync when a child is added. No-op if there is no
    // package.order (the loader includes every .mo file anyway). Returns the package.order that lists the
    // class, so a caller can say so: an agent told nothing added the class to it a second time.
    private static string? AppendToPackageOrder(string directory, string className)
    {
        var path = Path.Combine(directory, "package.order");
        if (!File.Exists(path))
            return null;
        var lines = ModelicaFileEncoding.ReadAllLinesOnly(path).ToList();
        if (lines.Any(l => string.Equals(l.Trim(), className, StringComparison.Ordinal)))
            return path;
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);
        lines.Add(className);
        ModelicaFileEncoding.WriteAllLines(path, lines);
        return path;
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle))
            return 0;
        int count = 0, i = 0;
        while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += needle.Length;
        }
        return count;
    }

    private static string ReplaceFirst(string source, string oldValue, string newValue)
    {
        var idx = source.IndexOf(oldValue, StringComparison.Ordinal);
        return idx < 0 ? source : source[..idx] + newValue + source[(idx + oldValue.Length)..];
    }
}
