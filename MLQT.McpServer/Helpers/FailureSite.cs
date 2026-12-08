using System.Reflection;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// Where an exception no tool expected was thrown, as a person would name it: <c>LibraryDataService.ReloadFileAsync</c>,
/// not the compiler's <c>&lt;ReloadFileAsync&gt;d__12.MoveNext</c> - which is what an async method, a lambda or a
/// local function is to reflection, and nearly every tool is async.
/// </summary>
internal static class FailureSite
{
    /// <summary>The text an unexpected failure reports: what was thrown, where, and its message.</summary>
    public static string Describe(Exception ex) =>
        $"{ex.GetType().Name}{(Of(ex) is { } where ? $" in {where}" : string.Empty)}: {ex.Message}";

    /// <summary>The type and method that threw, compiler-generated names taken back to the source's, or null.</summary>
    public static string? Of(Exception ex) => ex.TargetSite is { } site ? Name(site) : null;

    internal static string? Name(MethodBase method)
    {
        var name = Unmangled(method.Name);
        var type = method.DeclaringType;
        // A state machine (<Run>d__4), a closure (<>c__DisplayClass4_0) or the lambdas' holder (<>c) is
        // nested in the class the code was written in; a state machine's own name is the method's.
        while (type is not null && type.Name.StartsWith('<'))
        {
            if (name == "MoveNext" && Unmangled(type.Name) is { Length: > 0 } stateMachineOf)
                name = stateMachineOf;
            type = type.DeclaringType;
        }
        return type is null ? name : $"{type.Name}.{name}";
    }

    // <Run>b__3_0 or <Run>d__4 is Run; a name with nothing between its brackets is left as it is.
    private static string Unmangled(string name)
    {
        if (!name.StartsWith('<'))
            return name;
        var close = name.IndexOf('>');
        return close > 1 ? name[1..close] : string.Empty;
    }
}
