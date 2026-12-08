using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MLQT.McpServer.Services;
using MLQT.McpServer.Tools;
using MLQT.Services;
using MLQT.Services.Checking;
using MLQT.Services.Interfaces;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MLQT.McpServer;

/// <summary>
/// MLQT's MCP server as a set of registrations, so another server can be built on it without copying
/// it: MLQT's own <c>Program.cs</c> is this plus a stdio transport, and a host serving tools of its own
/// adds them to the builder this returns.
/// </summary>
/// <remarks>
/// <para><b>This and <see cref="MlqtMcpServerOptions"/> are the supported surface</b> of this assembly
/// for a host built on it, with the tool names, which <c>ToolNamingTests</c> holds. The tool classes and
/// their result types are public because the SDK needs them to be, not as a promise.
/// <c>MlqtMcpServerSurfaceTests</c> holds their members and those of the <see cref="ToolUsageLogger"/>
/// the options name, in place of the public-API analyzer, which cannot track a few types of an assembly
/// without listing every other.</para>
/// <para><b>What it deliberately leaves to the host</b>: the transport, logging providers, the NLog file
/// log (MLQT's server never starts it), and the <see cref="ToolUsageLogger"/>, which reads a marker file
/// from MLQT's folder when it is constructed.</para>
/// </remarks>
public static class MlqtMcpServerExtensions
{
    /// <summary>
    /// Registers MLQT's services, its tools, its instructions and the call filter that turns a quoted
    /// boolean or number into the scalar the tool expects. Call <c>WithStdioServerTransport()</c>, or
    /// another transport, on the result.
    /// </summary>
    /// <remarks>
    /// <para>Every service is registered with <c>TryAdd</c>, so a host that registers its own first keeps
    /// it: an in-memory <see cref="ISettingsService"/>, say, where MLQT's writes <c>mcp-settings.json</c>
    /// under its own folder.</para>
    /// <para>The coercion filter is added first, which makes it the outermost: a call filter the host
    /// adds afterwards sees the arguments already coerced. It works from each tool's input schema, so it
    /// covers the host's tools as well as MLQT's.</para>
    /// <para>The same filter lets a call through only when nothing it could disturb is running: the
    /// calls that only read run together, every other call - a host's own tools included - runs alone,
    /// and they are admitted in the order they arrived. A host's own filters run inside that turn.</para>
    /// </remarks>
    public static IMcpServerBuilder AddMlqtMcpServer(this IServiceCollection services, MlqtMcpServerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Process-wide, deliberately: it reaches every thread of the host that sets no culture of its
        // own, which the README says, so a host formatting for its users sets that culture itself.
        // Modelica source and the VCS protocols are culture-invariant: the decimal separator is always
        // '.', and ',' is never a thousands separator. Default every thread to the invariant culture so
        // number parsing/formatting is never corrupted by the host machine's locale, as AddMlqtCore does
        // for the desktop host. Here rather than in a host, because a host that forgot it would be wrong
        // only on a machine whose locale writes 1,5.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

        // The desktop host's list, minus what only a desktop host needs. ISettingsService is the headless
        // JSON-file implementation; IFilePickerService / IPowerManagementService need a window and are
        // unused by the service layer, so they are omitted. Dymola/OpenModelica checking is out of scope
        // for this server. So is IStyleCheckingService, the desktop app's background checker: the tools
        // check through the shared pipeline (LibraryCheckSession) and nothing here resolved it.
        services.TryAddSingleton<ISettingsService, HeadlessSettingsService>();
        services.TryAddSingleton<ILibraryDataService, LibraryDataService>();
        services.TryAddSingleton<IFileMonitoringService, FileMonitoringService>();
        services.TryAddSingleton<IRepositoryService, RepositoryService>();
        services.TryAddSingleton<ICodeReviewService, CodeReviewService>();
        services.TryAddSingleton<IBaselineStatusService, BaselineStatusService>();
        services.TryAddSingleton<ICustomDictionaryService, CustomDictionaryService>();
        services.TryAddSingleton<IDictionaryManagerService, DictionaryManagerService>();
        services.TryAddSingleton<IImpactAnalysisService, ImpactAnalysisService>();
        services.TryAddSingleton<IExternalResourceService, ExternalResourceService>();

        // Tracks whether the opt-in analysis passes have run this session (see DependencyTools), and
        // carries the repositories whose formatting rules an edit is written with (EditFormatting).
        services.TryAddSingleton(sp => new SessionState { Repositories = sp.GetService<IRepositoryService>() });

        // A build whose tool parameters were renamed would bind no client's arguments, silently; fail
        // here instead, saying why (B502).
        ToolParameterCheck.Verify(typeof(ViewTools).Assembly);

        var toolUsageLogger = options?.ToolUsageLogger;
        var configureServer = options?.ConfigureServer;

        // One per server: every call of this server's session goes through it.
        var gate = new ToolCallGate();

        // An answer can load libraries as well as a load, so each call is noted after it as well as before.
        CallToolResult Noted(CallToolResult result, IServiceProvider? provider)
        {
            Note(provider);
            return result;
        }

        static void Note(IServiceProvider? provider)
        {
            if (provider?.GetService<SessionState>() is { } session && provider.GetService<ILibraryDataService>() is { } libraries)
                session.NoteLibraries(libraries.Libraries.ToList());
        }

        // The instructions are returned in the initialize response; see ServerInstructions for what they
        // must fit in and why. mlqt_get_guidance gives fuller, on-demand recipes.
        return services
            .AddMcpServer(o =>
            {
                o.ServerInstructions = ServerInstructions.Text;
                configureServer?.Invoke(o);
            })
            .WithToolsFromAssembly(typeof(ViewTools).Assembly, McpServerJson.Options)
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                var toolName = context.Params?.Name ?? "(unknown)";

                // Coerce string-encoded booleans/numbers ("true", "5") to their JSON type before the SDK
                // binds the arguments, so an LLM that quotes a scalar gets the intended behaviour instead of
                // an opaque invocation error. Directed by the tool's own input schema, so real string
                // parameters are safe, and a host's tools are covered as well as MLQT's.
                if (context.Params is { Name: { } name, Arguments: { } args } &&
                    context.Server.ServerOptions.ToolCollection is { } tools &&
                    tools.TryGetPrimitive(name, out var tool) &&
                    ToolArgumentCoercion.For(tool) is { IsEmpty: false } scalars)
                    context.Params.Arguments = ToolArgumentCoercion.Coerce(args, scalars);

                // A call that changes the session runs alone, and the reads run together, in the order
                // they arrived: a client sends one message's calls at once, and a diagram drawn while a
                // reload had the classes out of the graph showed them as not loaded (see ToolCallGate).
                using var turn = await gate.EnterAsync(
                    ToolCallGate.IsShared(context.Params?.Name, context.Params?.Arguments), cancellationToken);

                // When each library came in, timed by the call that loaded it, whatever loaded it (B505).
                Note(context.Services);

                // The repositories an edit is formatted with, for a session the host registered itself,
                // which MLQT's TryAdd did not make and so had none: its edits were written unformatted.
                context.Services?.GetService<SessionState>()?.Attach(context.Services.GetService<IRepositoryService>());

                if (toolUsageLogger is null)
                    return Noted(await Invoke(), context.Services);

                var stopwatch = Stopwatch.StartNew();
                try
                {
                    var result = Noted(await Invoke(), context.Services);
                    toolUsageLogger.Record(toolName, context.Params?.Arguments, stopwatch.ElapsedMilliseconds, result.IsError ?? false);
                    return result;
                }
                catch
                {
                    toolUsageLogger.Record(toolName, context.Params?.Arguments, stopwatch.ElapsedMilliseconds, isError: true);
                    throw;
                }

                // An exception a tool did not expect reached the client as "An error occurred invoking
                // '<tool>'" and nothing else: no reason, and no word on whether a file was written (the
                // first item of a 2026-12 session's report). It is answered here instead, with what it was.
                async ValueTask<CallToolResult> Invoke()
                {
                    try
                    {
                        return await next(context, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not McpException)
                    {
                        return UnexpectedFailure(toolName, ex);
                    }
                }
            }));
    }

    /// <summary>
    /// The answer to a call whose tool threw: what was thrown and where, that it is MLQT's fault rather
    /// than the caller's, and that whether a file changed is not known here - a tool that writes and can
    /// say so (<c>mlqt_edit_class</c>) catches its own and puts the file back first.
    /// </summary>
    internal static CallToolResult UnexpectedFailure(string toolName, Exception ex)
    {
        var where = ex.TargetSite is { DeclaringType: { } type } site ? $" in {type.Name}.{site.Name}" : string.Empty;
        var error = $"{toolName} failed inside MLQT: {ex.GetType().Name}{where}: {ex.Message} This is a defect in MLQT, " +
                    "not in what was asked; report it with the call. Whether the call changed a file before it failed " +
                    "is not known: read the class again (mlqt_get_class) before trying again.";
        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = System.Text.Json.JsonSerializer.Serialize(new Dtos.ToolError(error), McpServerJson.Options) }],
        };
    }
}
