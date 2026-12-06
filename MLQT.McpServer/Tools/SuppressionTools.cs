using System.Reflection;
using System.ComponentModel;
using ModelContextProtocol.Server;
using ModelicaParser.Helpers;
using ModelicaParser.StyleRules;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Helpers;
using MLQT.McpServer.Services;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Tools;

/// <summary>
/// Waive a style-check finding in source by writing a <c>__MLQT(suppress="…")</c> vendor annotation
/// onto the class or one of its components. The annotation is spec-sanctioned (a <c>__VendorName</c>
/// annotation, ignored by Dymola/OpenModelica) and survives reformatting — unlike a comment — so the
/// waiver stays put and is honoured by <c>mlqt check</c> and the desktop app everywhere findings are
/// produced. Every write is parse-checked with rollback and refuses read-only files.
/// </summary>
[Obfuscation]
public sealed class SuppressionTools
{
    private readonly ILibraryDataService _libraries;
    private readonly IRepositoryService? _repositories;
    private readonly IExternalResourceService _resources;
    private readonly SessionState _session;

    public SuppressionTools(ILibraryDataService libraries, IExternalResourceService resources, SessionState session,
        IRepositoryService? repositories = null)
    {
        _libraries = libraries;
        _repositories = repositories;
        _resources = resources;
        _session = session;
    }

