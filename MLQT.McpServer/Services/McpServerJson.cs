using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;

namespace MLQT.McpServer.Services;

/// <summary>
/// The serializer options the tools are registered with: the SDK's own defaults, with every result and
/// argument type MLQT defines taken from contracts compiled into this assembly.
/// </summary>
/// <remarks>
/// <para><b>Why compiled in.</b> A tool result's field names are what a client reads, and reflection
/// takes them from the record's members, which an obfuscated build renames. The source generator
/// writes them into the assembly when it is built, before any obfuscator runs (B502). The SDK's
/// resolver comes after this one, for its own protocol types.</para>
/// <para><b>Every type in <c>Dtos/</c> must be listed below</b>, and <c>ObfuscationReadinessTests</c> fails
/// for one that is not - otherwise it would quietly go to the SDK's resolver, which reflects. A tool returns
/// <c>object</c>, so the compiler cannot see which types reach the wire; a tool must return one of these
/// records, never an anonymous object, which a test also holds.</para>
/// </remarks>
internal static class McpServerJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    /// <summary>
    /// A copy of <see cref="Options"/> for one server to register its tools with, never the shared
    /// instance. Microsoft.Extensions.AI keeps its tool descriptors in a static table keyed by the
    /// options object, and each descriptor holds a delegate the SDK makes that captures the server's
    /// service provider. Keyed by options that live for the process, every server ever made stayed in
    /// memory after it was disposed, with the graph of every library it had loaded; keyed by a copy,
    /// its entries go when the server does.
    /// </summary>
    public static JsonSerializerOptions ForServer()
    {
        var options = new JsonSerializerOptions(Options);
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                McpServerJsonContext.Default,
                McpJsonUtilities.DefaultOptions.TypeInfoResolver!),
        };
        options.MakeReadOnly();

        // Asked for a contract now, before any copy exists, so that the metadata cache the runtime
        // shares among equal options is made by this instance and names it. The cache keeps the options
        // that made it: left to the first use, that was the first server's copy, which these options
        // then joined and so held for the life of the process, with that server (ForServer says how).
        options.GetTypeInfo(typeof(Dtos.ToolError));
        return options;
    }
}
