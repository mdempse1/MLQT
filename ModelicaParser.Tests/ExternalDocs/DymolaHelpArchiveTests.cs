using System.IO.Compression;
using System.Security.Cryptography;
using ModelicaParser.ExternalDocs;
using Xunit;

namespace ModelicaParser.Tests.ExternalDocs;

/// <summary>
/// Reading a library's help from <c>help.zip</c>, which Dymola 2027x ships in place of the
/// <c>help</c> directory for some libraries: the same pages and images, inside a <c>help/</c> folder.
///
/// <para>The promise is that a packed library reads exactly as the same library unpacked, and that
/// what cannot be read - an archive that is not one, a page that will not unpack - degrades as it
/// does for a directory: to knowing less, never to throwing.</para>
/// </summary>
public class DymolaHelpArchiveTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "mlqt-help-archive", Guid.NewGuid().ToString("N"));

    public DymolaHelpArchiveTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private const string Head =
        "<html><head><meta name=\"HTML-Generator\" content=\"Dymola\"></head><body>";

    private static string Page(string body) => Head + body + "</body></html>";

    private static string ClassHeading(string id, string simpleName, string? icon = null) =>
        $"<h2>{(icon is null ? "" : $"<img src=\"{icon}\" alt=\"{id}\">")}" +
        $"<a name=\"{id}\"></a>{simpleName}</h2>" +
        "<p><span class=\"ModelicaDescription\">described</span></p>";

    private static string ContentRow(string id, string image) =>
        $"<tr><td><img src=\"{image}\" alt=\"{id}\"><a href=\"{id}.html#{id}\">{id}</a></td>" +
        "<td>a child</td></tr>";

    private static string ContentTable(params string[] rows) =>
        "<table class=\"ModelicaTablePackageContent\">" + string.Join("", rows) + "</table>";

    /// <summary>
    /// The library <see cref="DymolaHelpReaderTests"/> works a package's icon out from: Lib.Leaf has
    /// no heading icon, so the image Lib showed for it is a placeholder, and Lib.Pack is judged by
    /// whether its own image is that placeholder.
    /// </summary>
    private static Dictionary<string, byte[]> CalibratedLibrary(string packImage, string leafImage) => new()
    {
        ["Lib.html"] = Text(Page(
            ClassHeading("Lib", "Lib") +
            ContentTable(ContentRow("Lib.Pack", packImage), ContentRow("Lib.Leaf", leafImage)) +
            ClassHeading("Lib.Leaf", "Leaf"))),
        ["Lib_Pack.html"] = Text(Page(ClassHeading("Lib.Pack", "Pack"))),
    };

    private static byte[] Text(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    private string WriteArchive(Dictionary<string, byte[]> files, string folder = "help/")
    {
        var path = Path.Combine(_root, "help.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        if (folder.Length > 0)
            archive.CreateEntry(folder);   // Dymola's archive lists the folder itself first.

        foreach (var (name, content) in files)
        {
            using var entry = archive.CreateEntry(folder + name).Open();
            entry.Write(content);
        }

        return path;
    }

    private string WriteDirectory(Dictionary<string, byte[]> files)
    {
        var directory = Path.Combine(_root, "help");
        Directory.CreateDirectory(directory);
        foreach (var (name, content) in files)
            File.WriteAllBytes(Path.Combine(directory, name), content);
        return directory;
    }

    private static DocumentedClass ClassNamed(DymolaHelpDocument document, string name) =>
        Assert.Single(document.Classes, c => c.FullName == name);

    // ── nothing to read ──

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ANameThatIsNotAFile_IsAnEmptyDocument(string path)
    {
        Assert.Same(DymolaHelpDocument.Empty, DymolaHelpReader.ReadArchive(path));
        Assert.False(DymolaHelpReader.ArchiveHasPages(path));
    }

    [Fact]
    public void AnArchiveThatIsNotThere_IsAnEmptyDocument()
    {
        var path = Path.Combine(_root, "help.zip");

        Assert.Same(DymolaHelpDocument.Empty, DymolaHelpReader.ReadArchive(path));
        Assert.False(DymolaHelpReader.ArchiveHasPages(path));
    }

    [Fact]
    public void AFileThatIsNotAZipArchive_IsAnEmptyDocument()
    {
        var path = Path.Combine(_root, "help.zip");
        File.WriteAllText(path, "not a zip archive");

        Assert.Same(DymolaHelpDocument.Empty, DymolaHelpReader.ReadArchive(path));
        Assert.False(DymolaHelpReader.ArchiveHasPages(path));
    }

    [Fact]
    public void AnArchiveHeldOpenExclusively_IsAnEmptyDocument()
    {
        var path = WriteArchive(CalibratedLibrary("pack.png", "blank.png"));
        using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Same(DymolaHelpDocument.Empty, DymolaHelpReader.ReadArchive(path));
        Assert.False(DymolaHelpReader.ArchiveHasPages(path));
    }

    [Fact]
    public void AnArchiveWithNoPagesInIt_HasNoneAndReadsAsNothing()
    {
        var path = WriteArchive(new() { ["readme.txt"] = Text("not html") });

        Assert.False(DymolaHelpReader.ArchiveHasPages(path));
        Assert.Empty(DymolaHelpReader.ReadArchive(path).Classes);
    }

    [Fact]
    public void APageThatIsNotGeneratedDocumentation_IsCountedAsSkipped()
    {
        var path = WriteArchive(new()
        {
            ["hand-written.html"] = Text("<html><body><h2>Not Dymola</h2></body></html>"),
        });

        var document = DymolaHelpReader.ReadArchive(path);

        Assert.True(DymolaHelpReader.ArchiveHasPages(path));
        Assert.Empty(document.Classes);
        Assert.Equal(1, document.FilesSkipped);
    }

    // ── the ordinary case ──

    [Fact]
    public void ClassesAreRecoveredFromEveryPageInTheHelpFolder()
    {
        var path = WriteArchive(new()
        {
            ["Lib.html"] = Text(Page(ClassHeading("Lib", "Lib"))),
            ["Lib_Sub.html"] = Text(Page(ClassHeading("Lib.Sub.A", "A"))),
        });

        var document = DymolaHelpReader.ReadArchive(path);

        Assert.True(DymolaHelpReader.ArchiveHasPages(path));
        Assert.Equal(2, document.FilesRead);
        Assert.Contains(document.Classes, c => c.FullName == "Lib");
        Assert.Contains(document.Classes, c => c.FullName == "Lib.Sub.A");
    }

    [Fact]
    public void AnArchiveWithItsPagesAtTheTop_IsReadToo()
    {
        // Dymola puts them in a help/ folder. One packed without it holds the same pages.
        var path = WriteArchive(new() { ["Lib.html"] = Text(Page(ClassHeading("Lib", "Lib"))) }, folder: "");

        Assert.True(DymolaHelpReader.ArchiveHasPages(path));
        Assert.Contains(DymolaHelpReader.ReadArchive(path).Classes, c => c.FullName == "Lib");
    }

    [Fact]
    public void OnlyTheHelpFoldersOwnPagesAreRead()
    {
        // As a directory is read: its own files, not a subfolder's, and nothing beside it.
        var path = WriteArchive(new()
        {
            ["Lib.html"] = Text(Page(ClassHeading("Lib", "Lib"))),
            ["nested/Deeper.html"] = Text(Page(ClassHeading("Deeper", "Deeper"))),
        });

        var document = DymolaHelpReader.ReadArchive(path);

        Assert.Equal(1, document.FilesRead);
        Assert.DoesNotContain(document.Classes, c => c.FullName == "Deeper");
    }

    [Fact]
    public void APackedLibrary_ReadsAsTheSameLibraryUnpacked()
    {
        // Many pages, so the parallel read is exercised, and the icons, which come out of the
        // archive by name.
        var files = CalibratedLibrary("pack.png", "blank.png");
        files["pack.png"] = RandomNumberGenerator.GetBytes(64);
        files["blank.png"] = RandomNumberGenerator.GetBytes(64);
        for (var i = 0; i < 200; i++)
        {
            files[$"Lib_Pack_P{i}.html"] = Text(Page(
                ClassHeading($"Lib.Pack.P{i}", $"P{i}") +
                ClassHeading($"Lib.Pack.P{i}.Drawn", "Drawn", "pack.png") +
                ClassHeading($"Lib.Pack.P{i}.Plain", "Plain")));
        }

        var unpacked = DymolaHelpReader.Read(WriteDirectory(files));
        var packed = DymolaHelpReader.ReadArchive(WriteArchive(files));

        Assert.Equal(603, packed.Classes.Count);
        Assert.Equal(unpacked.FilesRead, packed.FilesRead);
        Assert.Equal(unpacked.FilesSkipped, packed.FilesSkipped);
        Assert.Equal(
            unpacked.Classes.Select(c => (c.FullName, c.Description, c.HasIcon, c.IconImagePath)),
            packed.Classes.Select(c => (c.FullName, c.Description, c.HasIcon, c.IconImagePath)));
    }

    // ── icons ──

    [Fact]
    public void APackageShownWithAnImageNoIconlessClassWasGiven_HasAnIcon()
    {
        var files = CalibratedLibrary("pack.png", "blank.png");
        files["pack.png"] = RandomNumberGenerator.GetBytes(64);
        files["blank.png"] = RandomNumberGenerator.GetBytes(64);

        var pack = ClassNamed(DymolaHelpReader.ReadArchive(WriteArchive(files)), "Lib.Pack");

        Assert.True(pack.HasIcon);
        Assert.Equal("pack.png", pack.IconImagePath);
    }

    [Fact]
    public void APackageShownWithThePlaceholderImage_HasNone()
    {
        var files = CalibratedLibrary("blank.png", "blank.png");
        files["blank.png"] = RandomNumberGenerator.GetBytes(64);

        Assert.False(ClassNamed(DymolaHelpReader.ReadArchive(WriteArchive(files)), "Lib.Pack").HasIcon);
    }

    [Fact]
    public void AnImageNamedInAnotherCase_IsStillFound()
    {
        // A directory on Windows finds it, and the same library must not read differently packed.
        var files = CalibratedLibrary("BLANK.png", "blank.png");
        files["blank.png"] = RandomNumberGenerator.GetBytes(64);

        Assert.False(ClassNamed(DymolaHelpReader.ReadArchive(WriteArchive(files)), "Lib.Pack").HasIcon);
    }

    [Fact]
    public void AnIconThatIsNotInTheArchive_LeavesThePackageUnknown()
    {
        var files = CalibratedLibrary("never-packed.png", "blank.png");
        files["blank.png"] = RandomNumberGenerator.GetBytes(64);

        Assert.Null(ClassNamed(DymolaHelpReader.ReadArchive(WriteArchive(files)), "Lib.Pack").HasIcon);
    }

    [Fact]
    public void AnIconReferenceOutsideTheHelpFolder_LeavesThePackageUnknown()
    {
        var files = CalibratedLibrary("../Resources/Images/logo.png", "blank.png");
        files["blank.png"] = RandomNumberGenerator.GetBytes(64);

        Assert.Null(ClassNamed(DymolaHelpReader.ReadArchive(WriteArchive(files)), "Lib.Pack").HasIcon);
    }

    // ── an entry that will not unpack ──

    /// <summary>
    /// Breaks one entry's own header, so the archive still lists it - the list is at the end of the
    /// file - and opening it fails. An entry's header is the 30 bytes before the first place its
    /// name appears, and starts with a four-byte signature.
    /// </summary>
    private static void CorruptEntry(string archivePath, string entryName)
    {
        var bytes = File.ReadAllBytes(archivePath);
        var name = bytes.AsSpan().IndexOf(Text(entryName));
        Assert.True(name >= 30, $"no entry named {entryName}");
        bytes[name - 30] ^= 0xFF;
        File.WriteAllBytes(archivePath, bytes);

        using var archive = ZipFile.OpenRead(archivePath);
        Assert.Throws<InvalidDataException>(() => archive.GetEntry(entryName)!.Open());
    }

    [Fact]
    public void APageThatWillNotUnpack_IsSkippedRatherThanFailingTheWholeRead()
    {
        var path = WriteArchive(new()
        {
            ["Lib.html"] = Text(Page(ClassHeading("Lib.A", "A"))),
            ["Bad.html"] = Text(Page(ClassHeading("Lib.B", "B"))),
        });
        CorruptEntry(path, "help/Bad.html");

        var document = DymolaHelpReader.ReadArchive(path);

        Assert.Contains(document.Classes, c => c.FullName == "Lib.A");
        Assert.DoesNotContain(document.Classes, c => c.FullName == "Lib.B");
        Assert.Equal(1, document.FilesRead);
        Assert.Equal(1, document.FilesSkipped);
    }

    [Fact]
    public void AnIconThatWillNotUnpack_LeavesThePackageUnknown()
    {
        var files = CalibratedLibrary("pack.png", "blank.png");
        files["pack.png"] = RandomNumberGenerator.GetBytes(64);
        files["blank.png"] = RandomNumberGenerator.GetBytes(64);
        var path = WriteArchive(files);
        CorruptEntry(path, "help/pack.png");

        var document = DymolaHelpReader.ReadArchive(path);

        Assert.Null(ClassNamed(document, "Lib.Pack").HasIcon);
        Assert.False(ClassNamed(document, "Lib.Leaf").HasIcon);
    }
}
