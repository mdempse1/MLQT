using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;

namespace ModelicaParser.ExternalDocs;

/// <summary>
/// Everything recovered from one library's generated help directory.
/// </summary>
/// <param name="Classes">Documented classes, ordered by name.</param>
/// <param name="FilesRead">How many HTML files were parsed as class documentation.</param>
/// <param name="FilesSkipped">How many HTML files were present but not Dymola-generated class
/// documentation, and were therefore ignored.</param>
public sealed record DymolaHelpDocument(
    IReadOnlyList<DocumentedClass> Classes,
    int FilesRead,
    int FilesSkipped)
{
    public static DymolaHelpDocument Empty { get; } = new([], 0, 0);
}

/// <summary>
/// Reads a library's whole <c>help/</c> directory, or the <c>help.zip</c> that holds it, resolving
/// the one piece of information a single file cannot supply on its own: whether a <b>package</b>
/// has an icon.
///
/// <para>A class's heading carries its rendered icon, so its presence answers the question
/// directly — except for the package that owns each page, whose heading never carries one. That
/// package's icon has to come from the small image its parent showed for it in the package-content
/// table, and telling a real icon from the placeholder the generator draws for a class that has
/// none requires knowing what the placeholder looks like.</para>
///
/// <para>Rather than hard-code that (it is a rendered image, and both its content and the file
/// naming around it have changed between Dymola releases), the placeholder set is <b>calibrated
/// from the document itself</b>: every non-package class whose heading carried no icon is known to
/// have none, so whatever images those classes were given are by definition placeholders. There
/// turns out to be one per class restriction — types, connectors and records each get a different
/// default — which is why this collects a set rather than a single value.</para>
/// </summary>
public static class DymolaHelpReader
{
    /// <summary>
    /// Reads the help directory of a library. Returns <see cref="DymolaHelpDocument.Empty"/> when
    /// the directory does not exist or holds nothing recognisable, so a library that ships no
    /// usable documentation degrades to "we know nothing about it" rather than throwing.
    /// </summary>
    public static DymolaHelpDocument Read(string helpDirectory)
    {
        if (string.IsNullOrWhiteSpace(helpDirectory) || !Directory.Exists(helpDirectory))
            return DymolaHelpDocument.Empty;

        string[] files;
        try
        {
            files = Directory.GetFiles(helpDirectory, "*.html", SearchOption.TopDirectoryOnly);
        }
        catch (IOException)
        {
            return DymolaHelpDocument.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return DymolaHelpDocument.Empty;
        }

        var parsed = new ConcurrentBag<ParsedHelpFile>();
        var skipped = 0;
        Parallel.ForEach(files, file =>
        {
            var result = ParseOne(file);
            if (result is null || result.Classes.Count == 0)
            {
                Interlocked.Increment(ref skipped);
                return;
            }

            parsed.Add(result);
        });

        return Assemble(parsed, files.Length, skipped, imageName =>
        {
            var path = Path.Combine(helpDirectory, imageName);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        });
    }

