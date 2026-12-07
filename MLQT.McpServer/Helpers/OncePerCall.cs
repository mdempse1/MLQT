namespace MLQT.McpServer.Helpers;

/// <summary>
/// Notes said once in a tool call that runs many operations. mlqt_edit_class wiring a bus applied one
/// add_connection per signal, and each said that the bus was expandable, so an answer carried the same
/// sentence a dozen times.
/// </summary>
/// <remarks>
/// An <see cref="AsyncLocal{T}"/>, as <see cref="EditFormatting"/>'s scopes are, so a call running
/// beside it keeps its own record. Outside a scope every note is said.
/// </remarks>
internal static class OncePerCall
{
    private static readonly AsyncLocal<HashSet<string>?> Said = new();

    /// <summary>Starts a record of what has been said, on the caller's async flow, until disposed.</summary>
    public static IDisposable Scope()
    {
        var outer = Said.Value;
        Said.Value = new HashSet<string>(StringComparer.Ordinal);
        return new Restore(outer);
    }

    /// <summary>Whether the note under <paramref name="key"/> is to be said: the first time in the scope,
    /// or always outside one.</summary>
    public static bool First(string key)
    {
        var said = Said.Value;
        if (said is null)
            return true;
        lock (said)
            return said.Add(key);
    }

    private sealed class Restore(HashSet<string>? outer) : IDisposable
    {
        public void Dispose() => Said.Value = outer;
    }
}
