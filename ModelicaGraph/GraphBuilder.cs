using System.Collections.Concurrent;
using System.Text;
using ModelicaParser.DataTypes;
using ModelicaParser.Helpers;
using ModelicaGraph.DataTypes;
using ModelicaGraph.Interfaces;

namespace ModelicaGraph;

/// <summary>
/// Helper class for building and populating a DirectedGraph from Modelica files.
/// </summary>
public static class GraphBuilder
{
   /// <summary>
    /// Loads a Modelica file and adds it to the graph along with all models it contains.
    /// </summary>
    /// <param name="graph">The graph to populate.</param>
    /// <param name="filePath">Path to the Modelica file.</param>
    /// <returns>The list of models read from the file</returns>
    public static List<string> LoadModelicaFile(DirectedGraph graph, string filePath, string content)
        => LoadModelicaFile(graph, filePath, content, readOnly: null);

    /// <summary>A file's last-write time, or null when it is not a file on disk.</summary>
    internal static DateTime? WriteTimeOf(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? file.LastWriteTimeUtc : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <param name="readOnly">For a read-only library's supplied text (<see cref="ReadOnlySourceLoader"/>).
    /// When set, each class is marked <see cref="ModelNode.IsExternalStub"/> and given the banner
    /// <b>before</b> it reaches the graph, so it never stands in the graph as readable source, not even
    /// for the time a file takes to load - and a class outside the library is not added at all.</param>
    /// <inheritdoc cref="LoadModelicaFile(DirectedGraph, string, string)"/>
    internal static List<string> LoadModelicaFile(
        DirectedGraph graph, string filePath, string content, ReadOnlyFileLoad? readOnly)
    {
        // Normalize line endings once - all downstream methods skip re-normalization
        var normalizedContent = ModelicaParserHelper.NormalizeLineEndings(content);

        // Create a file node (content is not stored to save memory — re-read from disk if needed)
        var fileId = GenerateFileId(filePath);
        var fileNode = new FileNode(fileId, filePath)
        {
            LoadedWriteTimeUtc = readOnly is null ? WriteTimeOf(filePath) : null,
        };

        graph.AddNode(fileNode);

        List<string> modelIDs = new();
        List<ModelNode> placed = new();
        List<ModelInfo> models = new();
        List<ParserError> fileParserErrors = new();

        try
        {
            // Extract all models from the file (capturing any lexer/parser errors).
            // ExtractModelsWithErrors catches visitor crashes and returns them as a
            // FatalParseFailure entry, but we still wrap defensively here.
            try
            {
                (models, fileParserErrors) = ModelicaParserHelper.ExtractModelsWithErrors(normalizedContent);
            }
            catch (Exception ex)
            {
                models = new List<ModelInfo>();
                fileParserErrors = new List<ParserError>
                {
                    new ParserError
                    {
                        Line = 0,
                        CharPosition = 0,
                        Message = $"Unable to parse file. {ex.GetType().Name}: {ex.Message}",
                        Severity = ParserErrorSeverity.FatalParseFailure
                    }
                };
            }

            // If extraction produced nothing we still want the file to appear in the library tree
            // so the user can see and fix it. Produce a placeholder model that carries the full
            // file contents and the errors.
            //
            // The test is "errors recorded and no classes extracted", *whatever severity the
            // parser chose* (B201). It used to additionally require a FatalParseFailure, which
            // only ANTLR crashing or a visitor throwing produces — and the interesting case is
            // neither. A file the grammar rejects without anything throwing records
            // RecoveredSyntax errors and extracts no classes: `hasFatal` was false, no placeholder
            // was made, and the errors in fileParserErrors were dropped for want of a node to hang
            // them on. A real library with one malformed file silently lost those classes.
            //
            // RecoveredSyntax's own summary is where the assumption hid: "the parser recovered and
            // the rest of the file was still processed". It recovered; there was nothing left to
            // process. Recovery says nothing about whether any class came out, so the count is
            // asked directly instead.
            //
            // No errors and no classes is left alone deliberately: a file holding only a `within`
            // clause and comments is valid and has nothing to report.
            if (models.Count == 0 && fileParserErrors.Count > 0)
            {
                var placeholderId = CreateParseFailurePlaceholder(
                    graph, fileId, filePath, normalizedContent, fileParserErrors, readOnly);
                if (placeholderId is not null)
                    modelIDs.Add(placeholderId);
                return modelIDs;
            }

            // Track child order for packages
            var packageChildOrder = new Dictionary<string, List<string>>();

            // Add each model to the graph
            foreach (var modelInfo in models)
            {
                var modelId = GenerateModelId(modelInfo.ParentModelName, modelInfo.Name);
                if (readOnly is not null && !readOnly.Accepts(modelId))
                {
                    readOnly.Refused.Add(modelId);
                    continue;
                }

                modelIDs.Add(modelId);
                var modelNode = new ModelNode(modelId, modelInfo.Name, readOnly?.Banner + modelInfo.SourceCode)
                {
                    IsExternalStub = readOnly is not null,
                    // The banner is the source's, not the file's, so the stored text is no longer the
                    // file's lines - and a line inside the class must not be mapped back as if it were.
                    SourceMatchesFile = readOnly is null
                };

                // Store additional information as typed properties
                modelNode.ClassType = modelInfo.ClassType;
                modelNode.IsPartial = modelInfo.IsPartial;
                modelNode.StartLine = modelInfo.StartLine;
                modelNode.StopLine = modelInfo.StopLine;
                modelNode.StartIndex = modelInfo.StartIndex;
                modelNode.StopIndex = modelInfo.StopIndex;
                modelNode.IsNested = modelInfo.IsNested;
                modelNode.IsPublic = modelInfo.IsPublic;
                modelNode.CanBeStoredStandalone = modelInfo.CanBeStoredStandalone;
                modelNode.HasExperimentAnnotation = modelInfo.HasExperimentAnnotation;
                modelNode.ObsoleteMessage = modelInfo.ObsoleteMessage;
                modelNode.ElementPrefix = modelInfo.ElementPrefix;
                modelNode.Version = modelInfo.Version;
                modelNode.Uses = modelInfo.Uses;
                modelNode.ParentModelName = modelInfo.ParentModelName;

                // ParsedCode is NOT created here — it's parsed lazily on first access
                // by AnalyzeDependenciesAsync, StyleChecking, icon extraction, etc.
                // This avoids parsing each model individually during loading (the file
                // is already parsed once by ExtractModels above), saving significant
                // CPU time and memory for large repositories.

                if (modelInfo.ParentModelName != null)
                {
                    // Track the order of children for the parent package
                    if (!packageChildOrder.ContainsKey(modelInfo.ParentModelName))
                    {
                        packageChildOrder[modelInfo.ParentModelName] = new List<string>();
                    }
                    packageChildOrder[modelInfo.ParentModelName].Add(modelInfo.Name);
                }

                graph.AddNode(modelNode);
                placed.Add(modelNode);

                // Link the file to the model
                graph.AddFileContainsModel(fileId, modelId);
            }

            // The file's text outside every class goes on the class that heads the file (B445): a
            // stored class source is its own span and nothing else, so this is the only place a
            // licence header survives to be written back.
            var topLevel = models.Where(m => !m.IsNested).ToList();
            if (topLevel.Count > 0
                && graph.GetNode<ModelNode>(GenerateModelId(topLevel[0].ParentModelName, topLevel[0].Name)) is { } head)
                head.FileText = FileLevelText.Read(normalizedContent, topLevel[0].StartIndex, topLevel[^1].StopIndex);

            // Store the child order in package properties — only on a package this file defines.
            // A file holding one class of a directory package (Sub/Beta.mo) names that package as
            // its parent too, and writing its one-name list onto Lib.Sub replaced the order read
            // from Sub/package.mo with whichever of the directory's files the parallel load
            // happened to finish last (B450). The order is of the classes nested in the package's
            // own source; classes in files of their own are ordered by package.order.
            var definedHere = new HashSet<string>(modelIDs, StringComparer.Ordinal);
            foreach (var kvp in packageChildOrder)
            {
                var packageId = kvp.Key;
                if (!definedHere.Contains(packageId))
                    continue;
                var childNames = kvp.Value.ToArray(); // Reverse to maintain original order when using stack-based traversal

                // Find the package model node
                var packageNode = graph.GetNode<ModelNode>(packageId);
                if (packageNode != null)
                {
                    // Store the nested children order
                    packageNode.NestedChildrenOrder = childNames;
                }
            }

            // Distribute file-level parser errors to the appropriate model based on line range.
            // This makes errors available immediately after loading (before EnsureParsed runs).
            if (fileParserErrors.Count > 0)
            {
                // The file's diagnosis is settled here, and it is the good one: whole-file context,
                // real line numbers. Every class in the file is therefore barred from recording its
                // own copy when something parses it later — which each enclosing class would
                // otherwise do, since they all contain the broken text and all fail for the same
                // reason. See ModelDefinition.MayRecordParserErrors.
                foreach (var modelInfo in models)
                {
                    var id = GenerateModelId(modelInfo.ParentModelName, modelInfo.Name);
                    var node = graph.GetNode<ModelNode>(id);
                    if (node is not null)
                        node.Definition.MayRecordParserErrors = false;
                }

                foreach (var error in fileParserErrors)
                {
                    // Find the model whose line range contains this error
                    var owningModel = models
                        .Where(m => error.Line >= m.StartLine && error.Line <= m.StopLine)
                        .OrderBy(m => m.StopLine - m.StartLine) // prefer most specific (innermost) model
                        .FirstOrDefault();

                    if (owningModel != null)
                    {
                        var modelId = GenerateModelId(owningModel.ParentModelName, owningModel.Name);
                        var modelNode = graph.GetNode<ModelNode>(modelId);
                        modelNode?.Definition.ParserErrors.Add(error);
                    }
                    else
                    {
                        // Error outside any model range — attach to the first model in the file
                        var firstModel = models.FirstOrDefault();
                        if (firstModel != null)
                        {
                            var modelId = GenerateModelId(firstModel.ParentModelName, firstModel.Name);
                            var modelNode = graph.GetNode<ModelNode>(modelId);
                            modelNode?.Definition.ParserErrors.Add(error);
                        }
                    }
                }
            }

            // Deduplicate — prefixed classes (e.g., redeclare function extends X) can produce
            // the same model ID as the standalone class they modify
            return modelIDs.Distinct().ToList();
        }
        catch (Exception ex)
        {
            // Final safety net: anything in the post-extraction path failed (e.g., a partial
            // parse produced a malformed ModelInfo whose fields blow up here). Roll back any
            // partially-added models for this file and produce a placeholder so the user
            // still sees the file and knows something went wrong. This guarantees no file
            // ever disappears silently from the library tree.
            //
            // Only the nodes this call placed. A class of the same id loaded from somewhere else - the
            // copy AddNode kept instead of this one, readable source over a supplied class - is not
            // this file's to take out.
            graph.RemoveNodes(placed
                .Where(node => ReferenceEquals(graph.GetNode<ModelNode>(node.Id), node))
                .Select(node => node.Id)
                .ToList());

            var fallbackErrors = new List<ParserError>(fileParserErrors)
            {
                new ParserError
                {
                    Line = 0,
                    CharPosition = 0,
                    Message = $"Failed while adding models from file to graph. {ex.GetType().Name}: {ex.Message}",
                    Severity = ParserErrorSeverity.FatalParseFailure
                }
            };
            var placeholderId = CreateParseFailurePlaceholder(
                graph, fileId, filePath, normalizedContent, fallbackErrors, readOnly);
            return placeholderId is null ? [] : [placeholderId];
        }
    }

    /// <summary>
    /// Creates a placeholder <see cref="ModelNode"/> for a file whose contents could not
    /// be parsed, preserving the full source so the user can still open and fix it. The
    /// placeholder is linked to the file node and flagged via
    /// <see cref="ModelNode.IsParseFailurePlaceholder"/> so downstream analysis can skip it.
    /// </summary>
    private static string? CreateParseFailurePlaceholder(
        DirectedGraph graph,
        string fileId,
        string filePath,
        string fileContent,
        List<ParserError> parserErrors,
        ReadOnlyFileLoad? readOnly)
    {
        // Determine the class name. For `package.mo` the Modelica class is named after
        // the *containing directory*, not the filename. For all other .mo files the
        // class name is the filename without extension.
        string className;
        var fileName = Path.GetFileName(filePath);
        if (string.Equals(fileName, "package.mo", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetFileName(Path.GetDirectoryName(filePath) ?? "");
            className = !string.IsNullOrEmpty(dir) ? dir : "package";
        }
        else
        {
            className = Path.GetFileNameWithoutExtension(filePath);
            if (string.IsNullOrEmpty(className))
                className = "UnparseableFile";
        }

        // The full Modelica path is `{within}.{className}`. Even when ANTLR fails to
        // build a parse tree for the class body, the top-of-file `within` statement is
        // usually intact — regex it directly from the raw source so the placeholder id
        // matches what a valid parse would have produced. That lets "Only this model"
        // filters, row-clicks in the Issues table, and the library tree all line up.
        var withinPackage = ExtractWithinStatement(fileContent);
        var fullName = string.IsNullOrEmpty(withinPackage) ? className : $"{withinPackage}.{className}";

        // Disambiguator — two unparseable files could in principle produce the same
        // fullName (e.g., a typo'd `within` clause). Include the file id only if the
        // graph already has a node at that id.
        var placeholderId = fullName;
        if (graph.HasNode(placeholderId))
            placeholderId = $"{fullName}#{fileId}";

        var placeholder = new ModelNode(placeholderId, className, fileContent)
        {
            ClassType = "unknown",
            StartLine = 1,
            StopLine = Math.Max(1, fileContent.Count(c => c == '\n') + 1),
            IsNested = false,
            ParentModelName = string.IsNullOrEmpty(withinPackage) ? null : withinPackage,
            // True because the file *is* already on disk as a standalone .mo — this keeps
            // the placeholder eligible for planner-side "included conservatively" handling.
            // Downstream tools that must skip unparseable files should check
            // IsParseFailurePlaceholder explicitly rather than relying on this flag.
            CanBeStoredStandalone = true,
            IsParseFailurePlaceholder = true,
            IsExternalStub = readOnly is not null
        };

        // A file of a supplied library that does not parse is still held to its library.
        if (readOnly is not null && !readOnly.Accepts(placeholderId))
        {
            readOnly.Refused.Add(placeholderId);
            return null;
        }

        foreach (var error in parserErrors)
            placeholder.Definition.ParserErrors.Add(error);

        graph.AddNode(placeholder);
        graph.AddFileContainsModel(fileId, placeholderId);
        return placeholderId;
    }

    /// <summary>
    /// Extracts the parent package from a file's `within` statement using a regex so it
    /// works even when the rest of the file fails to parse. Returns an empty string when
    /// there is no `within` clause (a valid state for top-level root package files) or
    /// when the clause is malformed.
    ///
    /// Handles: <c>within Foo.Bar;</c>, <c>within  Foo.Bar ;</c>, <c>within;</c> (empty),
    /// leading whitespace / line comments, and CR/LF line endings.
    /// </summary>
    private static string ExtractWithinStatement(string fileContent)
    {
        if (string.IsNullOrEmpty(fileContent))
            return string.Empty;

        // Strip leading single-line `//` comments and whitespace before looking for the
        // first non-comment statement. Block comments (/* … */) are rare at the top of
        // Modelica files but would trip a naive regex — if we hit one, stop and return
        // empty rather than risk matching `within` inside the comment body.
        int i = 0;
        while (i < fileContent.Length)
        {
            var ch = fileContent[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            if (ch == '/' && i + 1 < fileContent.Length && fileContent[i + 1] == '/')
            {
                // Skip to end of line
                while (i < fileContent.Length && fileContent[i] != '\n') i++;
                continue;
            }
            break;
        }

        if (i >= fileContent.Length)
            return string.Empty;

        // Match `within` optionally followed by a dotted name, terminated by `;`.
        var rest = fileContent.AsSpan(i);
        var match = System.Text.RegularExpressions.Regex.Match(
            rest.ToString(),
            @"^within\b\s*([A-Za-z_][A-Za-z0-9_]*(?:\s*\.\s*[A-Za-z_][A-Za-z0-9_]*)*)?\s*;");
        if (!match.Success)
            return string.Empty;

        var name = match.Groups[1].Value;
        // Strip whitespace around the dots, e.g. `within Foo . Bar ;`.
        return System.Text.RegularExpressions.Regex.Replace(name, @"\s+", "");
    }

    /// <summary>
    /// Loads multiple Modelica files and adds them to the graph.
    /// </summary>
    /// <param name="graph">The graph to populate.</param>
    /// <param name="filePaths">Paths to the Modelica files.</param>
    /// <returns>List models that were added.</returns>
    public static List<string> LoadModelicaFiles(DirectedGraph graph, params string[] filePaths)
    {
        const int batchSize = 200;
        var modelIDs = new ConcurrentBag<string>();

        // Process files in batches to limit peak memory from parse trees.
        // ExtractModels creates a full ANTLR parse tree per file; with unbounded
        // parallelism across thousands of files, these trees accumulate on the LOH
        // before GC can collect them. Batching gives the GC natural collection points.
        for (int i = 0; i < filePaths.Length; i += batchSize)
        {
            var count = Math.Min(batchSize, filePaths.Length - i);
            var batch = new ArraySegment<string>(filePaths, i, count);

            Parallel.ForEach(batch, filePath =>
            {
                try
                {
                    var models = LoadModelicaFile(graph, filePath, ModelicaFileEncoding.ReadAllTextOnly(filePath));
                    foreach (var model in models)
                    {
                        modelIDs.Add(model);
                    }
                }
                catch (Exception ex)
                {
                    // Final safety net: LoadModelicaFile already absorbs parser failures via
                    // placeholder nodes, so any exception here is either an IO failure (unreadable
                    // file) or a graph-level defect. Skip the file rather than aborting the whole
                    // library load; the placeholder path inside LoadModelicaFile covers parse
                    // problems, and an IO error should not block the other files.
                    System.Diagnostics.Debug.WriteLine(
                        $"GraphBuilder.LoadModelicaFiles: skipping '{filePath}' due to {ex.GetType().Name}: {ex.Message}");
                }
            });

            // Hint GC between batches — parse trees from ExtractModels are now unreachable
            if (i + count < filePaths.Length)
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }

        return modelIDs.ToList();
    }

    /// <summary>
    /// Gives the package a directory's <c>package.mo</c> defines the order its <c>package.order</c>
    /// declares, or none when the directory has no <c>package.order</c>. The one reader of that file on
    /// disk (a supplied library's order arrives as text, through <c>ReadOnlySourceLoader</c>): a load, a
    /// changed-files update and a reload of one file each used to read it for themselves,
    /// and the reload did not read it at all, so a class written and listed by MLQT read as missing
    /// from the order until the library was loaded again.
    /// </summary>
    /// <remarks>
    /// The order belongs to the file's <b>top-level</b> package only - for <c>Blocks/package.mo</c>,
    /// <c>Modelica.Blocks</c>, not a package nested inline in it. Each line is trimmed and a blank one
    /// dropped, as a supplied library's order is: the load used to keep them as written, so the tree,
    /// which compares names without trimming, put a class listed as <c>"A "</c> last.
    /// </remarks>
    /// <returns>The id of the package given the order, or null when the directory defines none.</returns>
    public static string? ApplyPackageOrder(DirectedGraph graph, string directory)
    {
        var packageMoPath = Path.Combine(directory, "package.mo");
        var fileId = GenerateFileId(packageMoPath);
        var package = graph.GetModelsInFile(fileId).FirstOrDefault(m =>
            m.ClassType == "package"
            && (string.IsNullOrEmpty(m.ParentModelName)
                || graph.GetNode<ModelNode>(m.ParentModelName) is { } parent && parent.ContainingFileId != fileId));
        if (package is null)
            return null;

        var orderPath = Path.Combine(directory, "package.order");
        package.PackageOrder = File.Exists(orderPath)
            ? ModelicaFileEncoding.ReadAllLinesOnly(orderPath).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray()
            : null;
        return package.Id;
    }

    /// <summary>
    /// Re-reads the orders a changed <c>.mo</c> file can bear on, after it is re-parsed or deleted: the
    /// package of its own directory, which lists a class written to its own file, and - for a
    /// <c>package.mo</c> - the package above, which lists this one. A <c>package.mo</c> re-parsed is a
    /// new node with no order, so without this its package lost the order it had.
    /// </summary>
    /// <returns>The packages given their order again.</returns>
    public static List<string> ApplyPackageOrdersAround(DirectedGraph graph, string moFilePath)
    {
        var packages = new List<string>();
        if (Path.GetDirectoryName(moFilePath) is not { } directory)
            return packages;

        var directories = Path.GetFileName(moFilePath).Equals("package.mo", StringComparison.OrdinalIgnoreCase)
            ? new[] { directory, Path.GetDirectoryName(directory) }
            : new[] { directory };
        foreach (var orderDirectory in directories.OfType<string>())
            if (ApplyPackageOrder(graph, orderDirectory) is { } packageId)
                packages.Add(packageId);
        return packages;
    }

    /// <summary>
    /// Loads all Modelica files from a directory and adds them to the graph.
    /// Also reads package.order files and stores them in package model nodes.
    /// </summary>
    /// <param name="graph">The graph to populate.</param>
    /// <param name="directoryPath">Path to the directory containing Modelica files.</param>
    /// <param name="searchPattern">Search pattern for files (default: "*.mo").</param>
    /// <param name="searchOption">Search option (default: TopDirectoryOnly).</param>
    /// <returns>List models that were added.</returns>
    public static List<string> LoadModelicaDirectory(
        DirectedGraph graph,
        string directoryPath,
        string searchPattern = "*.mo",
        SearchOption searchOption = SearchOption.TopDirectoryOnly)
    {
        var filePaths = Directory.GetFiles(directoryPath, searchPattern, searchOption);
        //var fileNodes = LoadModelicaFiles(graph, filePaths);
        var modelList = LoadModelicaFiles(graph, filePaths);

        // Read package.order files for each directory that contains a package.mo
        Parallel.ForEach(filePaths, filePath =>
        {
            if (Path.GetFileName(filePath).Equals("package.mo", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(filePath) is { } directory)
                ApplyPackageOrder(graph, directory);
        });
        return modelList;
        //return fileNodes;
    }

    /// <summary>
    /// Analyzes model dependencies, extracts external resources, and discovers
    /// loadSelector parameters using a single combined visitor pass per model.
    /// Creates model-to-model dependency edges and resource nodes with edges.
    ///
    /// Optimized for performance:
    /// - Parse trees are cached during LoadModelicaFile, avoiding re-parsing
    /// - Single ModelAnalyzer visitor per model replaces three separate visitors
    /// - Parallelizes visitor traversal across models
    /// - Batches edge additions after parallel phase
    /// - Separate Pass 2 for cross-model loadSelector modification tracking
    /// </summary>
    /// <param name="graph">The graph to analyze.</param>
    /// <param name="libraries">Library information for resolving modelica:// URIs.</param>
    /// <param name="onModelFailed">Optional callback for a model that could not be analysed, or whose
    /// <paramref name="postAnalysisAction"/> threw. Without it such a model is skipped in silence: its
    /// edges are absent and any work the caller hung on the callback never happened, which reads as a
    /// smaller library rather than as a failure.</param>
    /// <param name="postAnalysisAction">Optional callback invoked for each model after dependency
    /// analysis while the parse tree is still available. This allows callers to piggyback on the
    /// parse (e.g., run style checking) without requiring a separate re-parse pass.</param>
    /// <param name="cancellationToken">Stops the run between batches of classes, or inside one, and
    /// throws <see cref="OperationCanceledException"/>. A stopped run leaves the graph as a run that
    /// never started would: not marked analysed, no resource nodes, and - when the graph was not
    /// analysed before - none of the edges it had added, so a later run is not built on half of one.</param>
    public static async Task AnalyzeDependenciesAsync(DirectedGraph graph, IEnumerable<LibraryInfo>? libraries = null, Action<string>? progressLog = null, Action<ModelNode>? postAnalysisAction = null, Action<ModelNode, Exception>? onModelFailed = null, CancellationToken cancellationToken = default)
    {
        const int batchSize = 500;
        cancellationToken.ThrowIfCancellationRequested();

        // Read before the set of classes is taken: a library loaded after this point is not in it, and
        // its load moves the generation on, so the run below does not claim to have covered it (B352).
        var generation = graph.AnalysisGeneration;

        // Placeholder nodes carry raw (unparseable) file content and already have a fatal
        // error attached — re-parsing them wastes work and produces noise. Skip them here.
        //
        // External stubs are skipped for a different reason: there is nothing in them to analyse.
        // A stub's source is a synthesized declaration — a name, a description, its extends clauses
        // and an icon — with no components, equations or resource references, so visiting it can
        // only ever produce edges to its own base classes. Nothing reads those: the analyses ask
        // what uses a *checked* class, and the edges that answer that are created from the user's
        // side when the user's own models are analysed. Reference libraries can outnumber the code
        // under check many times over (a Dymola install contributes ~38k classes), so analysing
        // them is the difference between a check that takes seconds and one that takes minutes.
        //
        // A *supplied* read-only class is not such a stub: its text declares real components,
        // connectors and visible equations, so it is analysed as a readable reference library is.
        // Without its edges, "what does this vendor component use" and "where do the vendor's own
        // examples use it" would both answer nothing for a class every other tool reads in full.
        var allModels = graph.ModelNodes
            .Where(m => !m.IsParseFailurePlaceholder
                        && ReadOnlySources.KindOf(m) != ReadOnlySourceKind.RecoveredFromDocumentation)
            .ToList();
        progressLog?.Invoke($"Starting dependency analysis for {allModels.Count} models");

        // Phase 1+2: Parse, analyze, and add edges in batches to limit peak memory.
        // ANTLR parse trees are 10-50x larger than source code and large trees land on the
        // Large Object Heap (LOH). Processing all models at once causes GC to lag behind
        // allocation, spiking memory far above the steady-state footprint.
        // Batching limits concurrent garbage to (batchSize × avg parse tree) and gives
        // the GC natural collection points between batches.
        progressLog?.Invoke("Phase 1+2: Parsing, analyzing, and adding edges in batches");
        var modelResources = new Dictionary<string, List<ExternalResourceInfo>>();
        int totalProcessed = 0;

        // Every reference is looked for among its scopes' inherited classes, so each class's bases
        // are kept for the pass rather than worked out again for every name in every class below it.
        var ancestors = new Analysis.TypeResolver.AncestorCache();
        var interfaces = new Analysis.ClassElementResolver.InterfaceCache();

        // The classes this run has given edges to, for taking them back if it is stopped. Asked between
        // batches - a batch is a second or so of a large library - and never while edges are being added.
        var withEdges = new List<string>();
        void StopIfCancelled()
        {
            if (!cancellationToken.IsCancellationRequested)
                return;
            // A graph analysed before keeps its edges: this run was adding the same ones again. One that
            // was not would otherwise keep half a run's, which nothing marks and the next run only adds to.
            if (!graph.DependenciesAnalyzed)
                foreach (var id in withEdges)
                    graph.RemoveModelDependencyEdges(id);
            progressLog?.Invoke("Dependency analysis stopped: cancelled");
            cancellationToken.ThrowIfCancellationRequested();
        }

        foreach (var batch in Batch(allModels, batchSize))
        {
            StopIfCancelled();
            var batchResults = new ConcurrentBag<(string sourceId, HashSet<string> dependencies, List<ExternalResourceInfo> resources)>();

            Parallel.ForEach(batch, model =>
            {
                try
                {
                    var parseTree = model.Definition.EnsureParsed();
                    if (parseTree == null) return;

                    var analyzer = new ModelAnalyzer(model.Id, graph, ancestors, interfaces);
                    analyzer.Visit(parseTree);

                    // Run the post-analysis callback while the parse tree is still available, under
                    // its own guard. The caller hangs its own work here — the app checks style during
                    // this pass rather than walking every class twice — and sharing one catch meant a
                    // check that threw also cost the model its dependency edges, or the other way
                    // round. Both then went missing without a word, which is how a startup run came to
                    // report fewer findings than the same check run again a minute later.
                    try
                    {
                        postAnalysisAction?.Invoke(model);
                    }
                    catch (Exception ex)
                    {
                        onModelFailed?.Invoke(model, ex);
                    }

                    // Release parse tree immediately to free memory
                    model.Definition.ParsedCode = null;

                    batchResults.Add((model.Id, analyzer.ReferencedModels, analyzer.Resources));
                }
                catch (Exception ex)
                {
                    // One model that cannot be analysed must not stop the pass, but it must not
                    // vanish from it either: its edges are missing, and everything downstream that
                    // reads them is quietly working from less than it thinks.
                    onModelFailed?.Invoke(model, ex);
                }
            });

            // Add edges from this batch (single-threaded for graph consistency)
            foreach (var (sourceId, dependencies, resources) in batchResults)
            {
                withEdges.Add(sourceId);
                foreach (var referencedModelId in dependencies)
                {
                    // Asked, not thrown and caught. AddModelUsesModel throws when either end is
                    // missing, and a reference to a class outside the loaded set is the ordinary case
                    // - MSL is referenced far more often than it is loaded. Catching that meant every
                    // *other* failure was swallowed with it (B151).
                    if (graph.GetNode<ModelNode>(referencedModelId) is null)
                        continue;

                    graph.AddModelUsesModel(sourceId, referencedModelId);
                }

                if (resources.Count > 0)
                    modelResources[sourceId] = resources;
            }

            totalProcessed += batch.Count;
            progressLog?.Invoke($"Phase 1+2: {totalProcessed}/{allModels.Count} models processed");

            // Hint GC to collect — parse trees and ANTLR token streams from this batch
            // are now unreachable. Without this hint, LOH objects accumulate across batches.
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }

        // Phase 3: LoadSelector Pass 2 — find modifications of discovered parameters
        // Now that all loadSelector and loadResource parameters are known across the graph,
        // re-scan the models that could modify one. Every model, once: a second parse of the whole
        // graph, 40s of a check of a large user library to find two resources (B282). See MayModifyATrackedParameter.
        StopIfCancelled();
        var phase3Models = allModels.Where(m => MayModifyATrackedParameter(graph, m)).ToList();
        progressLog?.Invoke($"Phase 3: LoadSelector pass 2 over {phase3Models.Count} of {allModels.Count} models");

        if (phase3Models.Count > 0)
        {
            // Built once for the whole pass: it describes the graph, not any one model.
            var parameterIndex = LoadSelectorModificationAnalyzer.ParameterIndex.Build(graph);
            totalProcessed = 0;
            foreach (var batch in Batch(phase3Models, batchSize))
            {
                StopIfCancelled();
                var pass2Results = new ConcurrentBag<(string modelId, List<ExternalResourceInfo> resources)>();

                Parallel.ForEach(batch, model =>
                {
                    try
                    {
                        var parseTree = model.Definition.EnsureParsed();
                        if (parseTree == null) return;

                        var modAnalyzer = new LoadSelectorModificationAnalyzer(model.Id, graph, parameterIndex);
                        modAnalyzer.Visit(parseTree);

                        // Release parse tree immediately
                        model.Definition.ParsedCode = null;

                        if (modAnalyzer.Resources.Count > 0)
                            pass2Results.Add((model.Id, modAnalyzer.Resources));
                    }
                    catch (Exception ex)
                    {
                        // Reported rather than skipped. One class that cannot be analysed must not
                        // stop the pass - and must not vanish from it either, which is the bargain
                        // the per-class check and the graph analyses already make with the same
                        // failure. Silent, a class simply had no resources, and nothing anywhere
                        // distinguished that from a class whose analysis threw (B151).
                        onModelFailed?.Invoke(model, ex);
                    }
                });

                // Merge pass 2 results with existing resources
                foreach (var (modelId, resources) in pass2Results)
                {
                    if (modelResources.TryGetValue(modelId, out var existingList))
                    {
                        foreach (var resource in resources)
                        {
                            if (!existingList.Any(r =>
                                r.RawPath == resource.RawPath &&
                                r.ReferenceType == resource.ReferenceType &&
                                r.ParameterName == resource.ParameterName))
                            {
                                existingList.Add(resource);
                            }
                        }
                    }
                    else
                    {
                        modelResources[modelId] = resources;
                    }
                }

                totalProcessed += batch.Count;
                progressLog?.Invoke($"Phase 3: {totalProcessed}/{phase3Models.Count} models processed");
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }
        }

        // Phase 4: Resolve paths and create resource nodes with edges. The last place to stop: from
        // here the run finishes, so the resource nodes are made all or not at all.
        StopIfCancelled();
        progressLog?.Invoke($"Phase 4: Resolving {modelResources.Count} models with external resources");
        var libraryList = libraries?.ToList() ?? new List<LibraryInfo>();
        foreach (var kvp in modelResources)
        {
            var model = graph.GetNode<ModelNode>(kvp.Key);
            if (model == null) continue;

            CreateResourceNodesAndEdges(graph, model, kvp.Value, libraryList);
        }

        // Only now are UsedModelIds/UsedByModelIds complete. Consumers that need the edges gate on
        // this flag rather than inspecting the graph, so it must be set last - and only if nothing
        // arrived while the run was going.
        if (graph.MarkDependenciesAnalyzed(generation))
            progressLog?.Invoke("Dependency analysis complete");
        else
            progressLog?.Invoke("Dependency analysis complete, but the graph changed while it ran - not marked analysed");
    }

    /// <summary>
    /// Splits a list into batches of the specified size.
    /// </summary>
    /// <summary>
    /// Whether the second loadSelector pass could find anything in <paramref name="model"/>: whether it
    /// uses a class that declares a loadSelector or loadResource parameter.
    /// </summary>
    /// <remarks>
    /// <para>The pass matches <c>T comp(name = ...)</c> where <c>T</c> itself declares <c>name</c>, so a
    /// class can only produce a result by declaring a component of such a <c>T</c> — which is a use of
    /// <c>T</c>, and the first pass has just recorded it as an edge. Measured before being relied on
    /// (B282): over a large user library with the Dymola library folder, MSL, and Buildings with MSL, every class the
    /// full pass found a resource in was among these, and on that library they are 1,211 classes of 68,746.</para>
    ///
    /// <para>Asked per class, so it serves the full analysis and the incremental one alike. The
    /// incremental one used to decide from whether a re-analysed class <i>declared</i> a tracked
    /// parameter, which is the wrong end of the relationship: editing a class to set another class's
    /// file parameter skipped the pass, and lost that resource until the next full analysis.</para>
    /// </remarks>
    public static bool MayModifyATrackedParameter(DirectedGraph graph, ModelNode model) =>
        model.UsedModelIds.Any(id => graph.GetNode<ModelNode>(id) is { } used
            && (used.LoadSelectorParameters.Count > 0 || used.LoadResourceParameters.Count > 0));

    private static IEnumerable<List<T>> Batch<T>(List<T> source, int batchSize)
    {
        for (int i = 0; i < source.Count; i += batchSize)
        {
            yield return source.GetRange(i, Math.Min(batchSize, source.Count - i));
        }
    }

    /// <summary>
    /// Analyzes dependencies for a specific subset of models, leaving all other models untouched.
    /// Use this during incremental refresh when only a few files have changed.
    ///
    /// For each model in <paramref name="modelIds"/>:
    ///   1. Clears its existing dependency edges (forward and reverse).
    ///   2. Re-runs the ModelAnalyzer visitor on its cached parse tree.
    ///   3. Rebuilds model-to-model and model-to-resource edges.
    ///
    /// After calling this, call <see cref="DirectedGraph.ReconcileDependencyEdges"/> to repair
    /// forward _edges and reverse UsedByModelIds on models NOT in the analysis set that referenced
    /// any of the re-added models.
    /// </summary>
    /// <param name="graph">The graph to update.</param>
    /// <param name="modelIds">IDs of models to re-analyze. IDs not found in the graph are ignored.</param>
    /// <param name="libraries">Library information for resolving modelica:// URIs.</param>
    /// <param name="onModelFailed">Optional callback for a model that could not be analysed, or whose
    /// <paramref name="postAnalysisAction"/> threw. Without it such a model is skipped in silence: its
    /// edges are absent and any work the caller hung on the callback never happened, which reads as a
    /// smaller library rather than as a failure.</param>
    /// <param name="postAnalysisAction">Optional callback invoked for each model after dependency
    /// analysis while the parse tree is still available.</param>
    public static async Task AnalyzeDependenciesForModelsAsync(
        DirectedGraph graph,
        IReadOnlySet<string> modelIds,
        IEnumerable<LibraryInfo>? libraries = null,
        Action<ModelNode>? postAnalysisAction = null,
        Action<ModelNode, Exception>? onModelFailed = null)
    {
        if (modelIds.Count == 0)
            return;

        var models = graph.ModelNodes
            .Where(m => modelIds.Contains(m.Id))
            .ToList();

        if (models.Count == 0)
            return;

        // Clear existing dependency edges for the models being re-analyzed
        foreach (var model in models)
            graph.RemoveModelDependencyEdges(model.Id);

        // Phase 1: Parallel analysis — same as AnalyzeDependenciesAsync but scoped to target models.
        // Parse trees are released immediately after each model to minimize memory usage.
        var analysisResults = new ConcurrentBag<(string sourceId, HashSet<string> dependencies, List<ExternalResourceInfo> resources)>();
        var ancestors = new Analysis.TypeResolver.AncestorCache();
        var interfaces = new Analysis.ClassElementResolver.InterfaceCache();

        Parallel.ForEach(models, model =>
        {
            try
            {
                var parseTree = model.Definition.EnsureParsed();
                if (parseTree == null) return;

                var analyzer = new ModelAnalyzer(model.Id, graph, ancestors, interfaces);
                analyzer.Visit(parseTree);

                // Its own guard — see the full-graph pass above.
                try
                {
                    postAnalysisAction?.Invoke(model);
                }
                catch (Exception ex)
                {
                    onModelFailed?.Invoke(model, ex);
                }

                // Release parse tree immediately to free memory
                model.Definition.ParsedCode = null;

                analysisResults.Add((model.Id, analyzer.ReferencedModels, analyzer.Resources));
            }
            catch (Exception ex)
            {
                onModelFailed?.Invoke(model, ex);
            }
        });

        // Phase 2: Batch add dependency edges
        var modelResources = new Dictionary<string, List<ExternalResourceInfo>>();
        foreach (var (sourceId, dependencies, resources) in analysisResults)
        {
            foreach (var referencedModelId in dependencies)
            {
                // See the same loop in AnalyzeDependenciesAsync: a reference to a class outside the
                // loaded set is ordinary, so it is asked about rather than thrown over (B151).
                if (graph.GetNode<ModelNode>(referencedModelId) is null)
                    continue;

                graph.AddModelUsesModel(sourceId, referencedModelId);
            }

            if (resources.Count > 0)
                modelResources[sourceId] = resources;
        }

        // Phase 3: LoadSelector Pass 2 — for the re-analysed models that could modify a tracked
        // parameter. Parse trees were released in Phase 1; EnsureParsed() re-parses on demand.
        // Decided per model by what it uses, not by whether any of them declares a parameter, which
        // skipped the pass for exactly the edit it exists for (B282). See MayModifyATrackedParameter.
        var phase3Models = models.Where(m => MayModifyATrackedParameter(graph, m)).ToList();

        if (phase3Models.Count > 0)
        {
            var pass2Results = new ConcurrentBag<(string modelId, List<ExternalResourceInfo> resources)>();
            var parameterIndex = LoadSelectorModificationAnalyzer.ParameterIndex.Build(graph);

            Parallel.ForEach(phase3Models, model =>
            {
                try
                {
                    var parseTree = model.Definition.EnsureParsed();
                    if (parseTree == null) return;

                    var modAnalyzer = new LoadSelectorModificationAnalyzer(model.Id, graph, parameterIndex);
                    modAnalyzer.Visit(parseTree);

                    // Release parse tree immediately
                    model.Definition.ParsedCode = null;

                    if (modAnalyzer.Resources.Count > 0)
                        pass2Results.Add((model.Id, modAnalyzer.Resources));
                }
                catch (Exception ex)
                {
                    // See the same pass in AnalyzeDependenciesAsync (B151).
                    onModelFailed?.Invoke(model, ex);
                }
            });

            foreach (var (modelId, resources) in pass2Results)
            {
                if (modelResources.TryGetValue(modelId, out var existingList))
                {
                    foreach (var resource in resources)
                    {
                        if (!existingList.Any(r =>
                            r.RawPath == resource.RawPath &&
                            r.ReferenceType == resource.ReferenceType &&
                            r.ParameterName == resource.ParameterName))
                        {
                            existingList.Add(resource);
                        }
                    }
                }
                else
                {
                    modelResources[modelId] = resources;
                }
            }
        }

        // Phase 4: Resolve paths and create resource nodes with edges
        var libraryList = libraries?.ToList() ?? new List<LibraryInfo>();
        foreach (var kvp in modelResources)
        {
            var model = graph.GetNode<ModelNode>(kvp.Key);
            if (model == null) continue;

            CreateResourceNodesAndEdges(graph, model, kvp.Value, libraryList);
        }

        // Parse trees were already released in Phases 1 and 3 immediately after use.
        await Task.CompletedTask; // preserve async signature for future parallel additions
    }

    /// <summary>
    /// Records one class's resource references in the graph - for the whole-graph build and the
    /// incremental one alike, which kept a copy each of this until phase 2.
    /// </summary>
    private static void CreateResourceNodesAndEdges(
        DirectedGraph graph, ModelNode model, IReadOnlyList<ExternalResourceInfo> resources, List<LibraryInfo> libraries)
    {
        // Every directory, not just the last one seen (B211). IncludeDirectory and
        // LibraryDirectory are commonly arrays - VehicleLib.Roads.Functions.Internal.readNormal
        // declares IncludeDirectory={"modelica://VehicleLib/...","modelica://VendorLib/..."} - and
        // assigning to a single variable kept whichever came last, so every #include in the
        // class was looked for in that one directory and reported missing from it.
        var includeDirectories = new List<string>();
        var libraryDirectories = new List<string>();
        var includeDirectoryUnresolved = false;

        foreach (var info in resources)
        {
            if (info.ReferenceType == ResourceReferenceType.ExternalIncludeDirectory)
                includeDirectoryUnresolved |= !AddResolved(includeDirectories, info.RawPath, libraries, FilePathOf(model, graph));
            else if (info.ReferenceType == ResourceReferenceType.ExternalLibraryDirectory)
                AddResolved(libraryDirectories, info.RawPath, libraries, FilePathOf(model, graph));
        }

        foreach (var info in resources)
            CreateResourceNodeAndEdge(graph, model, info, libraries, includeDirectories, libraryDirectories, includeDirectoryUnresolved);
    }

    /// <summary>
    /// Creates a resource node (file or directory) and an edge from the model to it.
    /// </summary>
    private static void CreateResourceNodeAndEdge(
        DirectedGraph graph,
        ModelNode model,
        ExternalResourceInfo info,
        List<LibraryInfo> libraries,
        IReadOnlyList<string> includeDirectories,
        IReadOnlyList<string> libraryDirectories,
        bool includeDirectoryUnresolved)
    {
        string? resolvedPath = null;
        bool isDirectory = false;

        switch (info.ReferenceType)
        {
            case ResourceReferenceType.LoadResource:
            case ResourceReferenceType.UriReference:
            case ResourceReferenceType.LoadSelector:
                // These are file references - resolve the modelica:// URI or relative path
                resolvedPath = ResolveResourcePath(info.RawPath, model, graph, libraries);
                break;

            case ResourceReferenceType.ExternalIncludeDirectory:
            case ResourceReferenceType.ExternalLibraryDirectory:
            case ResourceReferenceType.ExternalSourceDirectory:
                // These are directory references - create directory node AND scan for files within
                resolvedPath = ResolveModelicaUri(info.RawPath, libraries, FilePathOf(model, graph));
                if (resolvedPath == null)
                    return;   // into a library that is not loaded: cannot tell, so nothing recorded

                // Recorded whether or not the directory is there. One the annotation names and the
                // library does not have was dropped here until phase 2, so neither the tab nor
                // MLQT.Resource.Missing could report it: a class could declare an IncludeDirectory
                // that did not exist and nothing anywhere noticed.
                var dirNode = graph.GetOrCreateResourceDirectoryNode(resolvedPath);
                var dirEdge = new ResourceEdge
                {
                    RawPath = info.RawPath,
                    ReferenceType = info.ReferenceType,
                    ParameterName = info.ParameterName,
                    IsAbsolutePath = IsAbsoluteFilePath(info.RawPath)
                };
                try
                {
                    graph.AddModelReferencesResource(model.Id, dirNode.Id, dirEdge);
                }
                catch { /* Edge may already exist */ }

                if (Directory.Exists(resolvedPath))
                {
                    // Scan directory for source files and create nodes for each
                    // Note: IncludeDirectory often contains both .c and .h files in practice (e.g., C-Sources)
                    var extensions = info.ReferenceType switch
                    {
                        ResourceReferenceType.ExternalIncludeDirectory => new[] { ".c", ".cpp", ".cxx", ".h", ".hpp", ".hxx" },
                        ResourceReferenceType.ExternalSourceDirectory => new[] { ".c", ".cpp", ".cxx", ".h", ".hpp", ".hxx" },
                        ResourceReferenceType.ExternalLibraryDirectory => new[] { ".lib", ".dll", ".a", ".so", ".dylib" },
                        _ => Array.Empty<string>()
                    };
                    ScanDirectoryForFiles(graph, dirNode, extensions);
                }
                return; // Already handled

            case ResourceReferenceType.ExternalInclude:
                // Parse #include "filename.h" and resolve using IncludeDirectory
                var include = ParseIncludeDirective(info.RawPath);
                if (include is { } directive)
                {
                    // Every declared IncludeDirectory is searched, in the order written, and the
                    // first that holds the file wins (B211). A class listing two of them is
                    // ordinary - VehicleLib.Roads.Functions.Internal.readNormal names VehicleLib's and
                    // VendorLib's - and looking in only one of them reported a header that is present
                    // in the other as missing from the one it was never in.
                    var searched = includeDirectories.Count > 0
                        ? includeDirectories
                        : Existing(GetDefaultIncludeDirectory(model.Id, libraries, FilePathOf(model, graph)));

                    var incDir = FirstDirectoryHolding(searched, directive.Header);
                    if (incDir != null)
                    {
                        var candidate = Path.Combine(incDir, directive.Header);

                        // A header the library ships is tracked whether or not it is there right now
                        // — a missing one is exactly what this reporting is for. A header the
                        // compiler supplies is not the library's to ship, so its absence from
                        // Resources/Include is the normal case and not a finding (B172). Before this,
                        // every external function using the C standard library reported a missing
                        // file with nothing wrong with the library.
                        //
                        // IncludeDirectory behaves like a -I path, so a bracketed include can
                        // legitimately resolve there; whether the file is actually present is what
                        // settles it, which keeps this from hiding a header the library does ship.
                        //
                        // An IncludeDirectory into a library that is not loaded could hold the header,
                        // so a header found nowhere MLQT can see is then "cannot tell", not missing:
                        // it was reported missing from the class's own Resources/Include, a directory
                        // the class never asked the compiler to look in.
                        if (File.Exists(candidate)
                            || (!includeDirectoryUnresolved
                                && !StandardCHeaders.IsSupplied(directive.Header, directive.IsSystemInclude)))
                        {
                            resolvedPath = candidate;
                        }
                    }
                }
                break;

            case ResourceReferenceType.ExternalLibrary:
                // Resolve all platform variants of the library file
                // Searched across every declared LibraryDirectory, for the same reason as the
                // include directories above (B211).
                var libDirs = libraryDirectories.Count > 0
                    ? libraryDirectories
                    : Existing(GetDefaultLibraryDirectory(model.Id, libraries, FilePathOf(model, graph)));

                foreach (var libDir in libDirs)
                {
                    var libraryFiles = ResolveAllLibraryFiles(info.RawPath, libDir);
                    foreach (var libPath in libraryFiles)
                    {
                        var libNode = graph.GetOrCreateResourceFileNode(libPath);
                        var libEdge = new ResourceEdge
                        {
                            RawPath = info.RawPath,
                            ReferenceType = info.ReferenceType,
                            ParameterName = info.ParameterName,
                            IsAbsolutePath = false
                        };
                        try
                        {
                            graph.AddModelReferencesResource(model.Id, libNode.Id, libEdge);
                        }
                        catch
                        {
                            // Edge may already exist, ignore
                        }
                    }
                }
                return; // Already handled, don't fall through to single-file logic
        }

        if (resolvedPath == null)
            return;

        // A reference that resolves to a directory that is really there is a directory reference,
        // whatever kind of annotation named it (B208). `loadResource` is allowed to name a directory
        // — `modelica://ModelicaTest/Resources/Data` in the Modelica Standard Library does — and
        // nothing in the reference itself says which it is, so this was assumed to be a file and
        // tested with File.Exists. The directory is on disk and MLQT reported it missing.
        //
        // Asked only when the path resolved: it is a question about what is on disk, and a path that
        // is absent is left as a file, which is the right thing to report for a reference nobody can
        // satisfy either way.
        if (!isDirectory && Directory.Exists(resolvedPath))
            isDirectory = true;

        // Create the resource node
        IGraphNode resourceNode;
        if (isDirectory)
        {
            resourceNode = graph.GetOrCreateResourceDirectoryNode(resolvedPath);
        }
        else
        {
            resourceNode = graph.GetOrCreateResourceFileNode(resolvedPath);
        }

        // Create the edge
        var edge = new ResourceEdge
        {
            RawPath = info.RawPath,
            ReferenceType = info.ReferenceType,
            ParameterName = info.ParameterName,
            IsAbsolutePath = IsAbsoluteFilePath(info.RawPath)
        };

        try
        {
            graph.AddModelReferencesResource(model.Id, resourceNode.Id, edge);
        }
        catch
        {
            // Edge may already exist, ignore
        }
    }

    /// <summary>
    /// Resolves a resource path to an absolute file system path.
    /// Handles modelica:// URIs, absolute paths, and relative paths.
    /// </summary>
    private static string? ResolveResourcePath(
        string rawPath,
        ModelNode model,
        DirectedGraph graph,
        List<LibraryInfo> libraries)
    {
        if (rawPath.StartsWith("modelica://", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveModelicaUri(rawPath, libraries, FilePathOf(model, graph));
        }
        else if (Path.IsPathRooted(rawPath))
        {
            // Absolute path - use as-is
            return rawPath;
        }
        else
        {
            // Relative path - resolve relative to the file containing this model
            var containingFileId = model.ContainingFileId;
            if (containingFileId != null)
            {
                var fileNode = graph.GetNode<FileNode>(containingFileId);
                if (fileNode != null)
                {
                    var fileDir = Path.GetDirectoryName(fileNode.FilePath);
                    if (fileDir != null)
                    {
                        return Path.GetFullPath(Path.Combine(fileDir, rawPath));
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a modelica:// URI to an absolute file system path.
    /// Format: modelica://LibraryName/path/to/resource.ext
    /// or: modelica://LibraryName.SubPackage/path/to/resource.ext
    /// Also handles malformed URIs with double slashes (e.g., modelica://Lib//Resources/...)
    /// </summary>
    private static string? ResolveModelicaUri(
        string uri, List<LibraryInfo> libraries, string? referencingFilePath)
    {
        // Strip the modelica:// prefix
        if (!uri.StartsWith("modelica://", StringComparison.OrdinalIgnoreCase))
            return null;

        var path = uri.Substring("modelica://".Length);

        if (string.IsNullOrEmpty(path))
            return null;

        // Split into library identifier and resource path
        var slashIndex = path.IndexOf('/');
        if (slashIndex < 0)
            return null;

        var libraryIdentifier = path.Substring(0, slashIndex);
        var resourcePath = path.Substring(slashIndex + 1);

        // Handle malformed URIs with double slashes (e.g., modelica://Lib//Resources/...)
        // Trim any leading slashes from the resource path
        resourcePath = resourcePath.TrimStart('/');

        // Also normalize any remaining double slashes within the path
        while (resourcePath.Contains("//"))
        {
            resourcePath = resourcePath.Replace("//", "/");
        }

        if (string.IsNullOrEmpty(resourcePath))
            return null;

        // The library identifier may contain dots (e.g., "Modelica.Blocks")
        // The first part before the dot is the library name
        var libraryName = ModelicaName.RootLibraryOf(libraryIdentifier);

        // Find the library
        var library = SelectLibrary(libraries, libraryName, referencingFilePath);

        if (library == null)
            return null;

        // Get the library root directory
        var libraryRoot = library.RootPath;

        if (libraryRoot == null)
            return null;

        // If the library identifier has sub-package parts (e.g., "Modelica.Blocks"),
        // these map to subdirectories
        var subPackageParts = ModelicaName.Segments(libraryIdentifier);
        var basePath = libraryRoot;
        for (int i = 1; i < subPackageParts.Count; i++)
        {
            basePath = Path.Combine(basePath, subPackageParts[i]);
        }

        // Combine with the resource path (using OS-specific separators)
        var fullPath = Path.GetFullPath(
            Path.Combine(basePath, resourcePath.Replace('/', Path.DirectorySeparatorChar)));

        return fullPath;
    }



    /// <summary>
    /// The file a <c>modelica://</c> link in a class's documentation leads to, for showing it to a reader
    /// rather than for checking it: resolved as every other <c>modelica://</c> resource is, with what a
    /// link carries and a file path does not - a <c>#fragment</c> or <c>?query</c>, and percent-encoding
    /// (<c>%20</c>) - read first. The MCP server's documentation view gives a resource as its file this way.
    /// </summary>
    /// <param name="uri">The link's target.</param>
    /// <param name="libraries">The loaded libraries' names and roots.</param>
    /// <param name="referencingFilePath">The file the link is written in, which decides between two loaded
    /// copies of one library; null when there is none.</param>
    /// <returns>The file's absolute path; null for anything but a <c>modelica://</c> resource (a class link
    /// included), for a library not loaded, for a file that is not there, and for a path that climbs out
    /// of its library with <c>..</c> - so the answer never says whether a file elsewhere on the machine
    /// exists.</returns>
    public static string? ResolveModelicaLinkTarget(
        string uri, List<LibraryInfo> libraries, string? referencingFilePath)
    {
        const string scheme = "modelica://";
        if (!uri.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return null;

        var end = uri.IndexOfAny(['#', '?'], scheme.Length);
        var target = Uri.UnescapeDataString(end < 0 ? uri : uri[..end]);
        var path = ResolveModelicaUri(target, libraries, referencingFilePath);
        if (path is null)
            return null;

        var identifier = target[scheme.Length..target.IndexOf('/', scheme.Length)];
        var root = SelectLibrary(libraries, ModelicaName.RootLibraryOf(identifier), referencingFilePath)?.RootPath;
        if (root is null)
            return null;
        var within = Path.GetRelativePath(Path.GetFullPath(root), path);
        if (within == ".." || within.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(within))
            return null;

        return File.Exists(path) ? path : null;
    }

    /// <summary>Resolves a directory URI and records it, skipping duplicates and failures.</summary>
    /// <returns>False when the directory could not be resolved - it is in a library not loaded.</returns>
    private static bool AddResolved(
        List<string> directories, string rawPath, List<LibraryInfo> libraries, string? referencingFilePath)
    {
        var resolved = ResolveModelicaUri(rawPath, libraries, referencingFilePath);
        if (resolved is null)
            return false;

        foreach (var existing in directories)
        {
            if (string.Equals(existing, resolved, PathComparison))
                return true;
        }

        directories.Add(resolved);
        return true;
    }

    /// <summary>A one-or-no-element list, for the default directory when a class declares none.</summary>
    private static IReadOnlyList<string> Existing(string? directory) =>
        directory is null ? [] : [directory];

    /// <summary>
    /// The first of <paramref name="directories"/> that holds <paramref name="fileName"/>, or the
    /// first directory when none of them does.
    /// </summary>
    /// <remarks>
    /// Falling back to the first rather than to nothing is what keeps a genuinely absent header
    /// reportable: it still needs one definite path to be named by. Which of several is named is
    /// arbitrary, and the file is missing from all of them either way.
    /// </remarks>
    private static string? FirstDirectoryHolding(IReadOnlyList<string> directories, string fileName)
    {
        foreach (var directory in directories)
        {
            if (File.Exists(Path.Combine(directory, fileName)))
                return directory;
        }

        return directories.Count > 0 ? directories[0] : null;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Which of the loaded libraries a <c>modelica://</c> URI means, when more than one answers to
    /// the name.
    /// </summary>
    /// <remarks>
    /// <para><b>Library names are not unique across loaded libraries (B169).</b> A commercial library
    /// is routinely present twice: the encrypted build a tool ships, and the source the team has
    /// checked out. Both register under the same name — the encrypted one drops its version suffix,
    /// so "VendorLib 2026.1" is "VendorLib" — and both have a <c>Resources/</c> directory. Picking the
    /// first by name therefore picked whichever happened to load first, and a model's own resources
    /// were attached to the other copy's directory. Nine libraries collide this way in the setup it
    /// was reported from.</para>
    ///
    /// <para>Two things settle it, in order. The referencing file, when it lies inside one of the
    /// candidates: a model resolves <c>modelica://VendorLib/Resources/x</c> against the copy of VendorLib
    /// it is itself part of, longest matching root first. Then, for everything else — and that is
    /// most references, because a library naming another library's resources sits inside neither of
    /// its copies — the readable one, because <b>an encrypted library can never be the right answer
    /// while a readable copy exists.</b> Nothing can read its code, so nothing knows what it
    /// references; every reference naming it was written somewhere else.</para>
    /// </remarks>
    private static LibraryInfo? SelectLibrary(
        List<LibraryInfo> libraries, string libraryName, string? referencingFilePath)
    {
        LibraryInfo? only = null;
        List<LibraryInfo>? matches = null;

        foreach (var candidate in libraries)
        {
            if (!candidate.Name.Equals(libraryName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (only is null)
            {
                only = candidate;
                continue;
            }

            matches ??= [only];
            matches.Add(candidate);
        }

        // The ordinary case, and the one worth not allocating for: one library of that name.
        if (matches is null)
            return only;

        // The copy the referencing file is itself inside, if it is inside one. Longest root wins, so
        // a library nested inside another resolves to the nearer one.
        if (!string.IsNullOrEmpty(referencingFilePath))
        {
            LibraryInfo? owning = null;
            foreach (var candidate in matches)
            {
                if (!IsUnderRoot(referencingFilePath, candidate.RootPath))
                    continue;

                if (owning is null || candidate.RootPath.Length > owning.RootPath.Length)
                    owning = candidate;
            }

            if (owning is not null)
                return owning;
        }

        // Otherwise the readable copy, and this is the case that matters most: a reference from one
        // library into another. A model in EngineLib naming modelica://VendorLib/Resources/x sits under
        // neither VendorLib root, so the test above cannot separate them - and most references are of
        // this kind, which is why fixing only the same-library case left most resources still
        // attached to the encrypted build.
        //
        // An encrypted library can never be the right answer while a readable copy exists. Nothing
        // can read its code, so nothing knows what it references: every reference naming it was
        // written somewhere else, and the copy that someone can actually open is the one they meant.
        foreach (var candidate in matches)
        {
            if (!candidate.IsEncrypted)
                return candidate;
        }

        // Every copy is encrypted. Nothing distinguishes them, so the first keeps the old behaviour.
        return matches[0];
    }

    /// <summary>Whether a file lies inside a directory.</summary>
    private static bool IsUnderRoot(string filePath, string root)
        => PathContainment.IsWithin(filePath, root);

    /// <summary>The file a model was read from, or null when it has none (a documentation stub).</summary>
    private static string? FilePathOf(ModelNode model, DirectedGraph graph)
    {
        var containingFileId = model.ContainingFileId;
        if (containingFileId is null)
            return null;

        return graph.GetNode<FileNode>(containingFileId)?.FilePath;
    }

    /// <summary>
    /// Parses an Include directive into the file name it names and how it named it.
    /// E.g., '#include "ModelicaStandardTables.h"' returns ("ModelicaStandardTables.h", false) and
    /// '#include &lt;stdio.h&gt;' returns ("stdio.h", true).
    /// Handles both regular quotes and escaped quotes (\" from ANTLR string tokens).
    /// </summary>
    /// <remarks>
    /// The delimiter used to be discarded, and it is the part that says whether MLQT can be expected
    /// to find the file at all: angle brackets name the compiler's own search path, which MLQT does
    /// not know (B172). See <see cref="StandardCHeaders"/>.
    /// </remarks>
    private static (string Header, bool IsSystemInclude)? ParseIncludeDirective(string rawInclude)
    {
        // First unescape any escaped quotes from ANTLR token text
        // The Include annotation value comes from a Modelica string like:
        //   Include="#include \"ModelicaStandardTables.h\""
        // ANTLR preserves the escape sequence, so we need to convert \" to "
        var unescaped = rawInclude
            .Replace("\\\"", "\"")
            .Replace("\\'", "'");

        // Handle: #include "filename.h" or #include <filename.h>
        var match = System.Text.RegularExpressions.Regex.Match(
            unescaped,
            @"#include\s*(?<open>[""<])(?<header>[^"">]+)[>""]");

        if (!match.Success)
            return null;

        return (match.Groups["header"].Value, match.Groups["open"].Value == "<");
    }

    /// <summary>
    /// Gets the default IncludeDirectory for a model based on its library.
    /// Default: modelica://LibraryName/Resources/Include
    /// </summary>
    private static string? GetDefaultIncludeDirectory(
        string modelId, List<LibraryInfo> libraries, string? referencingFilePath)
    {
        var libraryName = ModelicaName.RootLibraryOf(modelId);
        var library = SelectLibrary(libraries, libraryName, referencingFilePath);

        if (library == null)
            return null;

        return Path.Combine(library.RootPath, "Resources", "Include");
    }

    /// <summary>
    /// Gets the default LibraryDirectory for a model based on its library.
    /// Default: modelica://LibraryName/Resources/Library
    /// </summary>
    private static string? GetDefaultLibraryDirectory(
        string modelId, List<LibraryInfo> libraries, string? referencingFilePath)
    {
        var libraryName = ModelicaName.RootLibraryOf(modelId);
        var library = SelectLibrary(libraries, libraryName, referencingFilePath);

        if (library == null)
            return null;

        return Path.Combine(library.RootPath, "Resources", "Library");
    }

    /// <summary>
    /// Resolves all platform variants of a library file by searching all platform
    /// and compiler subdirectories. Returns all existing library files found.
    /// </summary>
    private static List<string> ResolveAllLibraryFiles(string libraryName, string libraryDir)
    {
        var foundFiles = new List<string>();
        var addedPaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // All known platform directories
        var platforms = new[]
        {
            ("win32", new[] { ".lib", ".dll", ".a" }),
            ("win64", new[] { ".lib", ".dll", ".a" }),
            ("linux32", new[] { ".a", ".so" }),
            ("linux64", new[] { ".a", ".so" }),
            ("darwin64", new[] { ".a", ".dylib" }),
            ("darwin32", new[] { ".a", ".dylib" })
        };

        // Common compiler subdirectories to search
        var compilerDirs = new[] { "vs2022", "vs2019", "vs2017", "vs2015", "vs2013", "vs2010",
                                   "gcc", "gcc47", "gcc48", "gcc49", "clang" };

        // Search each platform directory
        foreach (var (platform, extensions) in platforms)
        {
            var platformDir = Path.Combine(libraryDir, platform);
            if (!Directory.Exists(platformDir))
                continue;

            // Search compiler subdirectories first
            foreach (var compiler in compilerDirs)
            {
                var compilerDir = Path.Combine(platformDir, compiler);
                if (Directory.Exists(compilerDir))
                {
                    SearchLibraryInDirectory(libraryName, compilerDir, extensions, foundFiles, addedPaths);
                }
            }

            // Then search platform directory directly
            SearchLibraryInDirectory(libraryName, platformDir, extensions, foundFiles, addedPaths);
        }

        // Also search library directory directly (for platform-agnostic libraries)
        var allExtensions = new[] { ".lib", ".dll", ".a", ".so", ".dylib" };
        SearchLibraryInDirectory(libraryName, libraryDir, allExtensions, foundFiles, addedPaths);

        return foundFiles;
    }

    /// <summary>
    /// Searches for library files in a specific directory and adds found files to the list.
    /// </summary>
    private static void SearchLibraryInDirectory(
        string libraryName,
        string directory,
        string[] extensions,
        List<string> foundFiles,
        HashSet<string> addedPaths)
    {
        foreach (var ext in extensions)
        {
            // Try with lib prefix (Unix convention)
            var libPath = Path.Combine(directory, $"lib{libraryName}{ext}");
            if (File.Exists(libPath))
            {
                var normalizedPath = Path.GetFullPath(libPath);
                if (addedPaths.Add(normalizedPath))
                    foundFiles.Add(normalizedPath);
            }

            // Try without lib prefix
            libPath = Path.Combine(directory, $"{libraryName}{ext}");
            if (File.Exists(libPath))
            {
                var normalizedPath = Path.GetFullPath(libPath);
                if (addedPaths.Add(normalizedPath))
                    foundFiles.Add(normalizedPath);
            }
        }
    }

    /// <summary>
    /// Scans a directory (and subdirectories) for files with the specified extensions
    /// and creates ResourceFileNode entries for each file found.
    /// </summary>
    private static void ScanDirectoryForFiles(
        DirectedGraph graph,
        ResourceDirectoryNode dirNode,
        string[] extensions)
    {
        if (!Directory.Exists(dirNode.ResolvedPath))
            return;

        try
        {
            // Scan all files in this directory and subdirectories
            // Files are added to the directory's ContainedFileIds list rather than
            // creating model-to-file edges. This allows accurate reference counting:
            // - The directory shows which models reference it
            // - Individual files only show references from direct Include directives
            foreach (var ext in extensions)
            {
                var files = Directory.GetFiles(dirNode.ResolvedPath, $"*{ext}", SearchOption.AllDirectories);
                foreach (var filePath in files)
                {
                    var normalizedPath = Path.GetFullPath(filePath);
                    var fileNode = graph.GetOrCreateResourceFileNode(normalizedPath);

                    // Track that this file is contained in this directory
                    dirNode.AddContainedFile(fileNode.Id);
                }
            }
        }
        catch
        {
            // Directory access may fail, ignore
        }
    }

    /// <summary>
    /// Checks if a path is an absolute file system path (not a modelica:// URI).
    /// </summary>
    private static bool IsAbsoluteFilePath(string path)
    {
        if (path.StartsWith("modelica://", StringComparison.OrdinalIgnoreCase))
            return false;
        return Path.IsPathRooted(path);
    }

    /// <summary>
    /// Incrementally updates a graph by re-parsing only the files that changed.
    /// Removes models from changed/deleted files and re-parses changed/added files.
    /// </summary>
    /// <param name="graph">The existing graph to update in-place.</param>
    /// <param name="rootPath">Root directory of the new checkout (where changed files are read from).</param>
    /// <param name="changedRelativeFiles">Set of relative file paths that changed (from DetectChangedFiles).
    /// A path may climb out of <paramref name="rootPath"/> (<c>../Other/x.mo</c>); every path is
    /// resolved to a full one, so a file outside the root is still stored under its own path (B384).</param>
    /// <returns>List of model IDs that were affected (removed or added), and the classes in other
    /// files below a class whose imports changed, or that name a class added or removed below their
    /// parent (see <see cref="EnclosingScopeChanges"/>).</returns>
    public static List<string> UpdateGraphForChangedFiles(
        DirectedGraph graph,
        string rootPath,
        HashSet<string> changedRelativeFiles)
    {
        var affectedModelIds = new List<string>();

        // Filter to .mo files only
        var changedMoFiles = changedRelativeFiles
            .Where(f => f.EndsWith(".mo", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var changedOrderFiles = changedRelativeFiles
            .Where(f => f.EndsWith("package.order", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Before anything is removed: what the files' classes import on behalf of the classes below
        // them that live elsewhere (B347).
        var enclosingImports = EnclosingScopeChanges.Capture(graph, changedMoFiles.Select(relativePath =>
            GenerateFileId(ResolveChangedFile(rootPath, relativePath))));

        // Step 1: Remove models from changed/deleted .mo files
        foreach (var relativePath in changedMoFiles)
        {
            var fullPath = ResolveChangedFile(rootPath, relativePath);
            var fileId = GenerateFileId(fullPath);

            // Collect models in this file before removing
            var modelsInFile = graph.GetModelsInFile(fileId).ToList();
            affectedModelIds.AddRange(modelsInFile.Select(m => m.Id));
            graph.RemoveNodes(modelsInFile.Select(m => m.Id));
            graph.RemoveNode(fileId);
        }

        // Step 2: Re-parse changed/added .mo files that still exist on disk
        var filesToReparse = changedMoFiles
            .Select(f => ResolveChangedFile(rootPath, f))
            .Where(File.Exists)
            .ToArray();

        if (filesToReparse.Length > 0)
        {
            var newModelIds = LoadModelicaFiles(graph, filesToReparse);
            affectedModelIds.AddRange(newModelIds);
        }

        affectedModelIds.AddRange(enclosingImports.DescendantsToReanalyse(graph));

        // Step 3: the orders - of every package a changed .mo file bears on, as a reload of one file
        // reads them, and of each changed package.order, a deleted one included, which leaves its
        // package with no declared order rather than the one it had.
        foreach (var relativePath in changedMoFiles)
            affectedModelIds.AddRange(ApplyPackageOrdersAround(graph, ResolveChangedFile(rootPath, relativePath)));
        foreach (var relativePath in changedOrderFiles)
        {
            if (Path.GetDirectoryName(ResolveChangedFile(rootPath, relativePath)) is { } directory
                && ApplyPackageOrder(graph, directory) is { } packageId)
                affectedModelIds.Add(packageId);
        }

        return affectedModelIds.Distinct().ToList();
    }

    /// <summary>
    /// A changed file's full path. Resolved, not merely combined: Refresh hands every pending change
    /// to one root, and a file in another working copy arrives relative to it as <c>../Other/x.mo</c>
    /// - combined, that became the <see cref="FileNode.FilePath"/>, which no path comparison matches
    /// (B384).
    /// </summary>
    private static string ResolveChangedFile(string rootPath, string relativePath) =>
        Path.GetFullPath(Path.Combine(rootPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>
    /// Generates a unique file ID from a file path.
    /// On Windows, paths are normalized to lowercase for case-insensitive matching.
    /// </summary>
    public static string GenerateFileId(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);

        // On Windows, normalize to lowercase for case-insensitive matching
        if (OperatingSystem.IsWindows())
        {
            fullPath = fullPath.ToLowerInvariant();
        }

        return $"file:{fullPath}";
    }

    /// <summary>
    /// Generates a unique model ID by combining the parent name with the model name.
    /// Uses dot notation to represent hierarchical relationships.
    /// </summary>
    /// <param name="parentName">The parent model name (can be null for top-level models).</param>
    /// <param name="modelName">The model name.</param>
    /// <returns>A unique model ID in the form "Parent.Child" or just "ModelName" for top-level models.</returns>
    public static string GenerateModelId(string? parentName, string modelName)
    {
        // Combine parent and model name for unique ID using dot notation
        return parentName!=null && parentName.Length>0 ? $"{parentName}.{modelName}" : modelName;
    }
}
