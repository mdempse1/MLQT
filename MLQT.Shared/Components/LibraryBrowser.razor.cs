using System.IO;
using MLQT.Shared.Helpers;
using ModelicaParser.Comparison;
using RevisionControl;

namespace MLQT.Shared.Components;

public partial class LibraryBrowser : IDisposable
{
    [Inject] private ILibraryDataService LibraryDataService { get; set; } = null!;
    [Inject] private IRepositoryService RepositoryService { get; set; } = null!;
    [Inject] private IFileMonitoringService FileMonitoringService { get; set; } = null!;
    [Inject] private IModelChangeClassifier ModelChangeClassifier { get; set; } = null!;
    [Inject] private AppState NavState { get; set; } = null!;
    [Inject] private IDialogService DialogService { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;

    [Parameter]
    public bool LibraryOnly { get; set; } = false;

    [Parameter]
    public Repository? Repository { get; set; }

    private List<TreeItemData<ModelNode>> TreeItems { get; set; } = new();
    private HashSet<ModelNode> _selectedNodes = new();
    private string _currentModelName = "";
    private bool _isExpanded = true;
    private bool _isLoading;
    private bool _hasUncommittedChanges;
    private bool _showGitMenuDialog = false;
    private bool _isPushing = false;
    private readonly DialogOptions _dialogOptions = new() { FullWidth = true };

    /// <summary>
    /// Tracks previous parameter values to avoid expensive RefreshTreeItems
    /// on every parent re-render (e.g. when MainLayout.StateHasChanged fires on model change).
    /// </summary>
    private bool _lastLibraryOnly;
    private string? _lastRepositoryId;
    private bool _isInitialized;

    /// <summary>
    /// Tracks which nodes are currently expanded by their model ID.
    /// Used to preserve expansion state when the tree is refreshed.
    /// </summary>
    private HashSet<string> _expandedNodeIds = new();

    /// <summary>
    /// When true, event-driven tree refreshes (from OnTreeDataChanged) are suppressed.
    /// Set during batch VCS operations (revert, branch switch) to prevent multiple
    /// rapid tree rebuilds that cause MudTreeView to flicker and lose expansion state.
    /// </summary>
    private bool _suppressTreeRefresh;

    /// <summary>
    /// Debounce timestamp for OnRepositoryFileActivity — prevents hammering SVN/Git status
    /// on every file change event when many files change rapidly.
    /// </summary>
    private long _lastFileActivityTicks;
    private static readonly long FileActivityDebounceMs = 2000;

    /// <summary>
    /// Maps model IDs to their VCS file status for directly modified models.
    /// </summary>
    private Dictionary<string, VcsFileStatus> _modelVcsStatus = new();

    /// <summary>
    /// What kind of change each model in a changed file carries (B191), by model ID. A model that is
    /// absent was never classified — a repository outside version control, or one whose committed
    /// version could not be read — which is a different thing from
    /// <see cref="ClassChangeKind.Unchanged"/>, and the marker says so.
    /// </summary>
    private IReadOnlyDictionary<string, ClassChangeKind> _modelChangeKinds =
        new Dictionary<string, ClassChangeKind>();

    /// <summary>
    /// The strongest change kind anywhere below each model ID, so a package can say what is waiting
    /// under it without being expanded. <see cref="ClassChangeKind.Unknown"/> is the entry for a
    /// descendant that changed in a way nothing could classify.
    /// </summary>
    private Dictionary<string, ClassChangeKind> _descendantChangeKinds = new();

    /// <summary>
    /// Set of model IDs whose descendants have recorded parser errors. Used to bubble the
    /// error indicator up parent packages so the user can navigate down to find the problem
    /// model without having to expand every branch.
    /// </summary>
    // Shared with every other tree — the set is a property of the project, not of this repository,
    // and the service works it out once (B258).
    private IReadOnlySet<string> _modelsWithDescendantParserErrors = new HashSet<string>();

    //Menu icons - https://www.svgrepo.com/vectors/git
    const string _rebaseIcon = @"<svg width=""24"" height=""24"" viewBox=""0 -960 960 960"" fill=""currentColor"">
            <path d=""m430-30-56-57 73-73H313q-13 35-43.5 57.5T200-80q-50 0-85-35t-35-85q0-39 22.5-69.5T160-313v-334q-35-13-57.5-43.5T80-760q0-50 35-85t85-35q39 0 69.5 22.5T313-800h134l-73-73 56-57 170 170-170 170-56-57 73-73H313q-9 26-28 45t-45 28v334q26 9 45 28t28 45h134l-73-73 56-57 170 170L430-30Zm245-85q-35-35-35-85 0-40 22.5-70.5T720-313v-334q-35-12-57.5-42.5T640-760q0-50 35-85t85-35q50 0 85 35t35 85q0 40-22.5 70.5T800-647v334q35 13 57.5 43.5T880-200q0 50-35 85t-85 35q-50 0-85-35Zm-475-45q17 0 28.5-11.5T240-200q0-17-11.5-28.5T200-240q-17 0-28.5 11.5T160-200q0 17 11.5 28.5T200-160Zm560 0q17 0 28.5-11.5T800-200q0-17-11.5-28.5T760-240q-17 0-28.5 11.5T720-200q0 17 11.5 28.5T760-160ZM200-720q17 0 28.5-11.5T240-760q0-17-11.5-28.5T200-800q-17 0-28.5 11.5T160-760q0 17 11.5 28.5T200-720Zm560 0q17 0 28.5-11.5T800-760q0-17-11.5-28.5T760-800q-17 0-28.5 11.5T720-760q0 17 11.5 28.5T760-720ZM200-200Zm560 0ZM200-760Zm560 0Z""/>
        </svg>";
    const string _pushIcon = @"<svg width=""24"" height=""24"" viewBox=""0 -960 960 960"" fill=""currentColor"">
            <path d=""M320-160v-79h80v-481h-80v-80h80q33 0 56.5 23.5T480-720v480q0 33-23.5 56.5T400-160h-80Zm320 0q-33 0-56.5-23.5T560-240v-480q0-33 23.5-56.5T640-800h200q33 0 56.5 23.5T920-720v480q0 33-23.5 56.5T840-160H640Zm0-79h200v-481H640v481Zm-440-81-57-56 63-64H40v-80h166l-63-63 57-57 160 160-160 160Zm440 81v-481 481Z""/>
        </svg>";
    const string _pullRequestIcon = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""currentColor"">
            <path style=""stroke:none;fill-rule:nonzero;fill-opacity:1;"" d=""M 18.46875 16.542969 L 18.46875 4.5 C 18.46875 4.292969 18.300781 4.125 18.09375 4.125 L 14.109375 4.125 L 14.109375 2.511719 C 14.109375 2.371094 13.945312 2.292969 13.835938 2.378906 L 10.84375 4.742188 C 10.804688 4.773438 10.78125 4.820312 10.78125 4.875 C 10.78125 4.925781 10.804688 4.972656 10.84375 5.007812 L 13.832031 7.367188 C 13.941406 7.457031 14.105469 7.378906 14.105469 7.234375 L 14.105469 5.625 L 16.777344 5.625 L 16.777344 16.542969 C 15.742188 16.894531 14.996094 17.878906 14.996094 19.03125 C 14.996094 20.480469 16.175781 21.65625 17.621094 21.65625 C 19.070312 21.65625 20.246094 20.480469 20.246094 19.03125 C 20.25 17.878906 19.503906 16.898438 18.46875 16.542969 Z M 17.625 20.15625 C 17.011719 20.144531 16.523438 19.644531 16.523438 19.03125 C 16.523438 18.417969 17.011719 17.917969 17.625 17.90625 C 18.238281 17.917969 18.726562 18.417969 18.726562 19.03125 C 18.726562 19.644531 18.238281 20.144531 17.625 20.15625 Z M 9 4.96875 C 9 3.519531 7.824219 2.34375 6.375 2.34375 C 4.925781 2.34375 3.75 3.519531 3.75 4.96875 C 3.75 6.121094 4.496094 7.101562 5.53125 7.457031 L 5.53125 16.546875 C 4.496094 16.898438 3.75 17.878906 3.75 19.035156 C 3.75 20.480469 4.925781 21.660156 6.375 21.660156 C 7.824219 21.660156 9 20.480469 9 19.035156 C 9 17.878906 8.253906 16.902344 7.21875 16.546875 L 7.21875 7.457031 C 8.253906 7.101562 9 6.121094 9 4.96875 Z M 5.25 4.96875 C 5.261719 4.355469 5.761719 3.867188 6.375 3.867188 C 6.988281 3.867188 7.488281 4.355469 7.5 4.96875 C 7.488281 5.582031 6.988281 6.070312 6.375 6.070312 C 5.761719 6.070312 5.261719 5.582031 5.25 4.96875 Z M 7.5 19.03125 C 7.488281 19.644531 6.988281 20.132812 6.375 20.132812 C 5.761719 20.132812 5.261719 19.644531 5.25 19.03125 C 5.261719 18.417969 5.761719 17.929688 6.375 17.929688 C 6.988281 17.929688 7.488281 18.417969 7.5 19.03125 Z M 7.5 19.03125""/>
        </svg>";

    protected override void OnInitialized()
    {
        NavState.OnChangeModel += OnModelChanged;
        NavState.OnEnableMultiSelect += OnSelectionModeChanged;
        NavState.OnSelectedModelsChanged += OnExternalSelectedModelsChanged;
        NavState.OnVcsFilesChanged += OnVcsFilesChangedHandler;
        NavState.OnVcsWorkChanged += OnVcsWorkChanged;
        LibraryDataService.OnTreeDataChanged += OnTreeDataChanged;
        RepositoryService.OnRepositoryLoadStateChanged += OnRepositoryLoadStateChanged;
        RepositoryService.OnRepositoriesChanged += OnRepositoriesChanged;
        FileMonitoringService.OnRepositoryFileActivity += OnRepositoryFileActivity;
        base.OnInitialized();
    }

    protected override async Task OnParametersSetAsync()
    {
        // Skip expensive refresh if parameters haven't changed.
        // OnParametersSetAsync fires on every parent re-render (e.g. MainLayout.StateHasChanged
        // on model click) even when LibraryBrowser's parameters are unchanged.
        var repoId = Repository?.Id;
        if (_isInitialized && LibraryOnly == _lastLibraryOnly && repoId == _lastRepositoryId)
            return;

        _isInitialized = true;
        _lastLibraryOnly = LibraryOnly;
        _lastRepositoryId = repoId;
        _lastReferenceOnly = Repository?.IsReferenceOnly ?? false;

        // Blazor renders once this returns, so a render of our own at the end would only draw the
        // same thing twice - and give anything clicking in between a handler about to be replaced.
        await RefreshTreeThenChangesAsync(renderWhenDone: false);
    }

    /// <summary>
    /// Rebuilds the tree and shows it, and only then asks version control what changed and draws
    /// the change markers.
    /// </summary>
    /// <remarks>
    /// <para><b>The tree never waits for the markers.</b> Working out the markers classifies every
    /// changed file against its committed version, and with 17,372 changed files in an SVN checkout
    /// that took eighteen minutes, during which the repository's libraries were loaded and logged
    /// and its tree stayed empty. The markers are read when a row is drawn
    /// (<see cref="MarkerFor"/>), so drawing again once they arrive is all they need.</para>
    /// </remarks>
    /// <param name="renderWhenDone">False where the caller is a lifecycle method, which Blazor renders
    /// after anyway.</param>
    private async Task RefreshTreeThenChangesAsync(bool renderWhenDone = true)
    {
        await RefreshTreeItems();
        StateHasChanged();

        await CheckForUncommittedChangesAsync();
        if (renderWhenDone)
            StateHasChanged();
    }

    /// <summary>
    /// Whether <see cref="Repository"/> was reference only when its status was last asked for.
    /// </summary>
    private bool _lastReferenceOnly;

    /// <summary>
    /// A repository ticked or unticked "Reference only" has had its status withheld or needs it back,
    /// and the flag is changed on the same object, so no parameter says so (B354). Without this,
    /// unticking it left Commit and Revert disabled and no markers until something unrelated
    /// refreshed.
    /// </summary>
    private void OnRepositoriesChanged()
    {
        if (Repository is not { } repository || repository.IsReferenceOnly == _lastReferenceOnly)
            return;

        _lastReferenceOnly = repository.IsReferenceOnly;
        _ = InvokeAsync(async () =>
        {
            await CheckForUncommittedChangesAsync();
            StateHasChanged();
        });
    }

    /// <summary>
    /// Checks if the repository has uncommitted changes, updates the _hasUncommittedChanges field,
    /// and builds the model-to-VCS-status and model-to-change-kind mappings for tree annotations.
    /// </summary>
    /// <remarks>
    /// <para><b>Not for a reference-only repository.</b> Nothing in MLQT writes to one — no
    /// formatting, no checking, no commit and no revert — so there is nothing for a change marker
    /// or the change filter to be about. Worse than useless, in fact: a reference repository is not
    /// file-monitored either, so anything shown here would only ever be refreshed by loading the
    /// project, and a stale marker is worse than none. Skipping it also takes the working-copy
    /// query and the per-file committed-version reads off the startup path for every vendor
    /// checkout in a project.</para>
    /// </remarks>
    private async Task CheckForUncommittedChangesAsync()
    {
        // Numbered, so an answer that comes back after a newer question - or after this browser was
        // given another repository - is dropped rather than written over the current one (B353).
        var generation = ++_statusGeneration;

        if (Repository == null || Repository.VcsType == RepositoryVcsType.Local || Repository.IsReferenceOnly)
        {
            // Replaced rather than cleared: an earlier refresh may still be reading the old ones.
            _hasUncommittedChanges = false;
            _modelVcsStatus = new Dictionary<string, VcsFileStatus>();
            _modelChangeKinds = new Dictionary<string, ClassChangeKind>();
            _descendantChangeKinds = new Dictionary<string, ClassChangeKind>();
            _changeCounts = default;
            _filteredDescendantKinds = new Dictionary<string, ClassChangeKind>();
            _changeFilter = ChangeFilter.None;
            _filteredTreeItems = new List<TreeItemData<ModelNode>>();
            ++_filterGeneration;
            return;
        }

        var repository = Repository;
        var repoId = repository.Id;
        var vcsRootPath = repository.VcsRootPath;
        var graph = LibraryDataService.CombinedGraph;

        // Two answers, shown as each arrives. Which files changed is one status query, cached and
        // shared (B293), and is enough to mark them. What kind of change each class carries reads
        // every changed file's committed version and parses it, which on a large change set takes
        // much longer - and drawing the markers only once both were in left the old ones on screen
        // after a commit, or a revert, until the slow half had finished.
        //
        // **This waits for the first answer only.** The second is left running and applies itself
        // when it arrives. Every VCS operation calls this, and holds the VCS lock while it does -
        // waiting for the classification kept every VCS button in the app disabled for as long as
        // the comparison took, for an answer none of them use.
        //
        // Everything that walks the changes is on a background thread, the rollups and the chip
        // counts included: with tens of thousands of changed classes they are not free, and this
        // thread is the window's.
        var previousKinds = _modelChangeKinds;   // replaced, never changed in place
        var lookup = LibraryDataService.GetModelById;
        var first = await Task.Run(() =>
        {
            var changes = RepositoryService.GetWorkingCopyChanges(repoId);
            var status = new Dictionary<string, VcsFileStatus>();

            if (changes == null || changes.Count == 0)
            {
                // Told even so: a classification still running for the changes there were - before a
                // commit, say - is overtaken by this, and stops, rather than holding the checkout's
                // gate to the end for an answer nobody will apply.
                ModelChangeClassifier.Classify(repository, []);
                return new StatusAnswer(changes, status, EmptyKinds, new Dictionary<string, ClassChangeKind>(), default);
            }

            foreach (var change in changes)
            {
                if (!change.Path.EndsWith(".mo", StringComparison.OrdinalIgnoreCase))
                    continue;

                // change.Path is relative to VcsRootPath; normalize separators
                // so Path.Combine works correctly on Windows with Git's forward slashes.
                var nativePath = change.Path.Replace('/', Path.DirectorySeparatorChar);
                var absolutePath = Path.Combine(vcsRootPath, nativePath);
                var fileId = GraphBuilder.GenerateFileId(absolutePath);
                var modelsInFile = graph.GetModelsInFile(fileId);

                foreach (var model in modelsInFile)
                {
                    status[model.Id] = change.Status;
                }
            }

            // Until the classification comes back, a class keeps the kind it had if it is still
            // changed, and a class no longer changed loses its marker now. Committing takes the chips
            // off at once; an edit that turned a cosmetic change into a simulation one shows the old
            // kind for as long as the comparison takes, which is what it showed before the edit.
            var kinds = KindsStillChanged(previousKinds, status);
            return new StatusAnswer(changes, status, kinds, DescendantKinds(status.Keys, kinds, lookup),
                ChangeCounts.Of(status, kinds));
        });

        // Applied through the dispatcher, for the reason RefreshFilteredTreeAsync gives.
        await InvokeAsync(() =>
        {
            if (generation != _statusGeneration || Repository?.Id != repoId)
                return;

            var hasChanges = first.Changes is { Count: > 0 };
            _hasUncommittedChanges = hasChanges;
            _modelVcsStatus = first.Status;
            _modelChangeKinds = first.Kinds;
            _descendantChangeKinds = first.Descendants;
            _changeCounts = first.Counts;

            // A filter with nothing left to filter is withdrawn along with its control, or committing
            // while "Affects simulation" is selected leaves the tree hidden behind an empty list and
            // no visible way back to it. The same applies above, where a repository just marked
            // reference only takes its changes - and its filter - out of the browser mid-session.
            if (!hasChanges)
                _changeFilter = ChangeFilter.None;

            _ = RefreshFilteredTreeAsync();

            if (!hasChanges)
                return;

            StateHasChanged();

            _ = ApplyClassificationAsync(generation, repository, first.Changes!, first.Status);
        });
    }

    /// <summary>What the working-copy status says, worked out off the dispatcher.</summary>
    private sealed record StatusAnswer(
        IReadOnlyList<VcsWorkingCopyFile>? Changes,
        Dictionary<string, VcsFileStatus> Status,
        IReadOnlyDictionary<string, ClassChangeKind> Kinds,
        Dictionary<string, ClassChangeKind> Descendants,
        ChangeCounts Counts);

    /// <summary>
    /// The second answer: what kind of change each class carries, applied when it arrives unless a
    /// newer question has been asked since. Nobody waits for it.
    /// </summary>
    private async Task ApplyClassificationAsync(
        int generation, Repository repository, IReadOnlyList<VcsWorkingCopyFile> changes,
        IReadOnlyDictionary<string, VcsFileStatus> status)
    {
        try
        {
            var lookup = LibraryDataService.GetModelById;
            var answer = await Task.Run<(IReadOnlyDictionary<string, ClassChangeKind> Kinds,
                Dictionary<string, ClassChangeKind> Descendants, ChangeCounts Counts)?>(() =>
            {
                // Overtaken is no answer, and applied as one it took every kind away. A request is
                // overtaken by a newer one, which for a refresh still current can only be an older
                // refresh whose thread happened to start later - so it asks again, and this time is the
                // newest. Bounded, in case something keeps asking.
                var kinds = ModelChangeClassifier.Classify(repository, changes);
                for (var retry = 0;
                     retry < 3
                     && ReferenceEquals(kinds, IModelChangeClassifier.Overtaken)
                     && Volatile.Read(ref _statusGeneration) == generation;
                     retry++)
                {
                    kinds = ModelChangeClassifier.Classify(repository, changes);
                }

                if (ReferenceEquals(kinds, IModelChangeClassifier.Overtaken))
                    return null;
                return (kinds, DescendantKinds(status.Keys, kinds, lookup), ChangeCounts.Of(status, kinds));
            });

            if (answer is not { } classified)
                return;
            var (kinds, descendants, counts) = classified;

            await InvokeAsync(() =>
            {
                if (generation != _statusGeneration || Repository?.Id != repository.Id)
                    return;

                _modelChangeKinds = kinds;
                _descendantChangeKinds = descendants;
                _changeCounts = counts;
                _ = RefreshFilteredTreeAsync();
                StateHasChanged();
            });
        }
        catch (Exception ex)
        {
            // Nobody awaits this, so nobody else would see it. The plain markers stay up.
            LoggingService.Warn(nameof(LibraryBrowser),
                $"Could not classify the changes in {repository.Name}: {ex.Message}");
        }
    }

    /// <summary>How many changed classes each filter chip stands for.</summary>
    /// <remarks>
    /// Worked out once per answer, off the dispatcher, rather than per render: each chip used to walk
    /// every changed class on every render of the browser.
    /// </remarks>
    internal readonly record struct ChangeCounts(int Changed, int AffectsSimulation, int Cosmetic)
    {
        public static ChangeCounts Of(
            IReadOnlyDictionary<string, VcsFileStatus> status, IReadOnlyDictionary<string, ClassChangeKind> kinds)
        {
            int changed = 0, simulation = 0, cosmetic = 0;
            foreach (var modelId in status.Keys)
            {
                var kind = kinds.TryGetValue(modelId, out var known) ? known : ClassChangeKind.Unknown;
                if (Selects(ChangeFilter.Changed, kind)) changed++;
                if (Selects(ChangeFilter.AffectsSimulation, kind)) simulation++;
                if (Selects(ChangeFilter.Cosmetic, kind)) cosmetic++;
            }
            return new ChangeCounts(changed, simulation, cosmetic);
        }
    }

    private ChangeCounts _changeCounts;

    /// <summary>
    /// The kinds already known for the classes that are still changed, so a status refresh does not
    /// throw away what the last classification said about them while the next one runs.
    /// </summary>
    internal static IReadOnlyDictionary<string, ClassChangeKind> KindsStillChanged(
        IReadOnlyDictionary<string, ClassChangeKind> previous, IReadOnlyDictionary<string, VcsFileStatus> status)
    {
        if (previous.Count == 0 || status.Count == 0)
            return EmptyKinds;

        var kept = new Dictionary<string, ClassChangeKind>(StringComparer.Ordinal);
        foreach (var (modelId, kind) in previous)
        {
            if (status.ContainsKey(modelId))
                kept[modelId] = kind;
        }
        return kept;
    }

    /// <summary>Counts status questions, so only the latest one's answer is applied (B353).</summary>
    private int _statusGeneration;

    private static readonly IReadOnlyDictionary<string, ClassChangeKind> EmptyKinds =
        new Dictionary<string, ClassChangeKind>();

    /// <summary>
    /// The strongest change kind anywhere below each ancestor of a changed model.
    /// </summary>
    /// <remarks>
    /// <para>Keeps the highest kind seen at each package — which is what
    /// <see cref="ClassChangeKind"/>'s ordering is for. A package with one reformatted class and one
    /// changed equation under it reports the equation, because that is the one the user has to go
    /// and look at.</para>
    ///
    /// <para><b>Climbed through <see cref="AncestorChain"/></b>, so containment is what decides
    /// which package a change belongs to. This used to split the dotted id, which is the mistake
    /// B189 already recorded once: a quoted identifier carries dots of its own, so the split
    /// attributed the change to packages that do not exist and the real one got nothing.</para>
    ///
    /// <para>Driven by the VCS status rather than by the kinds, so a repository whose changes could
    /// not be classified still bubbles a marker up its packages — which is what MLQT did for
    /// everything before B191, and is still the right answer when nothing better is known.</para>
    /// </remarks>
    internal static Dictionary<string, ClassChangeKind> DescendantKinds(
        IEnumerable<string> modelIds,
        IReadOnlyDictionary<string, ClassChangeKind> kinds,
        Func<string, ModelNode?> lookup)
    {
        var descendants = new Dictionary<string, ClassChangeKind>(StringComparer.Ordinal);

        foreach (var modelId in modelIds)
        {
            // A class that is in a changed file but was not itself changed contributes nothing to
            // its ancestors - otherwise every package above a modified package.mo would claim a
            // change that is not there.
            var kind = kinds.TryGetValue(modelId, out var known) ? known : ClassChangeKind.Unknown;
            if (kind == ClassChangeKind.Unchanged)
                continue;

            foreach (var parentId in AncestorChain(modelId, lookup))
            {
                if (!descendants.TryGetValue(parentId, out var existing) || kind > existing)
                    descendants[parentId] = kind;
            }
        }

        return descendants;
    }

    /// <summary>
    /// Which of a repository's models the browser shows (B191).
    /// </summary>
    internal enum ChangeFilter
    {
        /// <summary>The ordinary tree, everything in it.</summary>
        None,

        /// <summary>Every class with an uncommitted change of its own.</summary>
        Changed,

        /// <summary>
        /// The changes a reviewer has to read. Anything not <i>known</i> to be harmless is in here,
        /// including a class MLQT could not compare — leaving those out would be a filter that hides
        /// exactly what it was asked to find.
        /// </summary>
        AffectsSimulation,

        /// <summary>Changes MLQT is prepared to vouch for as layout, wording or graphics.</summary>
        Cosmetic,
    }

    private ChangeFilter _changeFilter = ChangeFilter.None;

    /// <summary>The filter the chips currently apply, for a test to read.</summary>
    internal ChangeFilter ActiveChangeFilter => _changeFilter;

    /// <summary>
    /// The tree the browser is showing: the whole library, or only what the filter selects.
    /// </summary>
    /// <remarks>
    /// Rebuilt when the filter or the working copy changes rather than per render, because
    /// <c>MudTreeView</c> is handed these objects and re-creating them under it on every render is
    /// how a tree loses its expansion state.
    /// </remarks>
    private List<TreeItemData<ModelNode>> _filteredTreeItems = new();

    /// <summary>
    /// The descendant rollup over the classes the filter selected, rather than over every change.
    /// </summary>
    /// <remarks>
    /// A package in the Cosmetic view would otherwise carry the orange dot it earns from a
    /// simulation change the filter has just excluded — true of the repository, and a contradiction
    /// of the view the user is looking through.
    /// </remarks>
    private Dictionary<string, ClassChangeKind> _filteredDescendantKinds = new();

    /// <summary>The rollup that matches what is on screen.</summary>
    private IReadOnlyDictionary<string, ClassChangeKind> ActiveDescendantKinds =>
        _changeFilter == ChangeFilter.None ? _descendantChangeKinds : _filteredDescendantKinds;

    internal List<TreeItemData<ModelNode>> ActiveTreeItems =>
        _changeFilter == ChangeFilter.None ? TreeItems
        : _filterBuilding ? NothingYet
        : _filteredTreeItems;

    /// <summary>
    /// True while a large filtered tree is being built on the pool. The previous filter's tree is not
    /// shown under the new chip meanwhile - it showed the classes the user had just filtered away.
    /// </summary>
    private bool _filterBuilding;

    private static readonly List<TreeItemData<ModelNode>> NothingYet = new();

    /// <summary>
    /// The lazy loader, but only for the unfiltered tree.
    /// </summary>
    /// <remarks>
    /// A filtered tree is built whole and already carries its children, so asking the server for
    /// them again would replace a pruned package's children with all of them.
    /// </remarks>
    internal Func<ModelNode?, Task<IReadOnlyCollection<TreeItemData<ModelNode>>>>? ActiveServerData =>
        _changeFilter == ChangeFilter.None ? LoadServerData : null;


    /// <summary>
    /// How many classes a filter would show. Displayed on its chip, so the user can see there is
    /// nothing under "Cosmetic only" without selecting it and reading an empty tree.
    /// </summary>
    internal int CountFor(ChangeFilter filter) => filter switch
    {
        ChangeFilter.Changed => _changeCounts.Changed,
        ChangeFilter.AffectsSimulation => _changeCounts.AffectsSimulation,
        ChangeFilter.Cosmetic => _changeCounts.Cosmetic,
        _ => 0,
    };

    /// <summary>The classes the current filter selects.</summary>
    /// <remarks>
    /// Driven by the VCS status map, so a class is a candidate because its file changed and the
    /// filter then decides on the kind. A class in a changed file that was not itself touched is
    /// never selected by any of them.
    /// </remarks>
    internal IReadOnlyList<ModelNode> FilteredModels() =>
        Matching(_changeFilter, _modelVcsStatus, _modelChangeKinds, LibraryDataService.CombinedGraph);

    private static List<ModelNode> Matching(
        ChangeFilter filter, IReadOnlyDictionary<string, VcsFileStatus> status,
        IReadOnlyDictionary<string, ClassChangeKind> kinds, DirectedGraph graph)
    {
        var matches = new List<ModelNode>();
        if (filter == ChangeFilter.None)
            return matches;

        foreach (var modelId in status.Keys)
        {
            var kind = kinds.TryGetValue(modelId, out var known) ? known : ClassChangeKind.Unknown;
            if (!Selects(filter, kind))
                continue;

            if (graph.GetNode<ModelNode>(modelId) is { } model)
                matches.Add(model);
        }

        return matches;
    }

    /// <summary>Whether a filter wants a class of this kind.</summary>
    internal static bool Selects(ChangeFilter filter, ClassChangeKind kind) => filter switch
    {
        ChangeFilter.Changed => kind != ClassChangeKind.Unchanged,
        ChangeFilter.AffectsSimulation => kind is not (ClassChangeKind.Unchanged or ClassChangeKind.Cosmetic),
        ChangeFilter.Cosmetic => kind == ClassChangeKind.Cosmetic,
        _ => false,
    };

    /// <summary>
    /// The tree pruned to <paramref name="matches"/> and the packages that contain them.
    /// </summary>
    /// <remarks>
    /// <para><b>Built whole, not lazily.</b> The ordinary tree fetches a node's children when it is
    /// expanded, which cannot answer "show me only the changed classes" — finding out which packages
    /// have one would mean expanding all of them. A filtered tree is small by construction (it is
    /// the uncommitted changes), so it is cheaper to build the whole thing.</para>
    ///
    /// <para><b>It opens exactly as far as the user had the tree open</b>, from
    /// <paramref name="expanded"/>. Opening every node instead would mean that applying a filter,
    /// and then clearing it, left the tree spread out in a way the user never asked for — the two
    /// views share one expansion record, so anything this opens is opened in the full tree too.</para>
    ///
    /// <para>Ancestors come from <see cref="AncestorChain"/>, so the packages shown are the ones
    /// that really contain the class. An ancestor the lookup cannot resolve is skipped and its
    /// child attaches to the nearest one that resolved, which keeps a malformed graph showing the
    /// changes rather than nothing.</para>
    /// </remarks>
    /// <param name="matches">The classes the filter selected.</param>
    /// <param name="lookup">Finds a model by id — how the containing packages are reached.</param>
    /// <param name="expanded">The ids the user has open, which this neither adds to nor ignores.</param>
    internal static List<TreeItemData<ModelNode>> BuildFilteredTree(
        IEnumerable<ModelNode> matches, Func<string, ModelNode?> lookup, IReadOnlySet<string> expanded)
    {
        var built = new Dictionary<string, TreeItemData<ModelNode>>(StringComparer.Ordinal);

        // Children is an IReadOnlyCollection on the item, so each node's is gathered here and
        // assigned once at the end rather than appended to in place.
        var children = new Dictionary<string, List<ITreeItemData<ModelNode>>>(StringComparer.Ordinal);
        var roots = new List<ITreeItemData<ModelNode>>();

        foreach (var match in matches)
        {
            TreeItemData<ModelNode>? parent = null;

            foreach (var id in AncestorChain(match.Id, lookup).Append(match.Id))
            {
                if (built.TryGetValue(id, out var existing))
                {
                    parent = existing;
                    continue;
                }

                var model = id == match.Id ? match : lookup(id);
                if (model is null)
                    continue;

                var item = new TreeItemData<ModelNode>
                {
                    Value = model,
                    Icon = IconForClassType(model.ClassType),
                    Expanded = expanded.Contains(id),
                };

                built[id] = item;
                children[id] = [];
                (parent is null ? roots : children[parent.Value!.Id]).Add(item);
                parent = item;
            }
        }

        foreach (var (id, item) in built)
        {
            var own = children[id];
            own.Sort(ByName);

            // Expandable governs the arrow. Only a package that kept a child gets one; a class
            // whose own children the filter did not select must not offer to open into nothing.
            item.Expandable = own.Count > 0;
            item.Children = own;
        }

        roots.Sort(ByName);
        return roots.Cast<TreeItemData<ModelNode>>().ToList();
    }

    private static readonly Comparison<ITreeItemData<ModelNode>> ByName =
        (left, right) => string.Compare(left.Value?.Name, right.Value?.Name, StringComparison.Ordinal);

    /// <summary>
    /// Rebuilds the filtered tree from the current filter and the current set of changes.
    /// </summary>
    /// <remarks>
    /// Built on a background thread. With every changed class unclassified - more files changed than
    /// the classifier compares - "Changed" selects all of them, and building that tree on the
    /// dispatcher, twice per refresh, would hold the window. Numbered like the status, so a build
    /// that finishes after a newer one was asked for is dropped.
    /// </remarks>
    /// <param name="filterChanged">True when the user has just chosen another filter: the tree on
    /// screen is then the old filter's, and is not shown under the new chip while a large one is built.
    /// A refresh of the same filter keeps showing it until the new one lands.</param>
    private async Task RefreshFilteredTreeAsync(bool filterChanged = false)
    {
        var generation = ++_filterGeneration;
        var filter = _changeFilter;
        _filterBuilding = false;
        if (filter == ChangeFilter.None)
        {
            _filteredTreeItems = new List<TreeItemData<ModelNode>>();
            _filteredDescendantKinds = new Dictionary<string, ClassChangeKind>();
            return;
        }

        // Taken here, on the dispatcher: the maps are replaced rather than changed, but the
        // expansion record is changed in place as the user opens and closes nodes.
        var status = _modelVcsStatus;
        var kinds = _modelChangeKinds;
        var expanded = new HashSet<string>(_expandedNodeIds, StringComparer.Ordinal);
        var lookup = LibraryDataService.GetModelById;

        // Choosing the classes is one pass over the changed ones and stays here. Building their tree
        // walks every ancestor of each; a filter selecting a few hundred is built here too, and only
        // a large one goes to the pool - a hop each time costs more than a small build, and under a
        // busy pool it is a wait.
        var matches = Matching(filter, status, kinds, LibraryDataService.CombinedGraph);
        if (matches.Count <= BuildFilteredTreeInlineUpTo)
        {
            _filteredTreeItems = BuildFilteredTree(matches, lookup, expanded);
            _filteredDescendantKinds = DescendantKinds(matches.Select(m => m.Id), kinds, lookup);
            StateHasChanged();
            return;
        }

        if (filterChanged)
        {
            _filterBuilding = true;
            StateHasChanged();
        }

        try
        {
            var (items, descendants) = await Task.Run(() =>
                (BuildFilteredTree(matches, lookup, expanded),
                 DescendantKinds(matches.Select(m => m.Id), kinds, lookup)));

            // Through the dispatcher, not on whatever thread the await came back on: started from a
            // callback the renderer ran inline, this resumed on the pool and the render threw.
            await InvokeAsync(() =>
            {
                if (generation != _filterGeneration)
                    return;

                _filterBuilding = false;
                _filteredTreeItems = items;
                _filteredDescendantKinds = descendants;
                StateHasChanged();
            });
        }
        catch (Exception ex)
        {
            LoggingService.Warn(nameof(LibraryBrowser), $"Could not build the filtered tree: {ex.Message}");
            await InvokeAsync(() =>
            {
                if (generation != _filterGeneration)
                    return;
                _filterBuilding = false;
                StateHasChanged();
            });
        }
    }

    /// <summary>Counts filtered-tree builds, so only the latest one's result is shown.</summary>
    private int _filterGeneration;

    /// <summary>A filtered tree of up to this many classes is built on the dispatcher.</summary>
    private const int BuildFilteredTreeInlineUpTo = 1000;

    internal async Task OnChangeFilterChanged(ChangeFilter filter)
    {
        _changeFilter = filter;
        StateHasChanged();
        await RefreshFilteredTreeAsync(filterChanged: true);
    }

    /// <summary>
    /// What to draw beside a model in the tree — the one decision, asked by both tree templates.
    /// </summary>
    internal ChangeMarker MarkerFor(ModelNode? model)
    {
        if (model?.Id is not { } id)
            return ChangeMarker.None;

        var status = _modelVcsStatus.TryGetValue(id, out var fileStatus) ? fileStatus : (VcsFileStatus?)null;
        var kind = _modelChangeKinds.TryGetValue(id, out var own) ? own : ClassChangeKind.Unknown;
        var descendants = ActiveDescendantKinds.TryGetValue(id, out var below) ? below : ClassChangeKind.Unchanged;

        return ChangeMarker.For(status, kind, descendants);
    }

    public void Dispose()
    {
        NavState.OnChangeModel -= OnModelChanged;
        NavState.OnEnableMultiSelect -= OnSelectionModeChanged;
        NavState.OnSelectedModelsChanged -= OnExternalSelectedModelsChanged;
        NavState.OnVcsFilesChanged -= OnVcsFilesChangedHandler;
        NavState.OnVcsWorkChanged -= OnVcsWorkChanged;
        LibraryDataService.OnTreeDataChanged -= OnTreeDataChanged;
        RepositoryService.OnRepositoryLoadStateChanged -= OnRepositoryLoadStateChanged;
        RepositoryService.OnRepositoriesChanged -= OnRepositoriesChanged;
        FileMonitoringService.OnRepositoryFileActivity -= OnRepositoryFileActivity;
    }

    /// <summary>
    /// Fired after a VCS operation (merge+commit, update, revert, switch) completes and
    /// the analysis pipeline runs. Re-checks uncommitted changes so that any stale change markers
    /// (e.g. from before a commit) are cleared.
    /// </summary>
    private async void OnVcsFilesChangedHandler(string repositoryId)
    {
        if (Repository?.Id != repositoryId) return;
        await InvokeAsync(async () =>
        {
            // The tree, then the VCS status mapping from the current working copy state. After a
            // successful commit that mapping is empty, clearing stale annotations.
            await RefreshTreeThenChangesAsync();
        });
    }

    /// <summary>
    /// Fired by the file monitor for any file activity in the repository directory, including
    /// non-Modelica files. Debounced to avoid hammering SVN/Git status on rapid changes.
    /// Invalidates the working copy cache and refreshes commit/revert button state.
    /// </summary>
    private async void OnRepositoryFileActivity(string repositoryId)
    {
        if (Repository?.Id != repositoryId) return;

        // Invalidated on every event, throttled only in asking again. Throttling both dropped the
        // invalidation of every change after the first in a burst, so a file saved a second after
        // another stayed out of the cached status - and the commit dialog, which reads that cache
        // rather than asking SVN again, did not list it. Invalidating is a dictionary entry; it is
        // the query that costs.
        RepositoryService.InvalidateWorkingCopyCache(repositoryId);

        var now = Environment.TickCount64;
        if (now - _lastFileActivityTicks < FileActivityDebounceMs) return;
        _lastFileActivityTicks = now;

        await InvokeAsync(async () =>
        {
            await CheckForUncommittedChangesAsync();
            StateHasChanged();
        });
    }

    /// <summary>
    /// ServerData callback for lazy loading tree children.
    /// Called by MudTreeView when a node is expanded.
    /// </summary>
    private async Task<IReadOnlyCollection<TreeItemData<ModelNode>>> LoadServerData(ModelNode? parentNode)
    {
        var allItems = ToTreeItems(await LibraryDataService.GetChildModelsAsync(parentNode));

        // If in repository mode, filter to only show items from this repository's libraries
        List<TreeItemData<ModelNode>> items;
        if (Repository != null && parentNode == null)
        {
            items = allItems
                .Where(item => item.Value != null && IsLibraryInRepository(item.Value.LibraryId))
                .ToList();
        }
        else
        {
            items = allItems.ToList();
        }

        // Restore expansion state for the loaded items
        RestoreExpansionState(items);

        return items.AsReadOnly();
    }

    /// <summary>
    /// Wraps models from the (UI-agnostic) library data service into MudTreeView items: picks an icon
    /// from the class type and marks the node expandable when the model has children. Children are left
    /// null so they load on demand via ServerData.
    /// </summary>
    private List<TreeItemData<ModelNode>> ToTreeItems(IReadOnlyList<ModelNode> models)
        => models.Select(model => new TreeItemData<ModelNode>
        {
            Value = model,
            Icon = IconForClassType(model.ClassType),
            Expandable = LibraryDataService.ModelHasChildren(model.Id),
            Expanded = false,
            Children = null
        }).ToList();

    private static string IconForClassType(string classType) => classType switch
    {
        "function" => Icons.Material.Filled.Functions,
        "block" => Icons.Material.Filled.ViewModule,
        "connector" => Icons.Material.Filled.Power,
        "record" => Icons.Material.Filled.DataObject,
        "package" => Icons.Material.Filled.FolderOpen,
        _ => Icons.Material.Filled.ModelTraining
    };

    private bool IsLibraryInRepository(string libraryId)
    {
        if (Repository == null)
            return true;

        return Repository.LibraryIds.Contains(libraryId);
    }

    /// <summary>
    /// Called when library data changes to refresh the tree view.
    /// Suppressed during batch VCS operations to prevent rapid tree rebuilds.
    /// </summary>
    private async void OnTreeDataChanged()
    {
        await InvokeAsync(async () =>
        {
            if (_suppressTreeRefresh) return;
            await RefreshTreeThenChangesAsync();
        });
    }

    private void OnRepositoryLoadStateChanged(string repositoryId, bool isLoading)
    {
        if (Repository != null && Repository.Id == repositoryId)
        {
            _isLoading = isLoading;
            InvokeAsync(StateHasChanged);
        }
    }

    /// <summary>
    /// Refreshes the top-level tree items from the LibraryDataService, preserving the expansion
    /// state of previously expanded nodes — and times each step.
    ///
    /// <para><b>The timing is here because reading did not settle it.</b> Startup stutter was
    /// reported against this path and three plausible causes turned out to be already fixed — the
    /// bulk-load notifications are suppressed to one, the working-copy query is off-thread, and the
    /// tree itself is only top-level. Everything below runs on the dispatcher, which is also the
    /// desktop host's window message pump, so what is wanted is the one that costs tens of
    /// milliseconds and not a fourth guess. B253 was found this way: time the steps and let the next
    /// run say which.</para>
    /// </summary>
    private async Task RefreshTreeItems()
    {
        var total = System.Diagnostics.Stopwatch.StartNew();
        var step = System.Diagnostics.Stopwatch.StartNew();

        var allItems = ToTreeItems(await LibraryDataService.GetTopLevelModelsAsync());
        var topLevelMs = step.ElapsedMilliseconds;
        step.Restart();

        if (Repository != null)
        {
            // Filter to only show libraries from this repository
            TreeItems = allItems
                .Where(item => item.Value != null && IsLibraryInRepository(item.Value.LibraryId))
                .OrderBy(item => item.Value?.Name)
                .ToList();
        }
        else
        {
            TreeItems = allItems.OrderBy(item => item.Value?.Name).ToList();
        }

        var filterMs = step.ElapsedMilliseconds;
        step.Restart();

        // Compute which parent packages contain descendants with parser errors so the
        // warning icon bubbles up the tree and the user can find the problem model.
        RefreshDescendantParserErrors();
        var parserErrorsMs = step.ElapsedMilliseconds;
        step.Restart();

        // Restore expansion state for previously expanded nodes, materialising their children so the
        // rebuilt tree renders a consistent expanded state (icon + children) rather than an "expanded"
        // node with null children that MudTreeView won't auto-load after a programmatic rebuild.
        await RestoreExpansionStateAsync(TreeItems);
        var expansionMs = step.ElapsedMilliseconds;

        // Only when it is worth reading. A tree refresh that costs nothing happens constantly.
        //
        // **"top level" is no longer time on this thread**, and the distinction matters because a
        // number here used to mean a blocked window. `GetTopLevelModelsAsync` runs on the pool now
        // and queues behind any other tree doing the same, so this figure is wall clock — waiting
        // included — while the dispatcher is free. Every other step is still measured here, on the
        // dispatcher, and those are the ones to worry about (B258).
        if (total.ElapsedMilliseconds >= 50)
        {
            var onThisThread = filterMs + parserErrorsMs + expansionMs;
            LoggingService.Debug(nameof(LibraryBrowser),
                $"Tree refresh for '{Repository?.Name ?? "all"}' took {total.ElapsedMilliseconds}ms "
                + $"({onThisThread}ms of it on the UI thread: filter {filterMs}ms, "
                + $"parser errors {parserErrorsMs}ms, expansion {expansionMs}ms; "
                + $"top level {topLevelMs}ms awaited off it)");
        }
    }

    /// <summary>
    /// Rebuilds <see cref="_modelsWithDescendantParserErrors"/> from the current set of
    /// models in the graph. A package id is added to the set if any model whose id begins
    /// with "<packageId>." has parser errors.
    /// </summary>
    private void RefreshDescendantParserErrors()
        => _modelsWithDescendantParserErrors = LibraryDataService.ModelsWithDescendantParserErrors();

    /// <summary>
    /// Builds the hover tooltip for a tree node's parser-error indicator.
    /// </summary>
    private string GetParserErrorTooltip(ModelNode node)
    {
        if (node.HasFatalParseFailure)
            return "This file could not be fully parsed. The contents shown may be incomplete or replaced with a placeholder. See the Findings panel for details.";
        if (node.HasParserErrors)
        {
            var count = node.Definition.ParserErrors.Count;
            return count == 1
                ? "This model has 1 parser error. See the Findings panel for details."
                : $"This model has {count} parser errors. See the Findings panel for details.";
        }
        return "A model inside this package has a parser error.";
    }

    /// <summary>
    /// Recursively restores expansion state for tree items based on _expandedNodeIds.
    /// </summary>
    private void RestoreExpansionState(IEnumerable<ITreeItemData<ModelNode>> items)
    {
        foreach (var item in items)
        {
            if (item.Value != null && _expandedNodeIds.Contains(item.Value.Id))
            {
                item.Expanded = true;
            }

            if (item.Children != null)
            {
                RestoreExpansionState(item.Children);
            }
        }
    }

    /// <summary>
    /// Like <see cref="RestoreExpansionState"/>, but for a programmatic tree rebuild it also
    /// materialises the children of each expanded node (loading them on demand if the rebuilt item
    /// has none). MudTreeView will not auto-invoke its <c>ServerData</c> for a node that is already
    /// marked <c>Expanded</c> when the tree is replaced wholesale, so without this a previously
    /// expanded package renders with the expanded icon but no children until it is clicked — and the
    /// click then collapses it. Pre-loading the children keeps the icon and the rendered rows in sync.
    /// </summary>
    private async Task RestoreExpansionStateAsync(IEnumerable<ITreeItemData<ModelNode>> items)
    {
        foreach (var item in items)
        {
            if (item.Value == null || !_expandedNodeIds.Contains(item.Value.Id))
                continue;

            item.Expanded = true;

            if (item.Children == null && item.Expandable)
            {
                var children = await LoadServerData(item.Value);
                item.Children = children.Cast<ITreeItemData<ModelNode>>().ToList();
            }

            if (item.Children != null)
                await RestoreExpansionStateAsync(item.Children);
        }
    }

    /// <summary>
    /// Called when a tree node's expansion state changes. <c>_expandedNodeIds</c> is the one record
    /// of it, so the state survives a refresh and the filtered tree opens to the same places the
    /// full one does (B191).
    /// </summary>
    internal void OnNodeExpandedChanged(ITreeItemData<ModelNode> node, bool expanded)
    {
        node.Expanded = expanded;

        if (node.Value != null)
        {
            if (expanded)
            {
                _expandedNodeIds.Add(node.Value.Id);
            }
            else
            {
                _expandedNodeIds.Remove(node.Value.Id);
            }
        }
    }

    /// <summary>
    /// Persists children loaded on demand by <see cref="LoadServerData"/> back into the
    /// <c>treeItem.Children</c> data tree.
    /// <para>
    /// Required by MudBlazor 9.4+: when a MudTreeView has both <c>ItemTemplate</c> and
    /// <c>Items</c> set, <c>GetSelectableValues()</c> derives the set of selectable values
    /// from the <c>Items</c> data tree (not the rendered components). A child loaded on
    /// demand that isn't written back here is therefore treated as unselectable —
    /// <c>SetSelectedValueAsync</c> resets the selection to default and the click appears to
    /// do nothing. Writing the loaded children back keeps the data tree complete so nested
    /// nodes select on the first click. (In 9.0 selectable values came from the registered
    /// items, so this wiring wasn't needed for selection.)
    /// </para>
    /// </summary>
    private void OnNodeChildrenLoaded(
        ITreeItemData<ModelNode> treeItem, IReadOnlyCollection<ITreeItemData<ModelNode>> children)
    {
        treeItem.Children = children?.ToList();
    }

    private async void OnSelectionModeChanged()
    {
        await InvokeAsync(StateHasChanged);
    }

    private async void OnExternalSelectedModelsChanged()
    {
        SyncSelectedNodes();
        await InvokeAsync(StateHasChanged);
    }

    private void SyncSelectedNodes()
    {
        _selectedNodes = new HashSet<ModelNode>(
            NavState.SelectedModelIDs.Select(id => new ModelNode(id, id)));
    }

    private void OnModelSelected(ModelNode? selectedNode)
    {
        _currentModelName = selectedNode?.Id ?? string.Empty;

        // Flagged across the call because ChangeModelID raises OnChangeModel synchronously, and the
        // handler would otherwise reveal a class the user has this moment clicked on.
        _selectingFromTree = true;
        try
        {
            NavState.ChangeModelID(_currentModelName);
        }
        finally
        {
            _selectingFromTree = false;
        }
    }

    private void OnModelsSelected(IReadOnlyCollection<ModelNode> selectedNodes)
    {
        if (selectedNodes == null || selectedNodes.Count == 0)
        {
            _selectedNodes = new HashSet<ModelNode>();
            NavState.ClearSelectedModels();
            _currentModelName = string.Empty;
        }
        else
        {
            var nonNullNodes = selectedNodes.Where(n => n != null).ToList();
            _selectedNodes = new HashSet<ModelNode>(nonNullNodes);
            var modelIds = nonNullNodes.Select(n => n.Id).ToList();
            NavState.SetSelectedModels(modelIds);
            _currentModelName = modelIds.Count == 1 ? modelIds[0] : $"{modelIds.Count} models selected";
        }
        StateHasChanged();
    }

    private async void OnModelChanged()
    {
        // On the dispatcher, all of it. The event is raised on whatever thread changed the model, and
        // the reveal changes this component's state and may render it - which off the dispatcher
        // throws, and in an async void handler takes the process with it.
        try
        {
            await InvokeAsync(async () =>
            {
                _currentModelName = NavState.ModelID;

                // Opened from somewhere else — a finding, a dependency, the navigation stack — so show
                // where it is (B189). A class opened this way used to appear in the viewer while the
                // tree stayed wherever it was, which left nothing to say what had just been opened or
                // what it sits in.
                if (!_selectingFromTree)
                    await RevealAsync(NavState.ModelID);

                StateHasChanged();
            });
        }
        catch (Exception ex)
        {
            LoggingService.Warn(nameof(LibraryBrowser), $"Could not show {NavState.ModelID} in the tree: {ex.Message}");
        }
    }

    /// <summary>
    /// Set while this browser is the thing that changed the selection, so the reveal does not fight
    /// the click that caused it: a user who has just collapsed a package and clicked a class
    /// elsewhere should not have it expanded again underneath them.
    /// </summary>
    private bool _selectingFromTree;

    /// <summary>
    /// The ids that have to be open for <paramref name="modelId"/> to be visible, outermost first
    /// and not including the class itself.
    /// </summary>
    /// <remarks>
    /// <para>Walked through <c>ParentModelName</c> rather than by splitting the dotted name, because
    /// containment is what the tree nests by and the two are not always the same thing — a class
    /// reached through a library alias, or one whose name carries dots of its own (a quoted
    /// identifier), would give a chain of packages that do not exist.</para>
    ///
    /// <para>Stops at a name the lookup does not know, and guards against a cycle: a malformed graph
    /// should leave the tree unrevealed, not spin.</para>
    /// </remarks>
    internal static List<string> AncestorChain(string? modelId, Func<string, ModelNode?> lookup)
    {
        var chain = new List<string>();
        if (string.IsNullOrEmpty(modelId))
            return chain;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = lookup(modelId);

        while (current is not null
               && !string.IsNullOrEmpty(current.ParentModelName)
               && seen.Add(current.Id))
        {
            chain.Add(current.ParentModelName!);
            current = lookup(current.ParentModelName!);
        }

        chain.Reverse();
        return chain;
    }

    /// <summary>
    /// Opens the packages above <paramref name="modelId"/> and selects it, if it is in this tree.
    /// </summary>
    /// <remarks>
    /// Several browsers are rendered in repository mode, one per repository, and a class belongs to
    /// one of them — so this returns without touching anything when the chain does not start at one
    /// of this tree's own roots. Otherwise every repository's tree would expand for every class.
    /// </remarks>
    private async Task RevealAsync(string? modelId)
    {
        if (string.IsNullOrEmpty(modelId) || TreeItems.Count == 0)
            return;

        var chain = AncestorChain(modelId, LibraryDataService.GetModelById);
        var rootId = chain.Count > 0 ? chain[0] : modelId;

        if (!TreeItems.Any(item => item.Value?.Id == rootId))
            return;

        foreach (var id in chain)
            _expandedNodeIds.Add(id);

        // The same walk a rebuild uses, and for the same reason: a node marked expanded whose
        // children have never been fetched renders open and empty.
        await RestoreExpansionStateAsync(TreeItems);

        // Under a change filter the view is the filtered tree, whose items were opened when it was
        // built - so it is built again from the expansion record just updated, or the reveal opens
        // the tree the user is not looking at (B358). Awaited: the selection below is in it.
        await RefreshFilteredTreeAsync();

        var model = LibraryDataService.GetModelById(modelId);
        if (model is not null)
            _selectedNodes = [model];
    }

    private Task RefreshRepository() => RunVcsOperationAsync(async () =>
    {
        if (Repository == null)
            return;

        var repository = Repository;

        _isLoading = true;
        StateHasChanged();

        // Pause file monitoring before the VCS update to prevent the flood of file-change events
        // from locking up the UI. Handed to the analysis pipeline, which restarts it after
        // formatting, or started again here if the update never gets that far (B294).
        using var pause = MonitorPause.Begin(FileMonitoringService, WorkingCopyOf(repository));
        try
        {
            // Update the repository from the remote if it's a VCS repository
            if (repository.VcsType != RepositoryVcsType.Local)
            {
                var updateResult = await RepositoryService.UpdateRepositoryAsync(repository.Id);
                if (!updateResult.Success && !string.IsNullOrEmpty(updateResult.ErrorMessage))
                {
                    Snackbar.Add($"Update failed: {updateResult.ErrorMessage}", Severity.Error);
                }
                else if (updateResult.HasChanges)
                {
                    Snackbar.Add($"Updated to revision {updateResult.NewRevision}", Severity.Success);
                }
                else
                {
                    Snackbar.Add("Already up to date", Severity.Info);
                }
            }

            await ReloadAndAnalyseAsync(repository, pause);
        }
        catch (Exception ex)
        {
            LoggingService.Error(nameof(LibraryBrowser), $"Updating repository {repository.Name} failed", ex);
            Snackbar.Add($"Update failed: {ex.Message}", Severity.Error);
        }
        finally
        {
            _isLoading = false;
            StateHasChanged();
        }
    });

    /// <summary>
    /// Reloads a repository's libraries from a working copy a VCS operation has rewritten, then
    /// starts the formatting and analysis pipeline - in that order, and for an operation started
    /// from this browser, from here only (B296).
    /// </summary>
    /// <remarks>
    /// <para>The order is the point. The merge and rebase dialogs used to start the pipeline while
    /// they were still open, and this browser then removed and reloaded every library once they
    /// closed, so the analysis ran over a graph being rebuilt under it. A dialog now records what it
    /// did in a <see cref="VcsDialogOutcome"/> and leaves the rest to this.</para>
    ///
    /// <para>With <paramref name="analyse"/> false the pipeline is not started: a merge or rebase
    /// left with conflicts has files in it that are not Modelica, and the pipeline formats every
    /// changed file.</para>
    ///
    /// <para><b>Every repository in the working copy</b>, not only this one (B301): a VCS operation
    /// acts on the whole checkout, so a second library checked out beside this one has been rewritten
    /// too.</para>
    /// </remarks>
    private async Task ReloadAndAnalyseAsync(Repository repository, MonitorPause? pause, bool analyse = true)
    {
        var workingCopy = WorkingCopyOf(repository);

        // Said, because it is most of the wait and nothing else on screen accounts for it: the
        // VCS step has finished by now, and without this the progress bar that stays up reads
        // as the update still running (B294).
        Snackbar.Add("Reloading libraries…", Severity.Normal);

        // Reload library data from disk (re-discover libraries, re-parse changed files).
        // RefreshRepositoryAsync removes and reloads all libraries, so the old expansion
        // state references stale tree items with null Children — clear it to avoid the
        // "expanded but no children visible" MudTreeView glitch.
        foreach (var each in workingCopy)
            await RepositoryService.RefreshRepositoryAsync(each.Id);
        _expandedNodeIds.Clear();
        await RefreshTreeThenChangesAsync();

        if (!analyse)
            return;

        // Trigger background analysis (formatting + dependencies + style + resources).
        // Handler will restart monitoring once formatting is complete.
        pause?.HandOver();
        foreach (var each in workingCopy)
            NavState.VcsFilesChanged(each.Id);
    }

    /// <summary>
    /// This repository and every other one checked out in the same working copy (B301).
    /// </summary>
    private IReadOnlyList<Repository> WorkingCopyOf(Repository repository)
    {
        var sharing = RepositoryService.GetRepositoriesSharingWorkingCopy(repository.Id);
        return sharing is { Count: > 0 } ? sharing : [repository];
    }

    /// <summary>
    /// What follows a VCS dialog, whichever way it was closed: nothing but a status refresh if it
    /// left the working copy alone, and a reload and analysis if it did not.
    /// </summary>
    internal async Task AfterVcsDialogAsync(Repository repository, VcsDialogOutcome outcome, string operation)
    {
        if (!outcome.WorkingCopyChanged)
        {
            RepositoryService.InvalidateWorkingCopyCache(repository.Id);
            await RefreshTreeThenChangesAsync();
            return;
        }

        _isLoading = true;
        StateHasChanged();
        try
        {
            await ReloadAndAnalyseAsync(repository, pause: null, analyse: !outcome.LeftInProgress);

            if (outcome.LeftInProgress)
                Snackbar.Add(operation switch
                    {
                        // A rebase is finished by continuing it, not by a commit, which is refused
                        // while it is in progress (B327) - and Rebase is where that is (B382).
                        "rebase" => "The rebase is not finished: resolve the remaining conflicts and continue it, or abort it, from Rebase.",
                        // Nothing to commit or abort: the working copy is part on each branch.
                        "branch switch" => "The branch switch did not finish, so the working copy is part on each branch and was " +
                                           "not formatted or analysed. Resolve any conflicts and switch again.",
                        _ => $"The {operation} is not finished: resolve the remaining conflicts and commit, or abort it.",
                    },
                    Severity.Warning);
        }
        catch (Exception ex)
        {
            LoggingService.Error(nameof(LibraryBrowser), $"Reloading {repository.Name} after the {operation} failed", ex);
            Snackbar.Add($"Reloading after the {operation} failed: {ex.Message}", Severity.Error);
        }
        finally
        {
            _isLoading = false;
            StateHasChanged();
        }
    }

    /// <summary>
    /// Whether this Git repository is on no branch - a tag or a revision checked out directly.
    /// </summary>
    /// <remarks>
    /// Commit, Merge, Rebase and Push all act on a branch, and on a detached HEAD there is none: a
    /// commit or merge made there belongs to nothing and the next switch strands it, and a push has
    /// nothing to push. They were all offered, gated only on uncommitted changes (B327). The Git
    /// layer refuses them as well; this is so the user is not offered what will be refused.
    /// </remarks>
    private bool IsDetachedHead =>
        Repository is { VcsType: RepositoryVcsType.Git } repository && string.IsNullOrEmpty(repository.CurrentBranch);

    /// <summary>The tooltip for an action that needs a branch, saying why it is off when it is.</summary>
    private string NeedsABranch(string tooltip) =>
        IsRebaseInProgress
            ? $"{tooltip} - a rebase is in progress: continue or abort it first (More actions, Rebase)"
            : IsDetachedHead ? $"{tooltip} - needs a branch: HEAD is detached. Create a branch here first." : tooltip;

    /// <summary>The Create new branch tooltip, which on a detached HEAD says why it is highlighted.</summary>
    private string CreateBranchTooltip =>
        IsDetachedHead && !IsRebaseInProgress
            ? "Create a branch here - HEAD is detached, so Commit, Merge, Rebase and Push need a branch first"
            : "Create new branch";

    /// <summary>
    /// Whether this Git working copy is part-way through a rebase that stopped - HEAD is detached
    /// until it is continued or aborted, and the Rebase button is where both are done (B382).
    /// </summary>
    /// <remarks>
    /// Before this, a rebase that closed its dialog with conflicts could be finished nowhere in MLQT:
    /// the dialog never looked for one in progress, and Rebase was disabled on the detached HEAD the
    /// rebase itself had left.
    /// </remarks>
    private bool IsRebaseInProgress =>
        Repository is { VcsType: RepositoryVcsType.Git, RebaseInProgress: not null };

    private string MoreActionsTooltip =>
        IsRebaseInProgress ? "More actions - a rebase is in progress: continue or abort it from Rebase" : "More actions ...";

    private string RebaseTooltip =>
        IsRebaseInProgress ? "Continue or abort the rebase in progress" : NeedsABranch("Rebase current branch");

    /// <summary>
    /// Whether a VCS operation started from this browser is still running, so the others stay
    /// disabled until it finishes.
    /// </summary>
    private bool _vcsBusy;

    /// <summary>
    /// Whether no VCS operation may start from here: one started here is still running, or VCS
    /// work - an operation, or the analysis pipeline one started - is running anywhere (B326).
    /// </summary>
    private bool VcsBlocked => _vcsBusy || NavState.IsVcsWorkInProgress;

    private void OnVcsWorkChanged() => _ = InvokeAsync(StateHasChanged);

    /// <summary>
    /// Runs one VCS operation, refusing to start a second until it has finished (B294) - and until
    /// the analysis pipeline any earlier one started has finished too (B326).
    /// </summary>
    /// <remarks>
    /// <para>Nothing stopped two overlapping before: a Revert was still reloading its files one at a
    /// time when Update started removing and reloading every library in the same repository, and the
    /// two read and rewrote the same graph at once. The buttons are disabled while this is set; the
    /// check here is for the click that arrives before the render that disables them.</para>
    ///
    /// <para>The operation is counted as VCS work for as long as it runs, so the other browsers -
    /// one per repository - hold off too, and the pipeline it fires is counted from inside the
    /// operation, so there is no gap between the two.</para>
    /// </remarks>
    private async Task RunVcsOperationAsync(Func<Task> operation)
    {
        if (VcsBlocked)
        {
            if (NavState.IsVcsWorkInProgress && !_vcsBusy)
                Snackbar.Add("Wait for the previous version-control operation and its analysis to finish.", Severity.Info);
            return;
        }

        _vcsBusy = true;
        StateHasChanged();
        using var work = NavState.BeginVcsWork();
        try
        {
            await operation();
        }
        finally
        {
            _vcsBusy = false;
            StateHasChanged();
        }
    }

    private async Task ShowHistory() {
        if (Repository == null)
            return;
        var options = new DialogOptions { FullWidth = true };
        var parameters = new DialogParameters<VCSHistory>
        {
            {x => x.RepositoryID, Repository.Id}
        };
        await DialogService.ShowAsync<VCSHistory>("VCS History", parameters, options);
    }

    private Task ShowSwitchBranchDialog() => RunVcsOperationAsync(SwitchBranchAsync);

    private async Task SwitchBranchAsync()
    {
        if (Repository == null)
            return;

        var repository = Repository;
        var outcome = new VcsDialogOutcome();
        var parameters = new DialogParameters<SwitchBranchDialog>
        {
            { x => x.RepositoryId, repository.Id },
            { x => x.Outcome, outcome }
        };
        // Small, not the provider's Large default: the dialog is a list and a sentence, and
        // MudDialog grows to fit its content up to the cap - so selecting a tag, which adds a
        // paragraph explaining detached HEAD, stretched it to most of the screen the moment
        // the user clicked (B193). The content has a width of its own, so this is the belt to
        // that brace.
        var options = new DialogOptions { CloseOnEscapeKey = true, MaxWidth = MaxWidth.Small };
        var dialog = await DialogService.ShowAsync<SwitchBranchDialog>("Switch Branch", parameters, options);
        var result = await dialog.Result;

        if (result != null && !result.Canceled)
        {
            // SwitchBranchAsync already called RefreshRepositoryAsync internally, which
            // removed and reloaded all libraries from scratch. The old expansion state
            // references stale tree items whose Children are null (lazy-loaded), so
            // setting Expanded=true on them confuses MudTreeView (appears expanded but
            // no children visible; clicking toggle briefly shows then collapses).
            // Clear the expansion state so the tree starts fresh after a branch switch.
            _expandedNodeIds.Clear();
            Snackbar.Add($"Switched to branch: {result.Data}", Severity.Success);
            await RefreshTreeThenChangesAsync();

            // Every repository in the working copy switched, and SwitchBranchAsync reloaded all of
            // them - so all of them are analysed, not only this one (B301).
            foreach (var each in WorkingCopyOf(Repository))
                NavState.VcsFilesChanged(each.Id);
        }
        else if (outcome.WorkingCopyChanged)
        {
            // A switch stopped part way has rewritten files and reloaded nothing, however the dialog
            // was closed - which left the libraries describing the branch the working copy is no
            // longer on. CreateBranchDialog's switch has always been handled this way.
            await AfterVcsDialogAsync(repository, outcome, "branch switch");
        }
    }

    private Task ShowCreateBranchDialog() => RunVcsOperationAsync(CreateBranchAsync);

    private async Task CreateBranchAsync()
    {
        if (Repository == null)
            return;

        var repository = Repository;
        var outcome = new VcsDialogOutcome();
        var parameters = new DialogParameters<CreateBranchDialog>
        {
            { x => x.RepositoryId, repository.Id },
            { x => x.Outcome, outcome }
        };
        var options = new DialogOptions { CloseOnEscapeKey = true };
        var dialog = await DialogService.ShowAsync<CreateBranchDialog>("Create Branch", parameters, options);
        var result = await dialog.Result;

        // The switch rewrote files - the working copy was behind HEAD, which the branch is copied
        // from - so the libraries are reloaded from them and analysed, as after any switch. Asked
        // whichever way the dialog closed: a switch that failed part way has still written.
        if (outcome.WorkingCopyChanged)
        {
            await AfterVcsDialogAsync(repository, outcome, "branch switch");
            if (result != null && !result.Canceled)
                Snackbar.Add($"Created branch: {result.Data}", Severity.Success);
            return;
        }

        if (result != null && !result.Canceled)
        {
            // Nothing to reload: the switch rewrote no file, so the libraries are what is on disk,
            // and CreateBranchAsync has already read the new branch name. This used to remove and
            // reload every library for it (B296).
            Snackbar.Add($"Created branch: {result.Data}", Severity.Success);
            StateHasChanged();

            // A switch drops every cached working-copy status (OnRepositoriesChanged), and the next
            // commit had to ask SVN afresh: tens of seconds on a large working copy, all of it after
            // the user clicked Commit. Asked now instead, in the background, so the commit finds the
            // answer read or already being read - the query is shared (B293). Not awaited: the
            // markers it draws are not something the user is waiting for.
            _ = CheckForUncommittedChangesAsync();
        }
    }

    private Task ShowMergeBranchDialog() => RunVcsOperationAsync(MergeBranchAsync);

    private async Task MergeBranchAsync()
    {
        _showGitMenuDialog = false;
        if (Repository == null)
            return;

        var repository = Repository;
        var outcome = new VcsDialogOutcome();
        var options = new DialogOptions { CloseOnEscapeKey = true, FullWidth = true };

        // Waited for however it closes - a merge cancelled in its conflict phase has still rewritten
        // the working copy, and the outcome says so where a cancelled result cannot (B296).
        if (repository.VcsType == RepositoryVcsType.Git)
        {
            var gitParameters = new DialogParameters<GitMergeBranchDialog>
            {
                { x => x.RepositoryId, repository.Id },
                { x => x.Outcome, outcome }
            };
            var gitDialog = await DialogService.ShowAsync<GitMergeBranchDialog>("Merge Branch", gitParameters, options);
            await gitDialog.Result;
        }
        else
        {
            var parameters = new DialogParameters<MergeBranchDialog>
            {
                { x => x.RepositoryId, repository.Id },
                { x => x.Outcome, outcome }
            };
            var dialog = await DialogService.ShowAsync<MergeBranchDialog>("Merge Branch", parameters, options);
            await dialog.Result;
        }

        await AfterVcsDialogAsync(repository, outcome, "merge");
    }

    private Task ShowCommitChangesDialog() => RunVcsOperationAsync(CommitChangesAsync);

    /// <summary>Whether the commit is being prepared: the changed files formatted, the status read.</summary>
    private bool _preparingCommit;

    /// <summary>Which step of preparing the commit is running, for the progress dialog.</summary>
    private string _preparingCommitMessage = "";

    private static readonly DialogOptions PreparingCommitOptions =
        new() { CloseOnEscapeKey = false, BackdropClick = false, MaxWidth = MaxWidth.Small, FullWidth = true };

    private async Task CommitChangesAsync()
    {
        if (Repository == null)
            return;

        // The changed files are formatted before the dialog opens, so what is committed follows the
        // rules. On a large working copy that is a status query and a format, each tens of seconds,
        // and a snackbar was all there was to show for it - in a window the status query froze. A
        // progress dialog says which step it is on. The format re-reads the status itself when it
        // wrote anything; otherwise the answer it read is the dialog's too.
        _preparingCommitMessage = "Reading the working-copy status";
        _preparingCommit = true;
        StateHasChanged();
        try
        {
            var progress = new Progress<string>(message => _ = InvokeAsync(() =>
            {
                _preparingCommitMessage = message;
                StateHasChanged();
            }));
            await NavState.FormatChangedFilesForCommitAsync(Repository.Id, progress);
            await CheckForUncommittedChangesAsync();
        }
        finally
        {
            _preparingCommit = false;
            StateHasChanged();
        }

        var repository = Repository;
        var outcome = new VcsDialogOutcome();
        var parameters = new DialogParameters<CommitChangesDialog>
        {
            { x => x.RepositoryId, repository.Id },
            { x => x.Outcome, outcome }
        };
        var options = new DialogOptions { CloseOnEscapeKey = true, FullWidth = true };
        var dialog = await DialogService.ShowAsync<CommitChangesDialog>("Commit Changes", parameters, options);
        var result = await dialog.Result;

        if (result != null && !result.Canceled)
            Snackbar.Add("Changes committed successfully.", Severity.Success);

        // A commit changes no file content, only VCS status, so this is usually a status refresh.
        // Not when the working copy was out of date: the dialog updated it before committing, which
        // rewrites files, and that has to be reloaded whether or not the commit then went ahead (B296).
        await AfterVcsDialogAsync(repository, outcome, "commit");
    }

    private Task ShowRevertFilesDialog() => RunVcsOperationAsync(RevertFilesAsync);

    private async Task RevertFilesAsync()
    {
        if (Repository == null)
            return;

        var outcome = new VcsDialogOutcome();
        var parameters = new DialogParameters<RevertFilesDialog>
        {
            { x => x.RepositoryId, Repository.Id },
            { x => x.Outcome, outcome }
        };
        var options = new DialogOptions { CloseOnEscapeKey = true, FullWidth = true };

        // Suppress event-driven tree refreshes for the entire dialog lifetime.
        // RevertFilesAsync calls RefreshRepositoryAsync internally before the dialog
        // closes, firing multiple OnTreeDataChanged events. Without suppression those
        // events each replace TreeItems while MudTreeView is mid-load, causing the
        // "expand → briefly shows children → collapses" flicker.
        _suppressTreeRefresh = true;
        DialogResult? result;
        try
        {
            var dialog = await DialogService.ShowAsync<RevertFilesDialog>("Revert Files", parameters, options);
            result = await dialog.Result;
        }
        finally
        {
            _suppressTreeRefresh = false;
        }

        // Reloaded however the dialog closed. A revert that failed part way - svn stops at its first
        // error, having reverted the targets before it - has still changed files, and the dialog
        // stays open on the error until it is cancelled; reloading only on success left the graph
        // describing the text from before the revert.
        var succeeded = result != null && !result.Canceled;
        if (outcome.FilesTouched.Count > 0)
        {
            var revertedRelativePaths = outcome.FilesTouched;

            // Reload only the reverted files in the graph — avoids a full library reload for what may
            // be a single-file revert. One batch, as Refresh and the VCS pipeline reload: the files
            // are parsed in parallel, and a formerly-added file the revert deleted has its classes
            // removed. A file at a time, reverting 17,000 files parsed them one after another.
            var reloaded = RevertedFiles.ToReload(revertedRelativePaths, Repository.VcsRootPath);
            var hasMoChanges = reloaded.Count > 0;

            // Collect affected model IDs from the now-updated graph for model viewer refresh, and
            // for the analysis below: the classes now in the files, and the classes in other files
            // that a reverted package's imports or classes reach (B347, B387), which the reload
            // reports and the per-file loop threw away.
            var affectedModelIds = new HashSet<string>();

            // One tree announcement for the whole revert, not one per file (B293). Each announcement
            // costs every open tree a working-copy status query and a rebuild, and reverting a
            // reformatted library is thousands of files.
            if (hasMoChanges)
            {
                HashSet<string> reloadedIds;
                using (LibraryDataService.SuppressTreeDataChanged())
                    reloadedIds = await LibraryDataService.UpdateChangedFilesAsync(reloaded, Repository.VcsRootPath);

                // Only the ids still in the graph: a class the revert removed has nothing to analyse.
                affectedModelIds.UnionWith(reloadedIds.Where(id => LibraryDataService.CombinedGraph.GetNode<ModelNode>(id) is not null));

                foreach (var fullPath in reloaded.Where(p => p.EndsWith(".mo", StringComparison.OrdinalIgnoreCase)))
                {
                    var fileId = GraphBuilder.GenerateFileId(fullPath);
                    foreach (var model in LibraryDataService.CombinedGraph.GetModelsInFile(fileId))
                        affectedModelIds.Add(model.Id);
                }
            }

            await RefreshTreeThenChangesAsync();

            // Invalidate render cache and refresh model viewer with fresh graph content.
            if (!string.IsNullOrEmpty(NavState.ModelID) && affectedModelIds.Contains(NavState.ModelID))
            {
                NavState.ModelContentChanged(affectedModelIds.ToList());
                NavState.ChangeModelID(NavState.ModelID);
            }

            if (succeeded)
                Snackbar.Add("Files reverted successfully.", Severity.Success);
            StateHasChanged();

            if (hasMoChanges)
            {
                // Use VcsModelsChanged (analysis-only, no formatting) so the reverted files are
                // not immediately re-formatted back to a different state. The committed content
                // must be preserved exactly as-is.
                NavState.VcsModelsChanged(Repository.Id, affectedModelIds.ToList());
            }
            // else: only non-Modelica files were reverted — no analysis pipeline needed.
        }
    }

    private void ShowGitMenuDialog() {
        _showGitMenuDialog = !_showGitMenuDialog;
    }

    private Task RebaseBranch() => RunVcsOperationAsync(RebaseBranchAsync);

    private async Task RebaseBranchAsync()
    {
        _showGitMenuDialog = false;

        if (Repository == null)
            return;

        var repository = Repository;
        var outcome = new VcsDialogOutcome();
        var parameters = new DialogParameters<GitRebaseDialog>
        {
            { x => x.RepositoryId, repository.Id },
            { x => x.Outcome, outcome }
        };
        var options = new DialogOptions { CloseOnEscapeKey = true, FullWidth = true };
        var dialog = await DialogService.ShowAsync<GitRebaseDialog>("Rebase Branch", parameters, options);
        await dialog.Result;

        // However it closed: a rebase cancelled in its conflict phase has still rewritten the working
        // copy, and the outcome says so where a cancelled result cannot (B296).
        await AfterVcsDialogAsync(repository, outcome, "rebase");
    }

    private Task PushToRemote() => RunVcsOperationAsync(PushToRemoteAsync);

    private async Task PushToRemoteAsync()
    {
        _showGitMenuDialog = false;

        if (Repository == null)
            return;

        _isPushing = true;
        StateHasChanged();

        try
        {
            var result = await RepositoryService.PushAsync(Repository.Id);

            if (result.Success)
            {
                // Nothing to reload: a push sends commits and changes no file. This used to remove
                // and reload every library for it (B296).
                Snackbar.Add("Push successful.", Severity.Success);
                StateHasChanged();
            }
            else
            {
                var message = result.ErrorMessage ?? "Push failed.";
                Snackbar.Add($"Push failed: {message}", Severity.Error);
            }
        }
        finally
        {
            _isPushing = false;
            StateHasChanged();
        }
    }

    private async Task CreatePullRequest()
    {
        _showGitMenuDialog = false;

        if (Repository == null)
            return;

        var parameters = new DialogParameters<CreatePullRequestDialog>
        {
            { x => x.RepositoryId, Repository.Id }
        };
        var options = new DialogOptions { CloseOnEscapeKey = true, FullWidth = true };
        await DialogService.ShowAsync<CreatePullRequestDialog>("Create Pull Request", parameters, options);
    }
}
