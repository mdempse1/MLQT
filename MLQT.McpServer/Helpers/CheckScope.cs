using MLQT.McpServer.Dtos;
using MLQT.Services.Checking;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// The one refusal every check gives a target that is not the user's own Modelica source: a library
/// loaded for reference, or a read-only one (rebuilt from a vendor's documentation, or supplied from
/// memory), or a class of either. <b>Checking needs the source of a library the user works on</b>
/// (decided 2026-12-06), so naming one of these is refused, not checked; given no target, a check
/// leaves them out (<see cref="ReferenceOnlyScope.UsersLibraries"/>).
/// </summary>
/// <remarks>
/// Here rather than in each tool because the style, spelling and references checks each take a class
/// and a library, and a rule taught to one of five entry points is the shape this repository keeps
/// finding: the untargeted check had reached reference libraries through all three.
/// </remarks>
internal static class CheckScope
{
    /// <summary>The words every refusal here carries, so a test can tell it from any other error.</summary>
    internal const string Refusal = "MLQT checks only Modelica source you work on.";

    /// <summary>The refusal for a library, or null when it is the user's and may be checked.</summary>
    public static ToolError? RefuseLibrary(LoadedLibrary library, IRepositoryService? repositories) =>
        ReferenceOnlyScope.IsUsersLibrary(library, repositories)
            ? null
            : new ToolError($"Library '{library.Name}' {WhyNot(library)} {Refusal} {HowTo}");

    /// <summary>The refusal for a class, or null when it is the user's and may be checked.</summary>
    public static ToolError? RefuseClass(
        ILibraryDataService libraries, IRepositoryService? repositories, string classId)
    {
        if (ReferenceOnlyScope.IsUsersClass(libraries, repositories)(classId))
            return null;

        var owner = libraries.GetOwningLibrary(classId);
        var why = owner is not null && !ReferenceOnlyScope.IsUsersLibrary(owner, repositories)
            ? $"is in library '{owner.Name}', which {WhyNot(owner)}"
            : "has no Modelica source: MLQT rebuilt it from its library's documentation, or the host supplied it.";
        return new ToolError($"Class '{classId}' {why} {Refusal} {HowTo}");
    }

    private const string HowTo =
        "To check it, load its source as a library of your own: a folder or repository that is not marked " +
        "reference only.";

    private static string WhyNot(LoadedLibrary library) => library.IsReadOnly
        ? "is read-only, with no Modelica source to check: MLQT rebuilt its classes from the vendor's documentation, " +
          "or the host supplied them."
        : "is loaded for reference.";
}