    internal async Task<object> SuppressRule(
        string classId,
        string ruleId,
        string? component = null,
        string? reason = null,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "suppress a rule") is { } readOnlyClass)
            return readOnlyClass;

        if (string.IsNullOrWhiteSpace(ruleId))
            return new ToolError("ruleId is required — the rule to suppress, e.g. 'MLQT.Doc.ParameterDescription' or '*'.");
        ruleId = ruleId.Trim();

        // A diagnostic is not a rule and is never routed through suppression, so writing the
        // annotation would edit the source and change nothing. Refuse rather than report success:
        // the caller would otherwise conclude the finding was waived and stop looking at it.
        if (RuleIds.IsDiagnostic(ruleId) || RuleIds.IsDiagnostic("MLQT." + ruleId))
            return new ToolError(
                $"'{ruleId}' is a diagnostic, not a style rule, and cannot be suppressed. It reports that " +
                "this class could not be read or could not be checked, which means the findings for it are " +
                "incomplete — fix the source, or report the failure. See Documentation/cli.md.");

        // A suppression matches a rule id exactly - with or without its MLQT. prefix, or `*` - and every
        // finding MLQT reports carries a catalog id, so one that is not in the catalog waives nothing.
        // It was written anyway, with a note: an agent that guessed MLQT.Style.NamingConvention for
        // MLQT.Naming.Convention left a waiver in the source that did nothing, and the next clean check
        // read as though it had worked.
        if (ruleId != "*" && !RuleCatalog.IsKnown(ruleId) && !RuleCatalog.IsKnown("MLQT." + ruleId))
            return new ToolError(
                $"'{ruleId}' is not a rule id, so a suppression of it would waive nothing; nothing was written. " +
                $"Nearest: {RuleIdSuggestions.Phrase(ruleId)}. Copy the ruleId from the finding you are " +
                "waiving - every item mlqt_check and mlqt_list_findings return carries one - or look it up in " +
                "mlqt_get_guidance's rules topic, which lists every rule id.");

        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (node.IsParseFailurePlaceholder)
            return new ToolError($"Class '{classId}' failed to parse and cannot be edited.");

        var located = LocateInFile(node, classId);
        if (located.Error is not null)
            return located.Error;
        var (owner, classPath, _) = located;

        string fileContent;
        try
        {
            // Read raw so the write is a minimal edit that keeps the file's existing line endings.
            fileContent = await ModelicaFileEncoding.ReadAllTextOnlyAsync(owner!.FilePath);
        }
        catch (Exception ex)
        {
            return new ToolError($"Could not read '{owner!.FilePath}': {ex.Message}");
        }

        if (!MlqtSuppressionWriter.TryAddSuppressionToFile(fileContent, classPath, component, ruleId, reason, out var newFileContent, out var writeError))
            return new ToolError(writeError ?? "Could not add the suppression annotation.");

        var outcome = await ClassBodyEditor.PersistFileContentAsync(
            _libraries, _resources, _session, owner!.FileOwner, owner.FilePath, newFileContent, preview,
            component is null ? $"suppress '{ruleId}' on '{classId}'" : $"suppress '{ruleId}' on '{classId}.{component}'");

        if (outcome is ToolError)
            return outcome;
        var r = (ClassEditResult)outcome;
        return new StructureEditResult(classId, r.FilePath, r.PreviewOnly, !r.PreviewOnly, r.AffectedCount, r.NewFileContent, Note: null);
    }

    internal async Task<object> AcceptSpellingInClass(
        string classId,
        string word,
        string? reason = null,
        bool preview = false)
    {
        if (ReadOnlyClassGuard.Refuse(_libraries, _repositories, classId, "accept a spelling") is { } readOnlyClass)
            return readOnlyClass;

        if (string.IsNullOrWhiteSpace(word))
            return new ToolError("word is required — the word to accept in this class.");
        word = word.Trim();

        var node = _libraries.GetModelById(classId);
        if (node is null)
            return ToolDiagnostics.ClassNotFound(_libraries, classId);
        if (node.IsParseFailurePlaceholder)
            return new ToolError($"Class '{classId}' failed to parse and cannot be edited.");

        var located = LocateInFile(node, classId);
        if (located.Error is not null)
            return located.Error;
        var (owner, classPath, _) = located;

        string fileContent;
        try
        {
            fileContent = await ModelicaFileEncoding.ReadAllTextOnlyAsync(owner!.FilePath);
        }
        catch (Exception ex)
        {
            return new ToolError($"Could not read '{owner!.FilePath}': {ex.Message}");
        }

        if (!MlqtSuppressionWriter.TryAddSpellingExceptionToFile(
                fileContent, classPath, word, reason, out var newFileContent, out var writeError))
            return new ToolError(writeError ?? "Could not add the spelling annotation.");

        var outcome = await ClassBodyEditor.PersistFileContentAsync(
            _libraries, _resources, _session, owner.FileOwner, owner.FilePath, newFileContent, preview,
            $"accept the spelling '{word}' in '{classId}'");

        if (outcome is ToolError)
            return outcome;
        var r = (ClassEditResult)outcome;
        return new StructureEditResult(classId, r.FilePath, r.PreviewOnly, !r.PreviewOnly, r.AffectedCount, r.NewFileContent, null);
    }

    /// <summary>
    /// The file a class lives in and the path from that file's top class down to it.
    ///
    /// <para>We edit the on-disk file text (the ground truth, always holding the full nested
    /// structure), located by name path — robust for a nested class and a short-class <c>type</c>, and
    /// safe when the package node's stored code is a formatting "shell" that omits nested standalone
    /// classes.</para>
    /// </summary>
    private LocatedClass LocateInFile(ModelicaGraph.DataTypes.ModelNode node, string classId)
    {
        var owner = ModelFilePersistence.ResolveFileOwner(_libraries, classId);
        if (owner is null)
            return new LocatedClass(null, null, new ToolError($"Could not locate the source file for '{classId}'."));

        if (string.Equals(owner.FileOwner.Id, node.Id, StringComparison.Ordinal))
            return new LocatedClass(owner, null, null);

        var prefix = owner.FileOwner.Id + ".";
        if (!node.Id.StartsWith(prefix, StringComparison.Ordinal))
            return new LocatedClass(null, null, new ToolError($"Could not locate '{classId}' within '{owner.FilePath}'."));

        return new LocatedClass(owner, [.. ModelicaName.Segments(node.Id[prefix.Length..])], null);
    }

    private readonly record struct LocatedClass(ModelFilePersistence.FileOwnerContext? Owner, string[]? ClassPath, ToolError? Error);
}
