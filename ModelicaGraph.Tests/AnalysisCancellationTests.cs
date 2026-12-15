using ModelicaGraph.DataTypes;

namespace ModelicaGraph.Tests;

/// <summary>
/// <see cref="GraphBuilder.AnalyzeDependenciesAsync"/> stopped by its cancellation token: the graph is
/// left as a run that never started would leave it, so a stopped run cannot pass for a finished one and a
/// later run is not built on half of it.
/// </summary>
public sealed class AnalysisCancellationTests
{
    // More than one batch of the analysis (500), so a run can be stopped between batches.
    private const int Users = 600;

    private static DirectedGraph GraphOfUsers()
    {
        var graph = new DirectedGraph();
        graph.AddNode(new ModelNode("A", "A", "model A\n  Real x;\nend A;"));
        for (var i = 0; i < Users; i++)
            graph.AddNode(new ModelNode($"U{i}", $"U{i}", $"model U{i}\n  A a;\nend U{i};"));
        return graph;
    }

    private static int EdgeCount(DirectedGraph graph) => graph.ModelNodes.Sum(m => m.UsedModelIds.Count);

    [Fact]
    public async Task ARunCancelledBeforeItStartsChangesNothing()
    {
        var graph = GraphOfUsers();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => GraphBuilder.AnalyzeDependenciesAsync(graph, cancellationToken: cancel.Token));

        Assert.False(graph.DependenciesAnalyzed);
        Assert.Equal(0, EdgeCount(graph));
    }

    [Fact]
    public async Task ARunStoppedAfterABatchTakesBackTheEdgesItAdded()
    {
        var graph = GraphOfUsers();
        using var cancel = new CancellationTokenSource();
        var edgesWhenStopped = -1;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GraphBuilder.AnalyzeDependenciesAsync(graph,
            progressLog: message =>
            {
                // Logged once a batch's edges are in: the first batch has added its edges here.
                if (edgesWhenStopped < 0 && message.StartsWith("Phase 1+2: 500/", StringComparison.Ordinal))
                {
                    edgesWhenStopped = EdgeCount(graph);
                    cancel.Cancel();
                }
            },
            cancellationToken: cancel.Token));

        Assert.True(edgesWhenStopped > 0, "the run was not stopped part way, so nothing below is tested");
        Assert.False(graph.DependenciesAnalyzed);
        Assert.Equal(0, EdgeCount(graph));
        Assert.Empty(graph.GetModelUsedBy("A"));
    }

    [Fact]
    public async Task ARunAfterAStoppedOneGivesWhatAFreshRunGives()
    {
        var stopped = GraphOfUsers();
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GraphBuilder.AnalyzeDependenciesAsync(stopped,
            progressLog: message =>
            {
                if (message.StartsWith("Phase 1+2: 500/", StringComparison.Ordinal))
                    cancel.Cancel();
            },
            cancellationToken: cancel.Token));

        await GraphBuilder.AnalyzeDependenciesAsync(stopped, cancellationToken: TestContext.Current.CancellationToken);

        var fresh = GraphOfUsers();
        await GraphBuilder.AnalyzeDependenciesAsync(fresh, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(stopped.DependenciesAnalyzed);
        Assert.Equal(Users, EdgeCount(fresh));
        Assert.Equal(EdgeCount(fresh), EdgeCount(stopped));
        Assert.Equal(fresh.GetModelUsedBy("A").Count(), stopped.GetModelUsedBy("A").Count());
    }

    [Fact]
    public async Task AnAnalysedGraphKeepsItsEdgesWhenARunAgainIsStopped()
    {
        // The edges a run again adds are the ones the graph has already; taking them back would leave an
        // analysed graph with none.
        var graph = GraphOfUsers();
        await GraphBuilder.AnalyzeDependenciesAsync(graph, cancellationToken: TestContext.Current.CancellationToken);
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GraphBuilder.AnalyzeDependenciesAsync(graph,
            progressLog: message =>
            {
                if (message.StartsWith("Phase 1+2: 500/", StringComparison.Ordinal))
                    cancel.Cancel();
            },
            cancellationToken: cancel.Token));

        Assert.True(graph.DependenciesAnalyzed);
        Assert.Equal(Users, EdgeCount(graph));
    }

    [Fact]
    public async Task ARunStoppedBeforeTheResourcesMakesNoResourceNodes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mlqt-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var graph = new DirectedGraph();
            graph.AddNode(new ModelNode("Lib.M", "M",
                "model M\n  parameter String f = Modelica.Utilities.Files.loadResource(\"modelica://Lib/data.txt\");\nend M;"));
            using var cancel = new CancellationTokenSource();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GraphBuilder.AnalyzeDependenciesAsync(graph,
                [new LibraryInfo("Lib", root)],
                progressLog: message =>
                {
                    if (message.StartsWith("Phase 3:", StringComparison.Ordinal))
                        cancel.Cancel();
                },
                cancellationToken: cancel.Token));

            Assert.False(graph.DependenciesAnalyzed);
            Assert.Empty(graph.ResourceEdges);
            Assert.Empty(graph.ResourceFileNodes);

            // The control: run to its end, the same graph does get its resource, so the absence above is
            // the stop and not a reference the analysis does not see.
            await GraphBuilder.AnalyzeDependenciesAsync(graph, [new LibraryInfo("Lib", root)],
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotEmpty(graph.ResourceEdges);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
