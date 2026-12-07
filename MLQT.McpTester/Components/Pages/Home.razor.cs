using Microsoft.AspNetCore.Components;
using ModelContextProtocol.Client;
using MLQT.McpTester.Services;

namespace MLQT.McpTester.Components.Pages;

/// <summary>
/// The tester's one page: connect to a stdio MCP server, pick a tool, fill its parameters from its
/// schema, call it and show the result, images included.
/// </summary>
public partial class Home : IDisposable
{
    [Inject] private McpClientService Mcp { get; set; } = null!;

    // Derived, not hard-coded: the previous literal was one machine's path, so on every other
    // machine the tester opened pre-filled with something that does not exist (B180). Empty when
    // MLQT's server cannot be found, which is a normal outcome for a tool built to talk to any
    // stdio MCP server.
    private static readonly string MlqtServerPath = McpServerLocator.Locate(
        AppContext.BaseDirectory, McpServerLocator.ExecutableName, File.Exists);

    private string _command = MlqtServerPath;
    private string _argsText = "";
    private string _workingDir = "";

    private bool _connecting;
    private bool _calling;
    private string? _connectError;
    private string? _callError;

    private McpClientTool? _selectedTool;
    private List<ToolParam> _params = new();
    private ToolResultView? _result;

    // Off by default: a rendered diagram is wider than the panel, and fitting it is what makes the
    // layout readable at a glance. Kept across calls, because someone who wants pixels wants them
    // for the next call too.
    private bool _actualSize;
    private bool _isError;

    private void FillMlqtServer() => _command = MlqtServerPath;

    private async Task Connect()
    {
        _connecting = true;
        _connectError = null;
        _selectedTool = null;
        _params = new();
        _result = null;
        await InvokeAsync(StateHasChanged);
        try
        {
            var args = string.IsNullOrWhiteSpace(_argsText)
                ? Array.Empty<string>()
                : _argsText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            await Mcp.ConnectAsync(_command, args, string.IsNullOrWhiteSpace(_workingDir) ? null : _workingDir);
        }
        catch (Exception ex)
        {
            _connectError = ex.Message;
        }
        finally
        {
            _connecting = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task Disconnect()
    {
        await Mcp.DisconnectAsync();
        _selectedTool = null;
        _params = new();
        _result = null;
        await InvokeAsync(StateHasChanged);
    }

    private void SelectTool(McpClientTool tool)
    {
        _selectedTool = tool;
        _params = ToolSchema.Parse(tool.JsonSchema);
        _result = null;
        _callError = null;
    }

    private async Task Call()
    {
        if (_selectedTool is null) return;
        _calling = true;
        _callError = null;
        _result = null;
        await InvokeAsync(StateHasChanged);
        try
        {
            var args = ToolSchema.BuildArguments(_params);
            var result = await Mcp.CallToolAsync(_selectedTool.Name, args);
            _isError = result.IsError ?? false;
            _result = ToolResultView.From(result);
        }
        catch (Exception ex)
        {
            _callError = ex.Message;
        }
        finally
        {
            _calling = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private static string FieldLabel(ToolParam p)
        => $"{p.Name}{(p.Required ? " *" : "")} ({p.Type})";

    private static string Kb(int bytes) => bytes < 1024 ? $"{bytes} B" : $"{bytes / 1024.0:0.#} kB";

    /// <summary>
    /// The transparency checkerboard every image editor uses, as a pure CSS gradient so the app
    /// carries no asset for it.
    /// </summary>
    private const string CheckerboardStyle =
        "background-color:#ffffff;"
        + "background-image:linear-gradient(45deg,#e8e8e8 25%,transparent 25%),"
        + "linear-gradient(-45deg,#e8e8e8 25%,transparent 25%),"
        + "linear-gradient(45deg,transparent 75%,#e8e8e8 75%),"
        + "linear-gradient(-45deg,transparent 75%,#e8e8e8 75%);"
        + "background-size:16px 16px;"
        + "background-position:0 0,0 8px,8px -8px,-8px 0;"
        + "display:inline-block;";

    public void Dispose() => _ = Mcp.DisconnectAsync();
}
