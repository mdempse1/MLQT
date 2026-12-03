namespace MLQT.McpServer.Dtos;

/// <summary>One class for <c>mlqt_write_class</c>: its whole source, and the package it goes in.</summary>
public sealed class ClassToWrite
{
    public string ParentId { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public bool? Standalone { get; set; }
}

/// <summary>
/// A class <c>mlqt_write_class</c> wrote: created or replaced, and where - and the <c>package.order</c> that
/// now lists it, so the agent does not add it there again.
/// </summary>
public sealed record WrittenClassItem(string ClassId, string Action, string FilePath, string? NewContent,
    string? ListedInPackageOrder = null);

/// <summary>The classes <c>mlqt_write_class</c> wrote, in order.</summary>
/// <param name="Note">What the repositories written into leave undone: no layout option on, so nothing
/// was reordered; ApplyFormattingRules off, so mlqt_edit_class will not format; or no repository at
/// all. Null when there is nothing to say.</param>
public sealed record WriteClassResult(bool PreviewOnly, IReadOnlyList<WrittenClassItem> Written, string? Note = null);

/// <summary>A file <c>mlqt_format</c> could not format, and why.</summary>
public sealed record FormatFailureItem(string ClassId, string Error);

/// <summary>A whole library formatted by <c>mlqt_format</c>: how many files changed, which, and the ones that
/// could not be formatted.</summary>
/// <param name="Note">As <see cref="FormatCodeResult.Note"/>.</param>
public sealed record LibraryFormatResult(
    string Library,
    bool PreviewOnly,
    int Files,
    int Changed,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<FormatFailureItem> Failures,
    string? Note = null);
