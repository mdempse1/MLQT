using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;
using MLQT.Shared.Components;
using ModelicaGraph;
using Moq;
using MudBlazor;
using Xunit;

namespace MLQT.Shared.Tests.Components;

/// <summary>
/// Whether lines to different signals of one bus may share their way into it: a switch under
/// <c>MLQT.Diagram.LineAlongAnotherLine</c>, offered only while the rule is on, written to
/// <c>StyleCheckingSettings.BusLinesMayGather</c>.
/// </summary>
public class SettingsRepositoriesBusLinesTests : MlqtComponentTestBase
{
    private const string Label = "Accept lines to different bus signals sharing their way into the bus";
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "mlqt-tests", "BusLines");
    private IRenderedComponent<MudDialogProvider> _provider = null!;

    private StyleCheckingSettings Open(bool ruleOn)
    {
        var settings = new StyleCheckingSettings { CheckLinesAlongOtherLines = ruleOn };
        var repository = new Repository { Id = "repo", Name = "Lib", LocalPath = Root, VcsRootPath = Root, StyleSettings = settings };
        var project = new ProjectProfile { Name = "Default" };
        var service = new Mock<IRepositoryService>();
        service.SetupGet(s => s.Repositories).Returns([repository]);
        service.Setup(s => s.GetProjects()).Returns([project]);
        service.Setup(s => s.GetActiveProject()).Returns(project);
        var dictionaries = new Mock<IDictionaryManagerService>();
        dictionaries.Setup(d => d.GetAvailableDictionaries()).Returns([]);

        Services.AddSingleton(service.Object);
        Services.AddSingleton(dictionaries.Object);
        Services.AddSingleton(new Mock<ISettingsService>().Object);
        Services.AddSingleton(new Mock<IFilePickerService>().Object);
        Render<MudPopoverProvider>();
        _provider = Render<MudDialogProvider>();
        Render<MudSnackbarProvider>();

        var panel = Render<SettingsRepositories>();
        panel.InvokeAsync(() => panel.Instance.OnRepoClick(repository));
        _provider.WaitForAssertion(() => Assert.Contains("Edit Repository Details", _provider.Markup));
        return settings;
    }

    [Fact]
    public void TheSwitchIsOffered_OnlyWhileTheRuleIsOn()
    {
        Open(ruleOn: false);
        Assert.DoesNotContain(Label, _provider.Markup);
    }

    [Fact]
    public void TurningTheSwitchOn_AcceptsLinesGatheredIntoABus()
    {
        var settings = Open(ruleOn: true);
        Assert.Contains(Label, _provider.Markup);
        Assert.False(settings.BusLinesMayGather);

        var input = _provider.FindAll("label").First(l => l.TextContent.Contains(Label, StringComparison.Ordinal)).QuerySelector("input")!;
        input.Change(true);

        Assert.True(settings.BusLinesMayGather);
    }
}