    /// <summary>
    /// Reads a library's help from the <c>help.zip</c> that Dymola 2027x ships in place of the
    /// directory: the same pages and images, in a <c>help/</c> folder inside the archive. Nothing is
    /// unpacked to disk - a vendor's library folder is usually not the user's to write in.
    ///
    /// <para>Returns <see cref="DymolaHelpDocument.Empty"/> when the file is not there, is not a zip
    /// archive or holds nothing recognisable, as <see cref="Read"/> does for a directory.</para>
    /// </summary>
    public static DymolaHelpDocument ReadArchive(string helpArchivePath)
    {
        if (string.IsNullOrWhiteSpace(helpArchivePath) || !File.Exists(helpArchivePath))
            return DymolaHelpDocument.Empty;

        try
        {
            using var archive = ZipFile.OpenRead(helpArchivePath);
            var files = HelpFilesOf(archive);
            var pages = files.Where(file => IsPage(file.Key)).Select(file => file.Value).ToList();

            // An archive is read by one thread at a time, so the pages are taken out of it one by one
            // - the partitioner asks for the next under its own lock, and unbuffered, so only the
            // pages being parsed are held as text - while the parsing, which is the work, is shared.
            var parsed = new ConcurrentBag<ParsedHelpFile>();
            var skipped = 0;
            Parallel.ForEach(
                Partitioner.Create(pages.Select(ReadText), EnumerablePartitionerOptions.NoBuffering),
                text =>
                {
                    var result = text is null ? null : DymolaHelpParser.ParseFile(text);
                    if (result is null || result.Classes.Count == 0)
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }

                    parsed.Add(result);
                });

            return Assemble(parsed, pages.Count, skipped, imageName =>
                files.TryGetValue(imageName, out var entry) ? ReadBytes(entry) : null);
        }
        catch (Exception unreadable) when (IsUnreadable(unreadable))
        {
            return DymolaHelpDocument.Empty;
        }
    }

    /// <summary>
    /// Whether a <c>help.zip</c> holds any page at all, which is what makes a library one with
    /// documentation. Reads the archive's list of entries and none of their content.
    /// </summary>
    public static bool ArchiveHasPages(string helpArchivePath)
    {
        if (string.IsNullOrWhiteSpace(helpArchivePath) || !File.Exists(helpArchivePath))
            return false;

        try
        {
            using var archive = ZipFile.OpenRead(helpArchivePath);
            return HelpFilesOf(archive).Keys.Any(IsPage);
        }
        catch (Exception unreadable) when (IsUnreadable(unreadable))
        {
            return false;
        }
    }

    private static bool IsPage(string fileName) => fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnreadable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException;

    /// <summary>
    /// The files of the archive's help folder by file name: the entries directly inside
    /// <c>help/</c>, or directly at the top of an archive that has no such folder. Names are matched
    /// without regard to case, as a page's image reference is against a directory on Windows.
    /// </summary>
    private static Dictionary<string, ZipArchiveEntry> HelpFilesOf(ZipArchive archive)
    {
        const string folder = "help/";
        var entries = archive.Entries
            .Select(entry => (Name: entry.FullName.Replace('\\', '/'), Entry: entry))
            .ToList();
        var prefix = entries.Any(e => e.Name.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) ? folder : "";

        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, entry) in entries)
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var fileName = name[prefix.Length..];
            if (fileName.Length > 0 && !fileName.Contains('/'))
                files.TryAdd(fileName, entry);
        }

        return files;
    }

    /// <summary>A page's text, or null for an entry that cannot be unpacked: one bad page must not
    /// cost the library every other class, as one unreadable file in a directory does not.</summary>
    private static string? ReadText(ZipArchiveEntry entry)
    {
        try
        {
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        }
        catch (Exception unreadable) when (IsUnreadable(unreadable))
        {
            return null;
        }
    }

    private static byte[] ReadBytes(ZipArchiveEntry entry)
    {
        using var content = entry.Open();
        using var buffer = new MemoryStream();
        content.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static DymolaHelpDocument Assemble(
        ConcurrentBag<ParsedHelpFile> parsed, int files, int skipped, Func<string, byte[]?> readImage)
    {
        var byName = new Dictionary<string, DocumentedClass>(StringComparer.Ordinal);
        var iconByClass = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in parsed)
        {
            foreach (var documented in file.Classes)
                byName.TryAdd(documented.FullName, documented);

            foreach (var (name, icon) in file.IconByClass)
                iconByClass.TryAdd(name, icon);
        }

        var classes = ResolvePackageIcons(byName, iconByClass, readImage);

        return new DymolaHelpDocument(classes, files - skipped, skipped);
    }

    private static ParsedHelpFile? ParseOne(string file)
    {
        try
        {
            return DymolaHelpParser.ParseFile(File.ReadAllText(file));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<DocumentedClass> ResolvePackageIcons(
        Dictionary<string, DocumentedClass> byName,
        Dictionary<string, string> iconByClass,
        Func<string, byte[]?> readImage)
    {
        var hashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? HashOf(string imageName)
        {
            if (hashes.TryGetValue(imageName, out var cached))
                return cached;

            var hash = HashImage(readImage, imageName);
            hashes[imageName] = hash;
            return hash;
        }

        // Calibration: a class whose heading carried no icon has none, so whatever image it was
        // given in its parent's content table is a placeholder.
        var placeholders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var documented in byName.Values)
        {
            if (documented.HasIcon != false || !iconByClass.TryGetValue(documented.FullName, out var image))
                continue;

            if (HashOf(image) is { } hash)
                placeholders.Add(hash);
        }

        var resolved = new List<DocumentedClass>(byName.Count);
        foreach (var documented in byName.Values)
        {
            if (documented.HasIcon is not null)
            {
                resolved.Add(documented);
                continue;
            }

            // Unresolvable stays null. The library's root package has no parent to have shown an
            // icon for it, so this is the normal outcome for exactly one class per library.
            if (!iconByClass.TryGetValue(documented.FullName, out var image) || HashOf(image) is not { } hash)
            {
                resolved.Add(documented);
                continue;
            }

            resolved.Add(documented with
            {
                HasIcon = !placeholders.Contains(hash),
                IconImagePath = image
            });
        }

        resolved.Sort((left, right) => string.CompareOrdinal(left.FullName, right.FullName));
        return resolved;
    }

    private static string? HashImage(Func<string, byte[]?> readImage, string imageName)
    {
        try
        {
            // Icon references are plain file names beside the HTML; anything else (a path into
            // Resources, an absolute URL) is not an icon render and cannot be calibrated.
            if (imageName.Contains('/') || imageName.Contains('\\') || Path.IsPathRooted(imageName))
                return null;

            return readImage(imageName) is { } content ? Convert.ToHexString(SHA256.HashData(content)) : null;
        }
        catch (Exception unreadable) when (IsUnreadable(unreadable))
        {
            return null;
        }
    }
}
