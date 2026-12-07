using System.Reflection;
using System.ComponentModel;
using ModelContextProtocol.Server;
using ModelicaParser.Helpers;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Tools;

/// <summary>
/// Tools for adding/changing a class's documentation surgically: its description string, a component's
/// description string, and the Documentation(info/revisions) annotation. Complements the read-only
/// mlqt_get_class's documentation view. Each validates, parse-checks with rollback, refuses read-only files and
/// refreshes dependencies; all support preview.
/// </summary>
[Obfuscation]
public sealed class DocumentationTools
{
    private readonly ILibraryDataService _libraries;
    private readonly IRepositoryService? _repositories;
    private readonly IExternalResourceService _resources;
    private readonly SessionState _session;

    public DocumentationTools(ILibraryDataService libraries, IExternalResourceService resources, SessionState session,
        IRepositoryService? repositories = null)
    {
        _libraries = libraries;
        _repositories = repositories;
        _resources = resources;
        _session = session;
    }

    internal async Task<object> SetClassDescription(
        string classId,
        string description,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "set the description") is { } readOnlyClass)
            return readOnlyClass;

        if (string.IsNullOrEmpty(description))
            return new ToolError("description must be non-empty.");

        var (ctx, error) = ClassBodyEditor.Open(_libraries, _repositories, classId);
        if (error is not null)
            return error;

        var longSpec = ModelicaNav.LongSpec(ctx!.ClassCode);
        if (longSpec is null || longSpec.IDENT().Length == 0)
            return new ToolError($"'{classId}' has no long class body to describe (it may be a short class definition).");

        var code = ctx.ClassCode;
        var quoted = ModelicaNav.Quote(description);
        var sc = longSpec.string_comment();
        string newCode;
        // From the first STRING, not the rule's start: comments before a description are part of the
        // string_comment (B409), and replacing from its start would delete them.
        if (sc is not null && sc.STRING().Length > 0)
            newCode = code[..sc.STRING(0).Symbol.StartIndex] + quoted + code[(sc.Stop.StopIndex + 1)..];
        else
        {
            var nameStop = longSpec.IDENT(0).Symbol.StopIndex;
            newCode = code[..(nameStop + 1)] + " " + quoted + code[(nameStop + 1)..];
        }

        return ToResult(classId, await ClassBodyEditor.ApplyAsync(
            _libraries, _resources, _session, ctx, newCode, preview, $"set description of '{classId}'"));
    }

    internal async Task<object> SetComponentDescription(
        string classId,
        string componentName,
        string description,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "set a component description") is { } readOnlyClass)
            return readOnlyClass;

        if (string.IsNullOrEmpty(description))
            return new ToolError("description must be non-empty.");

        var (ctx, error) = ClassBodyEditor.Open(_libraries, _repositories, classId);
        if (error is not null)
            return error;

        var code = ctx!.ClassCode;
        var decl = ModelicaNav.FindComponent(code, componentName);
        if (decl is null)
            return new ToolError($"'{classId}' has no component named '{componentName}'.");
        if (ComponentComment.SharedWith(decl) is { Count: > 0 } sharing)
            return DiagramTools.SharedAnnotationRefusal(componentName, sharing, "description");

        var quoted = ModelicaNav.Quote(description);
        var sc = ComponentComment.Description(decl);
        string newCode;
        if (sc is not null)
            newCode = code[..sc.STRING(0).Symbol.StartIndex] + quoted + code[(sc.Stop.StopIndex + 1)..];
        else
        {
            // After the declaration - or its constraining clause - and before any annotation.
            var at = ComponentComment.DescriptionInsertOffset(decl);
            newCode = code[..at] + " " + quoted + code[at..];
        }

        return ToResult(classId, await ClassBodyEditor.ApplyAsync(
            _libraries, _resources, _session, ctx, newCode, preview, $"set description of '{componentName}'"));
    }

    internal async Task<object> SetClassDocumentation(
        string classId,
        string? info = null,
        string? revisions = null,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "set the documentation") is { } readOnlyClass)
            return readOnlyClass;

        if (info is null && revisions is null)
            return new ToolError("Provide info and/or revisions.");

        var (ctx, error) = ClassBodyEditor.Open(_libraries, _repositories, classId);
        if (error is not null)
            return error;

        var (newCode, buildError) = BuildDocumentationEdit(ctx!.ClassCode, info, revisions);
        if (buildError is not null)
            return new ToolError($"'{classId}': {buildError}");

        return ToResult(classId, await ClassBodyEditor.ApplyAsync(
            _libraries, _resources, _session, ctx, newCode!, preview, $"set documentation of '{classId}'"));
    }

    /// <summary>
    /// Documentation(info, revisions) merged into the class annotation by the writer set_class_annotation
    /// uses: the annotation that already holds Documentation, else the class's own, else a new one - never
    /// the external clause's (B446) - and an argument not given is kept as it was.
    /// </summary>
    private static (string? NewCode, string? Error) BuildDocumentationEdit(string code, string? info, string? revisions)
    {
        var parts = new List<string>();
        if (info is not null) parts.Add("info=" + ModelicaNav.Quote(info));
        if (revisions is not null) parts.Add("revisions=" + ModelicaNav.Quote(revisions));

        return ClassAnnotationWriter.TrySet(code, "Documentation(" + string.Join(", ", parts) + ")", remove: null,
            out var newCode, out _, out var error)
            ? (newCode, null)
            : (null, error + ".");
    }

    private static object ToResult(string classId, object editOutcome)
    {
        if (editOutcome is ToolError)
            return editOutcome;
        var r = (ClassEditResult)editOutcome;
        return new StructureEditResult(classId, r.FilePath, r.PreviewOnly, !r.PreviewOnly, r.AffectedCount, r.NewFileContent, null);
    }
}
