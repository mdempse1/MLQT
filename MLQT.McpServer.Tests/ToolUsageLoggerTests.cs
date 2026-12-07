using System.Text.Json;
using MLQT.McpServer.Services;

namespace MLQT.McpServer.Tests;

/// <summary>
/// Tests for tool-usage logging enablement: off by default, on when the marker file is present, with the
/// MLQT_MCP_TOOL_LOG environment variable overriding the marker.
/// </summary>
public sealed class ToolUsageLoggerTests : IDisposable
{
    private const string EnvVar = "MLQT_MCP_TOOL_LOG";

    private readonly string _dir;
    private readonly string? _originalEnv;

    public ToolUsageLoggerTests()
    {
        // Each test gets a fresh, isolated log directory.
        _dir = Path.Combine(Path.GetTempPath(), "mlqt-tul-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);

        // Snapshot the env var and clear it so the marker file drives behaviour unless a test sets it.
        _originalEnv = Environment.GetEnvironmentVariable(EnvVar);
        Environment.SetEnvironmentVariable(EnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnvVar, _originalEnv);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string MarkerPath => Path.Combine(_dir, ToolUsageLogger.EnableMarkerFileName);
    private string DefaultLogPath => Path.Combine(_dir, "mcp-tool-usage.jsonl");

    [Fact]
    public void Disabled_ByDefault_WhenNoMarkerAndNoEnv()
    {
        var logger = new ToolUsageLogger(_dir);

        Assert.False(logger.IsEnabled);
        Assert.Null(logger.LogPath);
    }

    [Fact]
    public void Enabled_WhenMarkerFilePresent()
    {
        File.WriteAllText(MarkerPath, "");

        var logger = new ToolUsageLogger(_dir);

        Assert.True(logger.IsEnabled);
        Assert.Equal(DefaultLogPath, logger.LogPath);
    }

    [Fact]
    public void Record_WhenEnabled_WritesLine()
    {
        File.WriteAllText(MarkerPath, "");
        var logger = new ToolUsageLogger(_dir);

        logger.Record("mlqt_get_class_info", null, elapsedMs: 12, isError: false);

        Assert.True(File.Exists(DefaultLogPath));
        var content = File.ReadAllText(DefaultLogPath);
        Assert.Contains("mlqt_get_class_info", content);
    }

    [Fact]
    public void Record_WhenDisabled_WritesNothing()
    {
        var logger = new ToolUsageLogger(_dir);

        logger.Record("mlqt_get_class_info", null, elapsedMs: 12, isError: false);

        Assert.False(File.Exists(DefaultLogPath));
    }

    [Fact]
    public void EnvOff_ForcesDisabled_EvenWithMarkerPresent()
    {
        File.WriteAllText(MarkerPath, "");
        Environment.SetEnvironmentVariable(EnvVar, "off");

        var logger = new ToolUsageLogger(_dir);

        Assert.False(logger.IsEnabled);
    }

    [Fact]
    public void EnvPath_ForcesEnabled_AtThatPath_WithoutMarker()
    {
        var custom = Path.Combine(_dir, "custom", "usage.jsonl");
        Environment.SetEnvironmentVariable(EnvVar, custom);

        var logger = new ToolUsageLogger(_dir);

        Assert.True(logger.IsEnabled);
        Assert.Equal(custom, logger.LogPath);

        logger.Record("t", null, 1, false);
        Assert.True(File.Exists(custom));
    }

    [Fact]
    public void EnableMarkerPath_IsInLogDirectory()
    {
        var logger = new ToolUsageLogger(_dir);

        Assert.Equal(MarkerPath, logger.EnableMarkerPath);
    }

    [Fact]
    public void Record_WritesOneJsonLine_WithToolTimingErrorAndSummarisedArguments()
    {
        File.WriteAllText(MarkerPath, "");
        var logger = new ToolUsageLogger(_dir);
        using var doc = JsonDocument.Parse(
            "{\"classId\":\"A.B\",\"depth\":3,\"flag\":true,\"source\":\"" + new string('x', 250) + "\"}");
        var arguments = doc.RootElement.EnumerateObject()
            .Select(p => new KeyValuePair<string, JsonElement>(p.Name, p.Value)).ToList();

        logger.Record("mlqt_get_class", arguments, elapsedMs: 42, isError: true);

        var lines = File.ReadAllLines(DefaultLogPath);
        var line = Assert.Single(lines);
        using var entry = JsonDocument.Parse(line);
        var root = entry.RootElement;
        Assert.Equal("mlqt_get_class", root.GetProperty("tool").GetString());
        Assert.Equal(42, root.GetProperty("ms").GetInt64());
        Assert.True(root.GetProperty("error").GetBoolean());
        Assert.True(DateTime.TryParse(root.GetProperty("ts").GetString(), out _));

        var args = root.GetProperty("args");
        Assert.Equal("A.B", args.GetProperty("classId").GetString());
        Assert.Equal("3", args.GetProperty("depth").GetString());
        Assert.Equal("true", args.GetProperty("flag").GetString());
        // A long value is cut to 200 characters and marked as cut.
        Assert.Equal(new string('x', 200) + "…", args.GetProperty("source").GetString());
    }

    [Fact]
    public void Record_AppendsALinePerCall()
    {
        File.WriteAllText(MarkerPath, "");
        var logger = new ToolUsageLogger(_dir);

        logger.Record("first", null, 1, false);
        logger.Record("second", null, 2, false);

        var lines = File.ReadAllLines(DefaultLogPath);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"first\"", lines[0]);
        Assert.Contains("\"second\"", lines[1]);
    }

    [Fact]
    public void Record_WithNoArguments_WritesNullArgs()
    {
        File.WriteAllText(MarkerPath, "");
        var logger = new ToolUsageLogger(_dir);

        logger.Record("t", new List<KeyValuePair<string, JsonElement>>(), 5, false);

        using var entry = JsonDocument.Parse(Assert.Single(File.ReadAllLines(DefaultLogPath)));
        Assert.Equal(JsonValueKind.Null, entry.RootElement.GetProperty("args").ValueKind);
        Assert.False(entry.RootElement.GetProperty("error").GetBoolean());
    }

    [Fact]
    public void EnvPath_WhoseDirectoryCannotBeCreated_LeavesLoggingDisabled()
    {
        // A file stands where the log's directory would have to be created.
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "");
        Environment.SetEnvironmentVariable(EnvVar, Path.Combine(blocker, "sub", "usage.jsonl"));

        var logger = new ToolUsageLogger(_dir);

        Assert.False(logger.IsEnabled);
        Assert.Null(logger.LogPath);
    }

    [Fact]
    public void Record_WhenTheLogCannotBeWritten_DoesNotThrow()
    {
        // The log path is an existing directory, so appending to it fails - and must be swallowed.
        var asDirectory = Path.Combine(_dir, "is-a-directory");
        Directory.CreateDirectory(asDirectory);
        Environment.SetEnvironmentVariable(EnvVar, asDirectory);
        var logger = new ToolUsageLogger(_dir);
        Assert.True(logger.IsEnabled);

        var thrown = Record.Exception(() => logger.Record("t", null, 1, true));

        Assert.Null(thrown);
        Assert.True(Directory.Exists(asDirectory));
    }

    [Fact]
    public void DefaultConstructor_LooksInLocalAppDataMlqt_AndHonoursEnvOff()
    {
        Environment.SetEnvironmentVariable(EnvVar, "OFF");

        var logger = new ToolUsageLogger();

        Assert.False(logger.IsEnabled);
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MLQT",
            ToolUsageLogger.EnableMarkerFileName);
        Assert.Equal(expected, logger.EnableMarkerPath);
    }
}
