using ModelicaGraph;
using ModelicaGraph.DataTypes;
using MLQT.McpServer.Dtos;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// Whether a write may go ahead. Two questions, and the second is not a matter of permissions.
///
/// <para><b>Filesystem writability.</b> A file is editable iff the OS lets this process write it,
/// which naturally scopes most edits: a user's own library is writable, whereas a reference library
/// installed under <c>Program Files</c> typically needs admin rights and is therefore read-only.
/// Multi-file operations pre-flight every target so they stay all-or-nothing.</para>
///
/// <para><b>An encrypted package is refused whatever the permissions say.</b> A class recovered from
/// a vendor's documentation has a file node pointing at the <c>package.moe</c> it came from — that
/// being the honest answer to where it lives — so an edit tool taking the class's file path at face
/// value would write a page of synthesized Modelica over an encrypted binary. Permissions do not
/// stop it: they only happen to, when the library sits somewhere the user cannot write, and a
/// library installed in a home directory or on a share sits somewhere they can. The encrypted-library
/// design note calls this "the highest-severity failure mode" and asks for a refusal rather than a
/// skip, which is what <c>ModelicaPackageSaver</c> does on the desktop side; this is the same refusal
/// on the path that does not go through it.</para>
///
/// <para><b>A file changed on disk since MLQT read it is refused</b>, because every write is composed
/// from the text MLQT read and would put the file back as it was (<see cref="ChangedSinceLoaded"/>).</para>
/// </summary>
internal static class FileWritability
{
    /// <summary>
    /// True if this process can write <paramref name="path"/>. For an existing file: it must not have
    /// the read-only attribute and must open for write (catches ACL denials). For a not-yet-existing
    /// file: its containing directory must exist and accept a new file.
    /// </summary>
    public static bool IsWritable(string path)
    {
        // Not a permissions question, but it is the honest answer to "can this be written", and it is
        // the one `mlqt_get_class's info view` reports: a stub whose library sits somewhere writable used to be
        // advertised as editable, which is an invitation to try. A class held only in memory has no
        // file at all, and its path must never be created as one.
        if (ReadOnlySources.IsReadOnlyPath(path))
            return false;

        try
        {
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                    return false;
                // Probe real write access (ACLs) without altering the file's content.
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                return true;
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) && IsDirectoryWritable(dir);
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
        catch (Exception) { return false; }
    }

    private static bool IsDirectoryWritable(string dir)
    {
        var probe = Path.Combine(dir, $".mlqt-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Guard for a single write. Returns null when writable, or a state-aware <see cref="ToolError"/>.
    /// </summary>
    public static ToolError? RequireWritable(ILibraryDataService? libraries, string path, string operation)
        => PreflightWritable(libraries, new[] { path }, operation);

    /// <summary>
    /// Guard for a multi-file operation: returns null only when EVERY path is writable, otherwise a
    /// <see cref="ToolError"/> listing the blocked files so the caller can leave the change unmade.
    /// </summary>
    /// <param name="libraries">Whose graph says when each file was read, so a file changed on disk
    /// since then is refused (<see cref="ChangedSinceLoaded"/>). Null for a write composed from what is
    /// on disk now rather than from the graph, where there is nothing for it to undo: mlqt_format and the
    /// format after an edit batch, a spelling correction, the reference rewrites of a rename or move
    /// (each re-reads the file and edits spans of it), and mlqt_write_class's import, which adopts a file
    /// a generator rewrote in place. Refusing those sent an agent to reload for a change it would not
    /// have lost.</param>
    public static ToolError? PreflightWritable(ILibraryDataService? libraries, IEnumerable<string> paths, string operation)
    {
        var pathList = paths as IReadOnlyCollection<string> ?? paths.ToList();

        // Before permissions, because this one is not about permissions and its answer does not
        // change with where the library happens to be installed.
        var encrypted = pathList
            .Where(ExternalStubBuilder.IsEncryptedPackageFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (encrypted.Count > 0)
            return new ToolError(
                $"Cannot {operation}: {string.Join(", ", encrypted.Take(10))} is an encrypted Modelica " +
                "package. Its classes are reconstructions MLQT built from the vendor's documentation so " +
                "that references into the library resolve — there is no source to edit, and writing here " +
                "would destroy the package. No files were changed.");

        var inMemory = pathList
            .Where(ReadOnlySources.IsInMemoryPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (inMemory.Count > 0)
            return new ToolError(
                $"Cannot {operation}: {string.Join(", ", inMemory.Take(10))} belongs to a read-only library " +
                "supplied from memory. Its classes describe a library whose source is not available — they " +
                "are not the vendor's source and can never be edited. Edit your own classes, which may use " +
                "them. No files were changed.");

        var blocked = pathList.Where(p => !IsWritable(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (blocked.Count > 0)
        {
            var shown = string.Join(", ", blocked.Take(10));
            var more = blocked.Count > 10 ? $" (+{blocked.Count - 10} more)" : "";
            return new ToolError(
                $"Cannot {operation}: {blocked.Count} file(s) are read-only or outside your write permissions " +
                "(for example a reference library installed under Program Files, which needs admin rights to " +
                $"modify). No files were changed. Blocked: {shown}{more}. Edit a writable copy of that library " +
                "instead.");
        }

        var changed = libraries is null ? [] : ChangedSinceLoaded(libraries, pathList);
        if (changed.Count == 0)
            return null;

        return new ToolError(
            $"Cannot {operation}: {string.Join(", ", changed.Take(10))}" +
            (changed.Count > 10 ? $" (+{changed.Count - 10} more)" : "") +
            $" {(changed.Count == 1 ? "has" : "have")} changed on disk since MLQT read {(changed.Count == 1 ? "it" : "them")} " +
            "- by another tool, a script, an editor or a VCS operation. MLQT composes an edit from the text it " +
            "read, so writing now would undo that change. No files were changed. Call mlqt_session's reload, " +
            "read the class again, and repeat the edit.");
    }

    /// <summary>
    /// The files among <paramref name="paths"/> that were changed or deleted on disk after the graph
    /// read them: their write time is not the one <see cref="GraphBuilder"/> recorded on the file's
    /// node. The MCP server does not watch files, and every write tool composes its edit from the text
    /// the graph holds, so writing over such a file silently put back what it held before - a change
    /// made with sed or by a pull disappeared at the next mlqt_edit_class, and only a simulation result
    /// showed it. A file not in the graph (a new one) or with no recorded time is not judged.
    /// </summary>
    internal static List<string> ChangedSinceLoaded(ILibraryDataService libraries, IEnumerable<string> paths)
    {
        var graph = libraries.CombinedGraph;
        var changed = new List<string>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ReadOnlySources.IsReadOnlyPath(path))
                continue;
            if (graph.GetNode<FileNode>(GraphBuilder.GenerateFileId(path))?.LoadedWriteTimeUtc is not { } readAt)
                continue;
            if (WriteTimeOf(path) != readAt)
                changed.Add(path);
        }
        return changed;
    }

    private static DateTime? WriteTimeOf(string path)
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
}
