using ModelicaGraph;
using MLQT.Services.Checking;
using Xunit;

namespace MLQT.Services.Tests.Checking;

/// <summary>
/// <see cref="LibraryCheckSession.Check"/> stopped by its cancellation token throws rather than return
/// what it had got through, which a caller would record as the whole check.
/// </summary>
public class CheckCancellationTests
{
    private static DirectedGraph Library()
    {
        var data = new LibraryDataService();
        data.AddLibraryFromFileAsync("P.mo",
                "package P \"p\"\n  model A\n  end A;\n\n  model B\n  end B;\nend P;")
            .GetAwaiter().GetResult();
        return data.CombinedGraph;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // no rule on: the parse diagnostics alone, which return early
    public async Task ACancelledCheckThrows(bool withARule)
    {
        var graph = Library();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        Assert.ThrowsAny<OperationCanceledException>(() => LibraryCheckSession.Check(
            graph, graph.ModelNodes,
            withARule ? new StyleCheckingSettings { ClassHasDescription = true } : StyleCheckingSettings.NothingEnabled(),
            new CustomDictionaryService(), new DictionaryManagerService(), cancellationToken: cancel.Token));
    }

    [Fact]
    public void AnUncancelledTokenChecksAsNoTokenDoes()
    {
        var graph = Library();
        var settings = new StyleCheckingSettings { ClassHasDescription = true };

        var without = LibraryCheckSession.Check(graph, graph.ModelNodes, settings,
            new CustomDictionaryService(), new DictionaryManagerService());
        using var cancel = new CancellationTokenSource();
        var with = LibraryCheckSession.Check(graph, graph.ModelNodes, settings,
            new CustomDictionaryService(), new DictionaryManagerService(), cancellationToken: cancel.Token);

        Assert.NotEmpty(without);
        Assert.Equal(without.Select(f => f.Fingerprint).Order(), with.Select(f => f.Fingerprint).Order());
    }
}
