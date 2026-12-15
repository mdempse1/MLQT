using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Server;
using ModelicaParser.Helpers;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services.Checking;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Tools;

/// <summary>
/// <c>mlqt_write_class</c> and <c>mlqt_format</c>: whole classes and whole libraries in one call. In the
/// 2026-10-18 sessions <c>create_class</c> was called 27-64 times a session and <c>format_class</c> 97 times
/// in one, once per file (B503). Both call the existing tools for each class or file rather than repeat
/// them.
/// </summary>
[Obfuscation]
[McpServerToolType]
public sealed class WriteFormatTools
{
    private readonly ILibraryDataService _libraries;
    private readonly IRepositoryService _repositories;
    private readonly EditTools _edit;
    private readonly FormattingTools _formatting;
    private readonly SessionState _session;

    public WriteFormatTools(ILibraryDataService libraries, IRepositoryService repositories,
        IExternalResourceService resources, SessionState session)
    {
        _libraries = libraries;
        _repositories = repositories;
        _session = session;
        _edit = new EditTools(libraries, resources, session, repositories);
        _formatting = new FormattingTools(libraries, repositories, resources, session);
    }

    [McpServerTool(Name = "mlqt_write_class", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Write one or more whole Modelica classes, each {parentId, source, standalone?}: a class not yet " +
                 "in its parent is created there - in a file of its own in a directory package, else inside its " +
                 "parent's file - and listed in its package.order, which the answer names. One already there is " +
                 "replaced only with replace=true, so a mistaken name cannot overwrite a class. Classes are written " +
                 "in order, so a later one can go in a package an earlier one created; if one fails, the ones " +
                 "before it stay written and none after it is tried. To change part of a class, use " +
                 "mlqt_edit_class instead. Every class written is formatted with its repository's layout, " +
                 "whatever ApplyFormattingRules says; the first write into a repository says, in its note, when that " +
                 "layout reorders nothing, or when ApplyFormattingRules is off, so mlqt_edit_class will not format " +
                 "(mlqt_session's formatsWrites says it at any time). preview=true returns each file without writing (each class is then " +
                 "previewed on its own). Instead of classes, importFrom (a .mo file or a folder of them, written by " +
                 "a script or a data generator) and importInto (a package stored as a folder) bring generated " +
                 "classes in without passing their text: each gets a file of its own in the package, the package's " +
                 "within clause, the same formatting and a place in package.order, then everything is " +
                 "reloaded - a file the script wrote straight into the package's folder is adopted where it is. All " +
                 "or none: a file that cannot be imported refuses the import and says why.")]
    public async Task<object> WriteClass(
        [Description("The classes, in order. Each: {parentId: the package to put it in, source: the whole class, standalone?: own file or not}. Omit when importing.")]
        IReadOnlyList<ClassToWrite>? classes = null,
        [Description("Replace a class that already exists. Default false.")] bool replace = false,
        [Description("Return the files without writing. Default false.")] bool preview = false,
        [Description("Instead of classes: a .mo file, or a folder of .mo files, written outside MLQT to import.")] string? importFrom = null,
        [Description("With importFrom: the full id of the package (stored as a folder) to import into.")] string? importInto = null)
    {
        if (!string.IsNullOrWhiteSpace(importFrom) || !string.IsNullOrWhiteSpace(importInto))
        {
            if (classes is { Count: > 0 })
                return new ToolError("Give classes or importFrom/importInto, not both.");
            if (string.IsNullOrWhiteSpace(importFrom) || string.IsNullOrWhiteSpace(importInto))
                return new ToolError("Importing needs both importFrom (a .mo file or folder) and importInto (the package's full id).");
            // Formatted as the classes below are, so the tool writes every class the same way whichever
            // way it arrived.
            using (EditFormatting.Force())
            {
                var imported = await _edit.ImportClasses(importInto.Trim(), importFrom.Trim(), replace, preview);
                return imported is WriteClassResult result
                    ? result with { Note = RepositorySettings.AfterWrite(TargetsOf([importInto.Trim()]), session: _session) }
                    : imported;
            }
        }

        if (classes is null || classes.Count == 0)
            return new ToolError("classes must hold at least one {parentId, source}, or give importFrom and importInto.");

        var written = new List<WrittenClassItem>();
        // Every class written in a file of its own is formatted, whatever ApplyFormattingRules says: the
        // agent has finished composing it. One written into a file it shares (a class nested in a
        // package.mo) follows the repository's settings, since formatting renders the whole file.
        var sharedFile = new List<string>();
        for (var i = 0; i < classes.Count; i++)
        {
            var item = classes[i];

            // A within clause naming the parentId says what parentId says, so it is dropped rather than
            // refused - agents copy a file's text whole. One naming another package is a contradiction.
            if (!string.IsNullOrWhiteSpace(item.Source) && WithinClause.NameOf(item.Source) is { } within)
            {
                var parent = string.IsNullOrWhiteSpace(item.ParentId) ? string.Empty : item.ParentId.Trim();
                if (!string.Equals(within, parent, StringComparison.Ordinal))
                    return Failed(i, $"its source opens with 'within {within};' but its parentId is '{parent}'. " +
                                     "parentId says where the class goes: leave the within clause out, or give the " +
                                     "parentId it names.");
                item = new ClassToWrite { ParentId = item.ParentId, Source = WithinClause.Strip(item.Source), Standalone = item.Standalone };
            }

            var name = string.IsNullOrWhiteSpace(item.Source) ? null : ModelicaParserHelper.ExtractModels(item.Source).FirstOrDefault()?.Name;
            if (name is null)
                return Failed(i, "its source holds no class that parses.");
            var id = string.IsNullOrWhiteSpace(item.ParentId) ? name : $"{item.ParentId}.{name}";

            object result;
            string action;
            var sharesItsFile = false;
            using (EditFormatting.Force(id))
            {
                if (_libraries.GetModelById(id) is not null)
                {
                    if (!replace)
                        return Failed(i, $"'{id}' already exists. Pass replace=true to replace it, or use mlqt_edit_class to change part of it.");
                    sharesItsFile = ModelFilePersistence.ResolveFileOwner(_libraries, id)?.FileOwner.Id is { } owner
                                    && !string.Equals(owner, id, StringComparison.Ordinal);
                    result = await _edit.UpdateClassSource(id, item.Source, preview);
                    action = "replaced";
                }
                else
                {
                    result = await _edit.CreateClass(item.ParentId, item.Source, item.Standalone, preview);
                    action = "created";
                }
            }

            switch (result)
            {
                case ToolError error:
                    return Failed(i, error.Error);
                case CreateClassResult created:
                    sharesItsFile = created.Storage == "nested";
                    written.Add(new WrittenClassItem(created.NewClassId, action, created.FilePath, created.NewFileContent,
                        created.ListedInPackageOrder));
                    break;
                case UpdateClassSourceResult updated:
                    written.Add(new WrittenClassItem(updated.ClassId, action, updated.FilePath ?? string.Empty, updated.NewFileContent));
                    break;
            }

            // Asked of the parent for a class only previewed, which is not in the graph.
            var governing = _libraries.GetModelById(id) is not null || string.IsNullOrWhiteSpace(item.ParentId) ? id : item.ParentId;
            if (sharesItsFile && !RepositorySettings.FormatsWrites(RepositorySettings.ForClass(_libraries, _repositories, governing)))
                sharedFile.Add(id);
        }
        return new WriteClassResult(preview, written,
            RepositorySettings.AfterWrite(TargetsOf(written.Select(w => w.ClassId)), sharedFile, _session));

        ToolError Failed(int index, string why) => new(
            $"Class {index} was not written: {why}" +
            (written.Count == 0 ? " Nothing was written." :
                $" Written before it: {string.Join(", ", written.Select(w => w.ClassId))}; nothing after it was tried."));
    }

