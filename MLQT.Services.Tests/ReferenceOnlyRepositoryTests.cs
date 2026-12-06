using ModelicaGraph;
using ModelicaGraph.DataTypes;
using MLQT.Services;
using MLQT.Services.Checking;
using MLQT.Services.DataTypes;
using MLQT.Services.Helpers;
using ModelicaParser.DataTypes;
using ModelicaParser.StyleRules;
using Xunit;

namespace MLQT.Services.Tests;

/// <summary>
/// A repository the user has no say over: a tool's library folder, or someone else's repository that
/// theirs depends on. It is loaded so references into it resolve, and left alone otherwise — findings
/// against code nobody here can change are noise, and settings written beside a vendor's library are
/// settings nobody will read.
/// </summary>
public class ReferenceOnlyRepositoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "mlqt-reference-only", Guid.NewGuid().ToString("N"));

    public ReferenceOnlyRepositoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string WriteLibrary(string name, string package = "P")
    {
        var lib = Path.Combine(_dir, name, package);
        Directory.CreateDirectory(lib);
        File.WriteAllText(Path.Combine(lib, "package.mo"),
            $"within;\npackage {package}\n  model A\n    Real x;\n  equation\n    x = 1;\n  end A;\nend {package};\n");
        File.WriteAllText(Path.Combine(lib, "package.order"), "A\n");
        return Path.Combine(_dir, name);
    }

    private sealed record Harness(
        LibraryDataService Libraries, RepositoryService Repositories,
        StyleCheckingService Checking, CodeReviewService Review, FileMonitoringService Monitoring);

    private static Harness Build()
    {
        var libraries = new LibraryDataService();
        var settings = new InMemorySettingsService();
        var monitoring = new FileMonitoringService();
        var repositories = new RepositoryService(libraries, settings, monitoring);
        var review = new CodeReviewService();
        var checking = new StyleCheckingService(
            libraries,
            repositories,
            new CustomDictionaryService(),
            new DictionaryManagerService(),
            review);
        return new Harness(libraries, repositories, checking, review, monitoring);
    }

    [Fact]
    public async Task AReferenceRepository_IsNotStyleChecked()
    {
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        var found = new List<LogMessage>();
        h.Checking.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        h.Checking.StartBackgroundCheckingForRepositories([added.Repository]);
        await h.Checking.WaitForCompletionAsync();

        lock (found)
            Assert.Empty(found);
    }

    [Fact]
    public async Task AReferenceRepository_IsNotMeasuredForCoverage()
    {
        // Its coverage is a vendor's achievement or debt, and measuring tens of thousands of their
        // classes is the largest thing the sweep could be asked to do for nobody's benefit.
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings();

        h.Checking.StartBackgroundCheckingForRepositories([added.Repository]);
        await h.Checking.WaitForCompletionAsync();

        Assert.All(h.Libraries.GetAllModels(), m => Assert.Null(m.Definition.Coverage));
    }

    [Fact]
    public async Task ARepositoryTheTeamMaintains_IsStillCheckedAndMeasured()
    {
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        var found = new List<LogMessage>();
        h.Checking.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        h.Checking.StartBackgroundCheckingForRepositories([added.Repository]);
        await h.Checking.WaitForCompletionAsync();

        // No sleep: completion means the final flush has happened, so the findings are already here.
        lock (found)
            Assert.NotEmpty(found);
        Assert.All(h.Libraries.GetAllModels(), m => Assert.NotNull(m.Definition.Coverage));
    }

    // ---- every entry point, not just the one that had the guard (B66) --------------------------

    [Fact]
    public async Task AReferenceRepository_IsNotCheckedByTheSingleRepositoryEntryPoint()
    {
        // The path the Add Repository dialog takes, and the one "Apply" in repository settings takes.
        // Neither had a reference-only guard at all: a repository the user ticked Reference only in
        // that very dialog was style-checked the moment it finished loading, and stayed quiet only
        // while the vendor's own .mlqt/settings.json enabled nothing.
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        var found = new List<LogMessage>();
        h.Checking.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        h.Checking.StartBackgroundChecking(added.Repository);
        await h.Checking.WaitForCompletionAsync();

        lock (found)
            Assert.Empty(found);
    }

    [Fact]
    public async Task AReferenceRepository_IsNotCheckedByTheAsyncSingleRepositoryEntryPoint()
    {
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        var found = new List<LogMessage>();
        h.Checking.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        await h.Checking.StartBackgroundCheckingAsync(added.Repository);
        await h.Checking.WaitForCompletionAsync();

        lock (found)
            Assert.Empty(found);
    }

    [Fact]
    public async Task AReferenceRepository_IsNotCheckedByTheIncrementalReCheck()
    {
        // The re-check after a reload. Its classes reach it whenever a change made through another
        // repository reloads them — a vendor library checked out inside the team's own tree is
        // watched, pulled and refreshed as part of the team's repository (B330) — and this entry
        // point grouped them by repository and ran each repository's per-class rules without asking
        // whether it was one anybody here maintains (B404).
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        var found = new List<LogMessage>();
        h.Checking.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        await h.Checking.CheckModelsAsync(
            h.Libraries.GetAllModels().Select(m => m.Id).ToList(), h.Libraries.CombinedGraph);
        await h.Checking.WaitForCompletionAsync();

        lock (found)
            Assert.Empty(found);
    }

    [Fact]
    public async Task ARepositoryTheTeamMaintains_IsCheckedByTheIncrementalReCheck()
    {
        // The other half: the guard must not be the reason nothing was reported.
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        var found = new List<LogMessage>();
        h.Checking.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        await h.Checking.CheckModelsAsync(
            h.Libraries.GetAllModels().Select(m => m.Id).ToList(), h.Libraries.CombinedGraph);
        await h.Checking.WaitForCompletionAsync();

        lock (found)
            Assert.Contains(found, m => m.RuleId == RuleIds.ClassDescription);
    }

    [Fact]
    public async Task AReferenceRepository_HasNoWholeGraphAnalysesRunOnItEither()
    {
        // The graph analyses had no guard on any path — including inside the one entry point that
        // carefully skipped reference-only repositories for the per-class workers, which handed the
        // unfiltered list straight to the graph pass. "It is not style-checked" held for the rules
        // that run per class and not for the six that run over the graph.
        //
        // PackageOrder is the one to use: it needs no dependency analysis, and the fixture's
        // package.order lists only A while the package also holds nothing else — so a run that
        // happens produces findings and a run that does not produces none.
        var h = Build();
        var path = WriteLibrary("Vendor");
        File.WriteAllText(Path.Combine(path, "P", "package.order"), "A\nGone\n");

        var added = await h.Repositories.AddRepositoryAsync(path, startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings();
        added.Repository.StyleSettings.RuleSeverities[RuleIds.PackageOrder] = RuleSeverity.Warning;

        var found = new List<LogMessage>();
        h.Checking.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        await h.Checking.RunGraphAnalysesForRepositoriesAsync([added.Repository]);
        await h.Checking.WaitForCompletionAsync();

        lock (found)
            Assert.Empty(found);
    }

    [Fact]
    public async Task ARepositoryTheTeamMaintains_DoesGetTheWholeGraphAnalyses()
    {
        // The other half: the guard must not be the reason nothing ran.
        var h = Build();
        var path = WriteLibrary("Ours");
        File.WriteAllText(Path.Combine(path, "P", "package.order"), "A\nGone\n");

        var added = await h.Repositories.AddRepositoryAsync(path, startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(added.Repository!.Id);
        added.Repository.StyleSettings = new StyleCheckingSettings();
        added.Repository.StyleSettings.RuleSeverities[RuleIds.PackageOrder] = RuleSeverity.Warning;

        var found = new List<LogMessage>();
        h.Checking.OnFindingsFound += v => { lock (found) found.AddRange(v); };

        await h.Checking.RunGraphAnalysesForRepositoriesAsync([added.Repository]);
        await h.Checking.WaitForCompletionAsync();

        lock (found)
            Assert.Contains(found, m => m.RuleId == RuleIds.PackageOrder);
    }

    // ---- the write side: never formatted, never watched (B84) ---------------------------------

    [Fact]
    public async Task AReferenceRepository_IsNotWatchedForChanges()
    {
        // Watching it feeds its changes into a pipeline that reloads, re-analyses and reformats, so a
        // vendor's checkout being updated outside MLQT ended in MLQT writing to it. The
        // encrypted-library design note lists this guard; it was never built.
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: true, isReferenceOnly: true);

        Assert.False(h.Monitoring.IsMonitoringRepository(added.Repository!.Id));
    }

    [Fact]
    public async Task ARepositoryTheTeamMaintains_IsWatched()
    {
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: true, isReferenceOnly: false);

        Assert.True(h.Monitoring.IsMonitoringRepository(added.Repository!.Id));
    }

    [Fact]
    public async Task StartMonitoringAllRepositories_LeavesTheReferenceOnesAlone()
    {
        var h = Build();
        var vendor = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: false, isReferenceOnly: true);
        var ours = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);

        h.Repositories.StartMonitoringAllRepositories();

        Assert.False(h.Monitoring.IsMonitoringRepository(vendor.Repository!.Id));
        Assert.True(h.Monitoring.IsMonitoringRepository(ours.Repository!.Id));
    }

    /// <summary>
    /// B354: ticking or unticking "Reference only" mid-session used to set the flag and nothing else,
    /// so a repository marked reference only went on being watched, and one unmarked was never
    /// watched again until the project was reloaded.
    /// </summary>
    [Fact]
    public async Task SetReferenceOnly_StartsAndStopsTheWatch_AndSaysTheRepositoriesChanged()
    {
        var h = Build();
        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: true, isReferenceOnly: false);
        var id = added.Repository!.Id;
        Assert.True(h.Monitoring.IsMonitoringRepository(id));

        var changed = 0;
        h.Repositories.OnRepositoriesChanged += () => changed++;

        h.Repositories.SetReferenceOnly(id, true);
        Assert.True(added.Repository.IsReferenceOnly);
        Assert.False(h.Monitoring.IsMonitoringRepository(id));
        Assert.Equal(1, changed);

        h.Repositories.SetReferenceOnly(id, false);
        Assert.False(added.Repository.IsReferenceOnly);
        Assert.True(h.Monitoring.IsMonitoringRepository(id));
        Assert.Equal(2, changed);

        // Setting what is already set announces nothing.
        h.Repositories.SetReferenceOnly(id, false);
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task NothingIsWrittenIntoAReferenceRepository()
    {
        var h = Build();
        var path = WriteLibrary("Vendor");
        var added = await h.Repositories.AddRepositoryAsync(
            path, startMonitoring: false, isReferenceOnly: true);
        added.Repository!.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        await h.Repositories.SaveRepositorySettingsAsync();

        Assert.False(Directory.Exists(Path.Combine(path, ".mlqt")));
    }

    [Fact]
    public async Task ARepositoryTheTeamMaintains_KeepsItsSettingsBesideTheCode()
    {
        var h = Build();
        var path = WriteLibrary("Ours");
        var added = await h.Repositories.AddRepositoryAsync(
            path, startMonitoring: false, isReferenceOnly: false);
        added.Repository!.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        await h.Repositories.SaveRepositorySettingsAsync();

        Assert.True(File.Exists(Path.Combine(path, ".mlqt", "settings.json")));
    }

    [Fact]
    public async Task ItsClassesAreNamedAsOutOfScope()
    {
        var h = Build();
        var vendor = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(vendor.Repository!.Id);

        var excluded = ReferenceOnlyScope.ModelIds(h.Libraries, h.Repositories);

        Assert.NotEmpty(excluded);
        Assert.Contains("P.A", excluded);
    }

    // ---- the other way of saying it: a library with no repository at all (B80) -----------------

    [Fact]
    public async Task AReadableLibraryLoadedForReference_IsOutOfScopeToo()
    {
        // Settings > Reference Libraries loads libraries with no repository, and it holds readable
        // ones by design — a tool's library folder ships MSL as source. Such a library was neither an
        // external stub nor in a reference-only repository, so nothing recognised it and the Metrics
        // tab counted a vendor's library in its Size census.
        var h = Build();
        var library = await h.Libraries.AddLibraryFromPathAsync(Path.Combine(WriteLibrary("Vendor"), "P"));
        library.IsReferenceOnly = true;

        var excluded = ReferenceOnlyScope.ModelIds(h.Libraries, h.Repositories);

        Assert.Contains("P.A", excluded);
        Assert.True(ReferenceOnlyScope.IsReference(library, h.Repositories));
    }

    [Fact]
    public async Task TheSameLibraryLoadedNormally_IsNot()
    {
        // The guard: the flag is what makes the difference, not "has no repository". A library the
        // user opened directly is their own code.
        var h = Build();
        var library = await h.Libraries.AddLibraryFromPathAsync(Path.Combine(WriteLibrary("Mine"), "P"));

        Assert.Empty(ReferenceOnlyScope.ModelIds(h.Libraries, h.Repositories));
        Assert.False(ReferenceOnlyScope.IsReference(library, h.Repositories));
    }

    [Fact]
    public async Task AClassTheUserAlsoHasFromSource_SurvivesAReferenceLibraryClaimingIt()
    {
        // Same rule as for a reference-only repository: a vendor's copy of a class the user also has
        // must not take the user's own copy out of scope.
        var h = Build();
        var reference = await h.Libraries.AddLibraryFromPathAsync(Path.Combine(WriteLibrary("Vendor"), "P"));
        reference.IsReferenceOnly = true;
        var ours = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(ours.Repository!.Id);

        Assert.DoesNotContain("P.A", ReferenceOnlyScope.ModelIds(h.Libraries, h.Repositories));
    }

    [Fact]
    public async Task AReferenceLibraryIsNotMeasuredForCoverageEither()
    {
        // Distinct package names, so the two libraries really do contribute different classes and the
        // assertion has something to be about.
        var h = Build();
        var library = await h.Libraries.AddLibraryFromPathAsync(
            Path.Combine(WriteLibrary("Vendor", "Vend"), "Vend"));
        library.IsReferenceOnly = true;
        var ours = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(ours.Repository!.Id);
        ours.Repository!.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        h.Checking.StartBackgroundCheckingForRepositories([ours.Repository]);
        await h.Checking.WaitForCompletionAsync();

        // The vendor's classes are measured for nothing; the user's own are measured.
        Assert.Null(h.Libraries.GetModelById("Vend.A")!.Definition.Coverage);
        Assert.NotNull(h.Libraries.GetModelById("P.A")!.Definition.Coverage);
    }

    [Fact]
    public async Task AClassTheUserAlsoHasAsSource_IsNotOutOfScope()
    {
        // A tool ships the encrypted build of a library the user has checked out as source, so both
        // claim the same class ids. The graph keeps the readable source; excluding the id because the
        // vendor copy also has it left the user's own class unchecked, unmeasured, and absent from the
        // Coverage scope list — with the vendor copy, which nobody can see, as the only explanation.
        var h = Build();
        var vendor = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(vendor.Repository!.Id);
        var ours = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(ours.Repository!.Id);

        var excluded = ReferenceOnlyScope.ModelIds(h.Libraries, h.Repositories);

        Assert.DoesNotContain("P.A", excluded);
        Assert.DoesNotContain("P", excluded);
    }

    // ---- the External Resources tab, and a check given no target -------------------------------

    /// <summary>
    /// A reference to a file nobody has, from <paramref name="modelId"/>: a missing-file warning
    /// wherever the class's references are read.
    /// </summary>
    private string ReferToAMissingFile(LibraryDataService libraries, string modelId)
    {
        var graph = libraries.CombinedGraph;
        var missing = Path.Combine(_dir, "nowhere", modelId + ".mat");
        var node = graph.GetOrCreateResourceFileNode(missing);
        graph.AddModelReferencesResource(modelId, node.Id, new ResourceEdge
        {
            RawPath = $"modelica://{modelId}/{modelId}.mat",
            ReferenceType = ResourceReferenceType.LoadResource,
        });
        return missing;
    }

    [Fact]
    public async Task TheResourcesTab_LeavesOutAReferenceLibrarysReferences_AndKeepsTheUsers()
    {
        // The tab read every resource edge in the graph, and dependency analysis makes one for every
        // class loaded, so a reference library's missing files were counted among the user's warnings
        // while MLQT.Resource.Missing reported none of them.
        var h = Build();
        var reference = await h.Libraries.AddLibraryFromPathAsync(
            Path.Combine(WriteLibrary("Vendor", "Vend"), "Vend"));
        reference.IsReferenceOnly = true;
        var ours = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(ours.Repository!.Id);
        ReferToAMissingFile(h.Libraries, "Vend.A");
        ReferToAMissingFile(h.Libraries, "P.A");

        using var resources = new ExternalResourceService(h.Libraries, h.Repositories);
        await resources.AnalyzeResourcesAsync(h.Libraries.CombinedGraph);

        Assert.Equal(["P.A"], resources.GetAllResources().Select(r => r.ModelId));
        Assert.Equal(["P.A"], resources.GetWarnings().Select(w => w.ModelId).Distinct());

        // The incremental path, which a file refresh takes, the same.
        await resources.AnalyzeResourcesForModelsAsync(["Vend.A", "P.A"], h.Libraries.CombinedGraph);

        Assert.Equal(["P.A"], resources.GetAllResources().Select(r => r.ModelId));
        Assert.Equal(["P.A"], resources.GetWarnings().Select(w => w.ModelId).Distinct());
    }

    [Fact]
    public async Task TheResourcesTab_LeavesOutAReferenceOnlyRepositorysReferences()
    {
        var h = Build();
        var vendor = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor", "Vend"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(vendor.Repository!.Id);
        ReferToAMissingFile(h.Libraries, "Vend.A");

        using var resources = new ExternalResourceService(h.Libraries, h.Repositories);
        await resources.AnalyzeResourcesAsync(h.Libraries.CombinedGraph);

        Assert.Empty(resources.GetAllResources());
        Assert.Empty(resources.GetWarnings());
    }

    [Fact]
    public async Task TheResourcesTab_LeavesOutAnExternalStubsReferences_WithOrWithoutTheServices()
    {
        // A stub is known from the graph alone, so even the service made without the library and
        // repository services leaves it out; the control is the same class not marked.
        var h = Build();
        await h.Libraries.AddLibraryFromPathAsync(Path.Combine(WriteLibrary("Ours"), "P"));
        ReferToAMissingFile(h.Libraries, "P.A");

        using var before = new ExternalResourceService();
        await before.AnalyzeResourcesAsync(h.Libraries.CombinedGraph);
        Assert.Single(before.GetWarnings());

        h.Libraries.GetModelById("P.A")!.IsExternalStub = true;

        using var bare = new ExternalResourceService();
        await bare.AnalyzeResourcesAsync(h.Libraries.CombinedGraph);
        using var full = new ExternalResourceService(h.Libraries, h.Repositories);
        await full.AnalyzeResourcesAsync(h.Libraries.CombinedGraph);

        Assert.Empty(bare.GetWarnings());
        Assert.Empty(full.GetAllResources());
        Assert.Empty(full.GetWarnings());
    }

    [Fact]
    public async Task UsersLibraries_LeaveOutReferenceAndReadOnlyLibraries()
    {
        var h = Build();
        var flagged = await h.Libraries.AddLibraryFromPathAsync(
            Path.Combine(WriteLibrary("Flagged", "Flag"), "Flag"));
        flagged.IsReferenceOnly = true;
        var vendor = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor", "Vend"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(vendor.Repository!.Id);
        var supplied = await h.Libraries.AddLibraryFromPathAsync(
            Path.Combine(WriteLibrary("Supplied", "Sup"), "Sup"));
        supplied.ReadOnlySource = ModelicaGraph.ReadOnlySourceKind.Supplied;
        var ours = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(ours.Repository!.Id);

        Assert.Equal(["P"], ReferenceOnlyScope.UsersLibraries(h.Libraries, h.Repositories).Select(l => l.Name));

        // With no repository service only the libraries' own flags answer: the reference-only
        // repository's library then counts as the user's.
        Assert.Equal(["Vend", "P"], ReferenceOnlyScope.UsersLibraries(h.Libraries, null).Select(l => l.Name));
    }

    [Fact]
    public async Task IsUsersClass_IsFalseForAReferenceOrReadOnlyLibrarysClass_AndForAStub()
    {
        var h = Build();
        var flagged = await h.Libraries.AddLibraryFromPathAsync(
            Path.Combine(WriteLibrary("Flagged", "Flag"), "Flag"));
        flagged.IsReferenceOnly = true;
        var vendor = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Vendor", "Vend"), startMonitoring: false, isReferenceOnly: true);
        await h.Repositories.LoadLibrariesAsync(vendor.Repository!.Id);
        var supplied = await h.Libraries.AddLibraryFromPathAsync(
            Path.Combine(WriteLibrary("Supplied", "Sup"), "Sup"));
        supplied.ReadOnlySource = ModelicaGraph.ReadOnlySourceKind.Supplied;
        var ours = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(ours.Repository!.Id);

        var isUsers = ReferenceOnlyScope.IsUsersClass(h.Libraries, h.Repositories);

        Assert.False(isUsers("Flag.A"));
        Assert.False(isUsers("Vend.A"));
        Assert.False(isUsers("Sup.A"));
        Assert.True(isUsers("P.A"));
        Assert.True(isUsers("No.Such.Class"));   // claimed by no library: nothing says it is not the user's

        h.Libraries.GetModelById("P.A")!.IsExternalStub = true;
        Assert.False(ReferenceOnlyScope.IsUsersClass(h.Libraries, h.Repositories)("P.A"));

        Assert.False(ReferenceOnlyScope.IsUsersLibrary(flagged, h.Repositories));
        Assert.False(ReferenceOnlyScope.IsUsersLibrary(supplied, null));
        Assert.True(ReferenceOnlyScope.IsUsersLibrary(h.Libraries.GetOwningLibrary("P")!, h.Repositories));
    }

    [Fact]
    public async Task ARecheckByIdReachingOnlyAReferenceLibrary_StartsNoCheckAtAll()
    {
        // A reload reaches a reference library's classes by id. With no repository they were queued
        // on a worker with no rules on: nothing was reported, but every class was parsed and walked
        // for nothing, which is checking it in all but the result. Now no run starts.
        var h = Build();
        var reference = await h.Libraries.AddLibraryFromPathAsync(
            Path.Combine(WriteLibrary("Vendor", "Vend"), "Vend"));
        reference.IsReferenceOnly = true;

        var started = 0;
        h.Checking.OnProgressChanged += _ => Interlocked.Increment(ref started);

        await h.Checking.CheckModelsAsync(reference.ModelIds.ToList(), h.Libraries.CombinedGraph);
        await h.Checking.WaitForCompletionAsync();

        Assert.Equal(0, Volatile.Read(ref started));
        Assert.False(h.Checking.IsRunning);
    }

    [Fact]
    public async Task ARecheckByIdOfTheUsersOwnClass_StillStartsOne()
    {
        // The control: the assertion above must not pass because a re-check by id never starts.
        var h = Build();
        var ours = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(ours.Repository!.Id);
        ours.Repository!.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        var started = 0;
        h.Checking.OnProgressChanged += _ => Interlocked.Increment(ref started);

        await h.Checking.CheckModelsAsync(["P.A"], h.Libraries.CombinedGraph);
        await h.Checking.WaitForCompletionAsync();

        Assert.True(Volatile.Read(ref started) > 0);
    }

    [Fact]
    public async Task AStyleCheck_ListsTheUsersParseErrors_ButNotAReferenceLibrarys()
    {
        // The check re-reads every class's parse errors when it finishes (B390), and listed a
        // reference library's beside the user's; the CLI never did.
        var h = Build();
        var vendor = Path.Combine(WriteLibrary("Vendor", "Vend"), "Vend", "package.mo");
        File.WriteAllText(vendor, File.ReadAllText(vendor).Replace("x = 1;", "x = ;"));
        var reference = await h.Libraries.AddLibraryFromPathAsync(Path.GetDirectoryName(vendor)!);
        reference.IsReferenceOnly = true;

        var ourDir = WriteLibrary("Ours");
        var mine = Path.Combine(ourDir, "P", "package.mo");
        File.WriteAllText(mine, File.ReadAllText(mine).Replace("x = 1;", "x = ;"));
        var ours = await h.Repositories.AddRepositoryAsync(ourDir, startMonitoring: false, isReferenceOnly: false);
        await h.Repositories.LoadLibrariesAsync(ours.Repository!.Id);
        ours.Repository!.StyleSettings = new StyleCheckingSettings { ClassHasDescription = true };

        Assert.Contains(h.Libraries.GetAllModels(),   // the vendor's must fail to parse for this to mean anything
            m => m.Id.StartsWith("Vend", StringComparison.Ordinal) && m.Definition.ParserErrors.Count > 0);

        await h.Checking.CheckModelsAsync(["P.A"], h.Libraries.CombinedGraph);
        await h.Checking.WaitForCompletionAsync();

        var parsed =h.Review.LogMessages.Where(m => m.Source == LogMessage.ParserSource).ToList();
        Assert.Contains(parsed, m => m.ModelName.StartsWith("P", StringComparison.Ordinal));
        Assert.DoesNotContain(parsed, m => m.ModelName.StartsWith("Vend", StringComparison.Ordinal));
    }

    // ---- a writable repository whose .mlqt settings file cannot be written (B223) ---------------

    [Fact]
    public async Task WhenTheSettingsFileCannotBeWritten_TheRepositoryIsMarkedAndTheUserIsTold()
    {
        // Distinct from reference-only: the repository is the user's own and MLQT keeps monitoring
        // and checking it, but the per-repository settings cannot be kept beside the code, so it
        // silently falls back to the global ones. Silently is the problem, which is why there is a
        // warning - and nothing tested either half. The mutation audit could set the flag to false
        // and delete the warning's condition without a failure (B223).
        var h = Build();
        var path = WriteLibrary("Ours");

        // A file where the directory has to go: Directory.CreateDirectory then throws IOException,
        // which is what the write guard catches. Simulating a permission failure by permission needs
        // an ACL edit that does not mean the same thing on both platforms.
        File.WriteAllText(Path.Combine(path, ".mlqt"), "not a directory");

        var added = await h.Repositories.AddRepositoryAsync(
            path, startMonitoring: false, isReferenceOnly: false);

        Assert.True(added.Repository!.IsSettingsReadOnly);
        Assert.False(added.Repository.IsReferenceOnly);   // still the user's own repository
        Assert.Contains(added.Warnings, w => w.Contains("Ours") && w.Contains("current session"));
    }

    [Fact]
    public async Task AnOrdinaryRepositoryIsNotMarkedReadOnly_AndWarnsAboutNothing()
    {
        // The positive control: the assertions above must not pass because every repository is
        // marked, or because the warning list is never read.
        var h = Build();

        var added = await h.Repositories.AddRepositoryAsync(
            WriteLibrary("Ours"), startMonitoring: false, isReferenceOnly: false);

        Assert.False(added.Repository!.IsSettingsReadOnly);
        Assert.Empty(added.Warnings);
        Assert.True(File.Exists(Path.Combine(added.Repository.LocalPath, ".mlqt", "settings.json")));
    }

    /// <summary>
    /// B381: since B310 a save does not write a settings file whose settings are unchanged, so the
    /// failed write that used to mark an unwritable repository never happens on adding one that
    /// already has its file. Writability is now asked on load, by opening the file for writing.
    /// </summary>
    [Fact]
    public async Task AnExistingSettingsFileThatCannotBeWritten_IsFlaggedOnLoad()
    {
        var h = Build();
        var path = WriteLibrary("Ours");
        var settingsPath = Path.Combine(path, ".mlqt", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, "{ \"CommitRequiresIssueNumber\": true }\n");
        File.SetAttributes(settingsPath, FileAttributes.ReadOnly);
        try
        {
            // Run as root on Linux, a read-only mode bit stops nobody, and there is nothing to find.
            try
            {
                using (new FileStream(settingsPath, FileMode.Open, FileAccess.Write)) { }
                Assert.Skip("The file is writable despite being read-only (running as root?).");
            }
            catch (UnauthorizedAccessException) { }

            var added = await h.Repositories.AddRepositoryAsync(
                path, startMonitoring: false, isReferenceOnly: false);

            Assert.True(added.Repository!.IsSettingsReadOnly);
            // B424: the file can be read, so its settings are the ones used and only changes are
            // lost - the warning must not say another set of settings is used in their place.
            Assert.True(added.Repository.StyleSettings!.CommitRequiresIssueNumber);
            var warning = Assert.Single(added.Warnings, w => w.Contains("Ours"));
            Assert.Contains("Changes will only apply to the current session", warning);
            Assert.DoesNotContain("global settings", warning, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.SetAttributes(settingsPath, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task AnExistingWritableSettingsFile_IsNotFlagged_AndTheProbeWritesNothing()
    {
        // The control for the test above, and the promise that asking is not itself a write: the
        // file is committed, so a probe that touched it would be B310 over again.
        var h = Build();
        var path = WriteLibrary("Ours");
        var settingsPath = Path.Combine(path, ".mlqt", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, "{}\n");
        var written = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(settingsPath, written);

        var added = await h.Repositories.AddRepositoryAsync(
            path, startMonitoring: false, isReferenceOnly: false);

        Assert.False(added.Repository!.IsSettingsReadOnly);
        Assert.Empty(added.Warnings);
        Assert.Equal("{}\n", File.ReadAllText(settingsPath));
        Assert.Equal(written, File.GetLastWriteTimeUtc(settingsPath));
    }

    [Fact]
    public void AFolderThatCannotBeWrittenTo_IsOfferedAsReferenceOnly()
    {
        // The answer comes from trying, because permissions are decided by more than the path.
        Assert.True(DirectoryWritability.CanWriteInto(_dir));
        Assert.False(DirectoryWritability.CanWriteInto(Path.Combine(_dir, "no-such-directory")));
    }
}