    // Asked of each class written, by its full id - not of its parent, which a top-level class replaced
    // with no parentId does not have, so the answer said nothing about its formatting. A class only
    // previewed is not in the graph, and is found by the library its id starts with.
    private IEnumerable<(LoadedLibrary, Repository?)> TargetsOf(IEnumerable<string?> classIds) =>
        classIds
            .Select(id => string.IsNullOrWhiteSpace(id) ? null
                : _libraries.GetOwningLibrary(id)
                  ?? _libraries.Libraries.FirstOrDefault(l => l.Name == ModelicaName.RootLibraryOf(id)))
            .OfType<LoadedLibrary>()
            .Select(l => (l, l.RepositoryId is { } id ? _repositories.GetRepository(id) : null));

    [McpServerTool(Name = "mlqt_format", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Format Modelica code with MLQT's formatter. Give exactly one of: classId (the file holding " +
                 "that class), library (every file of a loaded library, by name or id) or source (text, returned " +
                 "formatted; nothing is written). A class or library from a repository is formatted with that " +
                 "repository's layout settings, the ones mlqt_check judges it by; pass an option only to override " +
                 "one. A file with syntax errors, or with a class excluded from formatting, is left as it is and " +
                 "reported. preview=true formats without writing.")]
    public async Task<object> Format(
        [Description("A class: its whole file is formatted.")] string? classId = null,
        [Description("A loaded library, by name or id: every file of it is formatted.")] string? library = null,
        [Description("Modelica text to format and return. Nothing is written.")] string? source = null,
        [Description("Emit at most one of each section. Default: the repository's setting, else false.")] bool? oneOfEachSection = null,
        [Description("Move import statements to the top. Default: the repository's setting, else false.")] bool? importStatementsFirst = null,
        [Description("Order component declarations before nested class definitions. Default: the repository's setting, else false.")] bool? componentsBeforeClasses = null,
        [Description(FormattingTools.DeclarationOrderDescription)] bool? declarationOrder = null,
        [Description("Format without writing; default false.")] bool preview = false,
        CancellationToken cancellationToken = default)
    {
        var given = new[] { classId, library, source }.Count(x => !string.IsNullOrWhiteSpace(x));
        if (given != 1)
            return new ToolError("Give exactly one of classId, library or source.");

        if (!string.IsNullOrWhiteSpace(source))
            return _formatting.FormatCode(source, oneOfEachSection, importStatementsFirst, componentsBeforeClasses, declarationOrder);
        if (!string.IsNullOrWhiteSpace(classId))
            return await _formatting.FormatClass(classId, oneOfEachSection, importStatementsFirst, componentsBeforeClasses, declarationOrder, preview);

        var (lib, error) = EntityResolver.ResolveLibrary(_libraries, library!);
        if (error is not null)
            return error;
        if (lib!.IsReadOnly)
            return new ToolError($"'{lib.Name}' is a read-only library; nothing in it can be formatted.");
        // A vendor's code loaded so references into it resolve, readable or not: never written. Refused
        // once here, rather than as a failure for every file of it.
        if (!ReferenceOnlyScope.IsUsersLibrary(lib, _repositories))
            return new ToolError($"'{lib.Name}' is loaded for reference - a library you use and do not maintain - " +
                                 "so MLQT does not format it. To format it, load its source as a library of your own: " +
                                 "a folder or repository that is not marked reference only. Nothing was changed.");

        // One class per file, chosen before anything is written: each format reloads its file.
        var oneClassPerFile = _libraries.GetAllModels()
            .Where(m => !m.IsExternalStub && m.ContainingFileId is not null && _libraries.GetOwningLibrary(m.Id)?.Id == lib.Id)
            .GroupBy(m => m.ContainingFileId!, StringComparer.Ordinal)
            .Select(g => g.OrderBy(m => m.Id.Length).ThenBy(m => m.Id, StringComparer.Ordinal).First().Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        var changed = new List<string>();
        var failures = new List<FormatFailureItem>();
        // Every class of a library shares its repository, and so its layout: said once, not per file.
        string? note = null;
        // A cancelled format stops between files, each written whole; the files done by then stay done.
        foreach (var id in oneClassPerFile)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (await _formatting.FormatClass(id, oneOfEachSection, importStatementsFirst, componentsBeforeClasses, declarationOrder, preview))
            {
                case FormatClassResult formatted:
                    note ??= formatted.Note;
                    if (formatted is { Changed: true, FilePath: { } path })
                        changed.Add(path);
                    break;
                case ToolError failure:
                    failures.Add(new FormatFailureItem(id, failure.Error));
                    break;
            }
        }
        return new LibraryFormatResult(lib.Name, preview, oneClassPerFile.Count, changed.Count, changed, failures, note);
    }
}
