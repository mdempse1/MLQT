# C# and Blazor Coding Guidelines

This document defines coding standards and best practices for C# and Blazor development in this project.

## Table of Contents

1. [Naming Conventions](#naming-conventions)
2. [Code Organization](#code-organization)
3. [C# Best Practices](#c-best-practices)
4. [Blazor Patterns](#blazor-patterns)
5. [Async/Await Patterns](#asyncawait-patterns)
6. [Error Handling](#error-handling)
7. [Dependency Injection](#dependency-injection)
8. [Null Safety](#null-safety)
9. [Comments and Documentation](#comments-and-documentation)
10. [Testing](#testing)
11. [Working a Defect](#working-a-defect)

---

## Naming Conventions

### General Rules

| Element | Convention | Example |
|---------|------------|---------|
| Classes | PascalCase | `LibraryDataService` |
| Interfaces | IPascalCase | `ILibraryDataService` |
| Methods | PascalCase | `GetModelById()` |
| Properties | PascalCase | `CurrentRevision` |
| Public fields | PascalCase | `MaxRetryCount` |
| Private fields | _camelCase | `_isLoading` |
| Local variables | camelCase | `modelNode` |
| Parameters | camelCase | `repositoryId` |
| Constants | PascalCase | `DefaultTimeout` |
| Enums | PascalCase (singular) | `RepositoryVcsType` |
| Enum values | PascalCase | `RepositoryVcsType.Git` |
| Events | PascalCase | `OnTreeDataChanged` |
| Delegates | PascalCase + Handler/Callback | `TreeChangedHandler` |

### Specific Guidelines

```csharp
// DO: Use meaningful, descriptive names
private readonly ILibraryDataService _libraryDataService;
public string CurrentBranch { get; set; }

// DON'T: Use abbreviations or single letters (except in loops/lambdas)
private readonly ILibraryDataService _lds;  // Bad
public string CurBr { get; set; }           // Bad

// DO: Use verbs for methods that perform actions
public async Task LoadLibraryAsync(string path) { }
public bool IsValidModel(ModelNode node) { }

// DO: Use nouns/adjectives for properties
public bool IsLoading { get; private set; }
public int ModelCount { get; }
```

### Boolean Naming

```csharp
// DO: Use Is, Has, Can, Should prefixes for booleans
public bool IsLoading { get; set; }
public bool HasChildren { get; }
public bool CanExpand { get; set; }
private bool _shouldRefresh;

// DON'T: Use negative names
public bool IsNotValid { get; }  // Bad - use IsValid and negate when needed
```

---

## Code Organization

### File Structure

Each file should contain a single type (class, interface, enum) with the same name as the file.

```
Project/
├── Interfaces/           # Interface definitions
│   └── IServiceName.cs
├── Services/             # Service implementations
│   └── ServiceName.cs
├── Models/               # Data models and DTOs
│   └── ModelName.cs
├── Extensions/           # Extension methods
│   └── StringExtensions.cs
└── Helpers/              # Static helper classes
    └── FileHelper.cs
```

### Class Organization

Order members within a class consistently:

```csharp
public class ExampleService : IExampleService, IDisposable
{
    // 1. Constants
    private const int DefaultTimeout = 30000;

    // 2. Static fields
    private static readonly object _staticLock = new();

    // 3. Instance fields (readonly first, then mutable)
    private readonly ILogger _logger;
    private readonly IRepository _repository;
    private bool _isInitialized;
    private string _currentState;

    // 4. Properties
    public bool IsInitialized => _isInitialized;
    public string CurrentState { get; private set; }

    // 5. Events
    public event Action? OnStateChanged;

    // 6. Constructors
    public ExampleService(ILogger logger, IRepository repository)
    {
        _logger = logger;
        _repository = repository;
    }

    // 7. Public methods
    public async Task InitializeAsync() { }

    // 8. Internal/Protected methods
    protected virtual void OnInitialized() { }

    // 9. Private methods
    private void UpdateState(string newState) { }

    // 10. Interface implementations (IDisposable, etc.)
    public void Dispose() { }
}
```

### Using Directives

Order using directives as follows:

```csharp
// System namespaces first
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Third-party namespaces
using Microsoft.Extensions.Logging;
using MudBlazor;

// Project namespaces
using MLQT.Shared.Models;
using MLQT.Services.Interfaces;
```

### Public API of the Assemblies Others Build On

`ModelicaParser`, `ModelicaGraph`, `RevisionControl`, `DymolaInterface`, `OpenModelicaInterface`,
`MLQT.Services` and `MLQT.UI.Theme` are built from source **outside this repository**, by other
projects, so a public type or member in them is something code we cannot see may depend on. For the
theme that includes what no analyzer sees: the CSS class names and `--mlqt-*` tokens its
stylesheets define are as much its public surface as its types, and are listed in
`MLQT.UI.Theme/PublicCss.txt`, which `ThemeCssContractTests` holds them to. Each one sets
`<TrackPublicApi>true</TrackPublicApi>`, and `Microsoft.CodeAnalysis.PublicApiAnalyzers` holds its
public surface to two files beside the project:

| File | Holds |
|------|-------|
| `PublicAPI.Shipped.txt` | The surface as of the last release, which consumers may already use |
| `PublicAPI.Unshipped.txt` | What has been added since. Empty right after a release |

- **Adding a public member** is RS0016 until it is listed in `PublicAPI.Unshipped.txt`. Use the IDE's
  fix for the diagnostic, or write every missing line at once:

  ```bash
  dotnet format analyzers ModelicaGraph/ModelicaGraph.csproj --diagnostics RS0016 --severity info --include-generated
  ```

  `--include-generated` matters for `ModelicaParser`: a change to `modelica.g4` changes the generated
  parser, which is public too.
- **Removing or changing one** is RS0017: its line no longer matches anything. Delete the line, and
  remember that you have broken someone's build. Prefer adding the new shape beside the old one and
  marking the old one `[Obsolete]` for a release.
- **Ask whether it needs to be public at all** before listing it. `internal` plus the project's
  existing `InternalsVisibleTo` is enough for this repository's own tests, and every line not in
  these files is one nobody outside can come to depend on.
- **At a release**, move `PublicAPI.Unshipped.txt`'s lines into `PublicAPI.Shipped.txt`.

The ANTLR-generated parser has no nullable annotations, so its lines carry a leading `~` (oblivious)
and `ModelicaParser/.editorconfig` turns off RS0041 for those generated files only.

### Names That Must Survive Obfuscation

The MCP stack — the assemblies above other than `MLQT.UI.Theme`, and `MLQT.McpServer` — ships inside a product protected by
an obfuscator at its strongest settings, which renames **every** type, member and parameter, public
ones included, and **can delete an enum's members from metadata altogether** (B502). So in those
seven assemblies, nothing a file, a client or a native library
reads may take its form from a .NET name at run time, and nothing may ask an enum about itself.
`nameof` is fine: it is a literal by the time the compiler is done. What is not:

- **JSON written to a file or sent to a client goes through a compiled contract**:
  `ModelicaGraphJson.Contracts`, `MlqtServicesJson` or the MCP server's `McpServerJson`. The source
  generator fixes every name and constructor call at build time. A new persisted or wire type is added
  to its context, and a `JsonContractAssert.MatchesReflection` test (TestSupport) holds it to the names
  reflection gives — so adding it changes no byte. Never pass such a type to `JsonSerializer` without
  those options: by reflection, an obfuscated type can serialize as `{}`, its properties gone rather
  than renamed, and since unknown properties are ignored on reading, nothing fails either way.
- **No anonymous object is serialized.** Its names are reflected and its type cannot be listed in a
  contract; write a record. `ObfuscationReadinessTests` fails on any `new {` in the seven assemblies.
- **An enum is never written as text with `ToString()` or interpolation.** Map it explicitly — a
  switch (`RuleSeverityText`, and `RuleSeverityJsonConverter` for files; `WireNames` in the MCP
  server) — with a test that every member is covered. Under deletion `ToString()` gives a number.
- **An enum's metadata is never read**: no `Enum.GetValues`, `GetNames`, `GetName`, `IsDefined`,
  `Parse` or `TryParse`, and no reflection-based string-enum converter (`JsonStringEnumConverter`,
  which builds its names that way). With the members deleted they return nothing, and an array sized
  from `GetValues` has length zero. List the members where you need them and size anything from that
  list (`DeclarationKinds.Order`). A test may use them: it runs on the plain build. Every test does,
  which is why `EnumMetadataPolicyTests` holds the rule over the source instead.
- **No `GetType().Name` or `typeof(T).Name`** in anything stored, sent, compared or used as a key —
  spell the name. In a message or a log line it is only harder to read, which the consumer's mapping
  file decodes.
- **A P/Invoke names its `EntryPoint`**, or renaming the method changes what is looked up.
- **An MCP tool class carries `[Obfuscation]`**, because the SDK takes each argument's name from the
  C# parameter and nothing in code can pin it. `ObfuscationReadinessTests` holds all of them. Whether
  the attribute is honoured is the consumer's setting, not ours — an obfuscator may ignore it unless a
  declarative-protection option is on, and say nothing — so `ToolParameterCheck` also refuses to
  start a server whose tool parameters have been renamed, saying what to change.

The tests run on the plain build. The proof is an obfuscated one: `build/obfuscation/mcp_session.py`
calls every MCP tool against a server, and an obfuscated build's transcript must match the plain
build's. A consumer protects the stack at its strongest settings before shipping, outside this
repository; the comparison is theirs to run. Judge a protected build by running it, never by
inspecting it: its metadata on disk can be emptied and scrambled and restored as it loads.

---

## C# Best Practices

### Expression-Bodied Members

Use expression bodies for simple, single-expression members:

```csharp
// DO: Use expression bodies for simple getters
public string FullName => $"{FirstName} {LastName}";
public bool IsEmpty => _items.Count == 0;

// DO: Use expression bodies for simple methods
public override string ToString() => Name;

// DON'T: Use expression bodies for complex logic
public string GetStatus() => _isLoading ? "Loading" : _hasError ? "Error" : _items.Any() ? "Ready" : "Empty";  // Bad - too complex
```

### Object and Collection Initialization

```csharp
// DO: Use object initializers
var node = new ModelNode
{
    Id = "model1",
    Name = "MyModel",
    IsExpanded = true
};

// DO: Use collection initializers
var list = new List<string> { "item1", "item2", "item3" };
var dict = new Dictionary<string, int>
{
    ["key1"] = 1,
    ["key2"] = 2
};

// DO: Use target-typed new
private readonly List<string> _items = new();
ModelNode node = new() { Name = "Test" };
```

### Pattern Matching

```csharp
// DO: Use pattern matching for type checks
if (node is ModelNode modelNode)
{
    ProcessModel(modelNode);
}

// DO: Use switch expressions
var icon = classType switch
{
    "function" => Icons.Material.Filled.Functions,
    "block" => Icons.Material.Filled.ViewModule,
    "package" => Icons.Material.Filled.FolderOpen,
    _ => Icons.Material.Filled.ModelTraining
};

// DO: Use property patterns
if (repository is { VcsType: RepositoryVcsType.Git, CurrentBranch: not null })
{
    // Handle Git repository with a branch
}
```

### LINQ Guidelines

```csharp
// DO: Use method syntax for simple queries
var activeModels = models.Where(m => m.IsActive).ToList();

// DO: Use query syntax for complex joins
var result = from model in models
             join file in files on model.FileId equals file.Id
             where model.IsActive
             select new { model.Name, file.Path };

// DO: Use meaningful names in lambdas for complex expressions
var grouped = models
    .Where(model => model.IsValid)
    .GroupBy(model => model.Category)
    .Select(group => new { Category = group.Key, Count = group.Count() });

// DON'T: Chain too many operations without intermediate variables
var result = items.Where(x => x.IsValid).Select(x => x.Name).OrderBy(x => x).Take(10).ToList();  // Consider breaking up

// DO: Break up long chains
var validItems = items.Where(item => item.IsValid);
var sortedNames = validItems
    .Select(item => item.Name)
    .OrderBy(name => name)
    .Take(10)
    .ToList();
```

### String Handling

```csharp
// DO: Use string interpolation
var message = $"Processing model: {modelName} in {fileName}";

// DO: Use StringBuilder for multiple concatenations in loops
var builder = new StringBuilder();
foreach (var item in items)
{
    builder.AppendLine(item.Name);
}

// DO: Use string.IsNullOrEmpty or string.IsNullOrWhiteSpace
if (!string.IsNullOrEmpty(path))
{
    // Process path
}

// DO: Use verbatim strings for paths
var path = @"C:\Projects\MLQT";

// DO: Use raw string literals for multi-line content (C# 11+)
var json = """
    {
        "name": "value",
        "count": 42
    }
    """;
```

---

## Blazor Patterns

### Code-Behind Files vs `@code` Blocks

**Put component logic in a code-behind file (`Foo.razor` + `Foo.razor.cs` with
`public partial class Foo`). Use an inline `@code { }` block only when there is no logic worth
testing.** This is the default for every component in `MLQT.Shared`.

**Why.** A partial class in a plain `.cs` file is an ordinary C# type: a test can construct it, set
its `[Inject]` properties and `[Parameter]` values, and call an event handler as a method — no
renderer, no bUnit, no JS interop stand-in, no MudBlazor provider tree. Logic inside `@code { }` can
only be reached by rendering the component and driving the UI, which is why `MLQT.Shared` went its
first years with no tests at all while every other assembly is gated at 80%. It also matters for the
coverage gate: `build/check-coverage.ps1` measures lines in `.cs` files and ignores lines mapped back
to `.razor` markup, so logic in a code-behind file is gated and logic in an `@code` block is not.

**Use a code-behind file when the component has any of:**

- Event handlers with branching, validation, or error handling — anything beyond a one-line
  `EventCallback` invocation or `NavState.ChangeModelID(id)` call.
- Data transformation: filtering, sorting, grouping, mapping graph nodes to `TreeItemData<T>`,
  formatting findings for display.
- Lifecycle work beyond a single `await Service.LoadAsync()` — multi-step loads, cancellation,
  conditional initialisation, `OnAfterRenderAsync(firstRender)` bootstrapping.
- Subscriptions to `AppState` or service events (which also means `IDisposable` and an unsubscribe —
  see [Event Handling](#event-handling-and-statehaschanged); `SharedUiConventionTests` checks the pair).
- State-machine behaviour, computed properties, or non-trivial reactivity in `OnParametersSet` /
  `ShouldRender`.
- Anything you would feel uncomfortable shipping without a test.

**An inline `@code { }` block is acceptable when the component is a thin display surface:**

- Pure markup driven by `[Parameter]` values, with no behaviour — `RuleSeverityRow`,
  `CurrentModelDisplay`.
- One or two short handlers that only invoke an `EventCallback` or close a dialog —
  `ConfirmDeleteProjectDialog`, `ErrorDialog`.
- Layout shells and cascading-value relays.

A component may keep a small `@code { }` block alongside a code-behind file for genuinely view-local
helpers (a `RenderFragment`, a display-string expression used once in the markup) — but if it has
a body with an `if`, an `await`, or a loop, it belongs in the `.razor.cs`.

**Business logic does not belong in either.** Code-behind is the home for *component* logic — view
state, event wiring, mapping a service result onto what the markup renders. Work that would run the
same way with no UI attached (the analysis pipeline, formatting, VCS reaction, metrics computation)
goes into `MLQT.Services` behind an interface, per
[Adding New Features](CLAUDE.md) — the code-behind then calls it. Moving a 200-line method from
`@code` into `.razor.cs` and stopping there swaps one wrong home for a slightly better one.

**Code-behind conventions:**

```csharp
// Components/FindingsList.razor.cs
using Microsoft.AspNetCore.Components;
using MLQT.Services.Interfaces;
using MLQT.Shared.Models;

namespace MLQT.Shared.Components;

public partial class FindingsList : IDisposable
{
    // 1. Parameters
    [Parameter] public string RepositoryId { get; set; } = string.Empty;
    [Parameter] public EventCallback<LogMessage> OnFindingSelected { get; set; }

    // 2. Injected services — properties, not fields, so a test can set them
    [Inject] private ICodeReviewService CodeReviewService { get; set; } = null!;
    [Inject] private AppState NavState { get; set; } = null!;

    // 3. Component state
    private List<LogMessage> _findings = [];
    private bool _isLoading;

    // 4. Lifecycle
    protected override void OnInitialized()
    {
        NavState.OnChangeModel += OnModelChanged;
    }

    // 5. Event handlers and private methods — the testable surface
    private void OnModelChanged() => _findings = FilterForCurrentModel();

    internal List<LogMessage> FilterForCurrentModel() => /* ... */;

    // 6. Cleanup
    public void Dispose() => NavState.OnChangeModel -= OnModelChanged;
}
```

The `.razor` file then holds the `@page`/`@using` directives and markup, and nothing else.

- **Namespace matches the folder** — `MLQT.Shared.Components`, `MLQT.Shared.Pages`,
  `MLQT.Shared.Dialogs`, `MLQT.Shared.Layout` — because that is the namespace the Razor compiler
  generates for the other half of the partial. Get it wrong and the error ("partial declarations must
  be in the same namespace") is clear, but only at build time.
- **Inject with `[Inject]` properties, not `@inject` directives.** `@inject` generates the property
  in the `.razor.g.cs` half, where a test cannot set it. The `null!` initialiser suppresses CS8618;
  DI populates the property before any user code runs.
- **Mark the testable surface `internal`, not `private`,** where a test needs to call it directly,
  and add `[assembly: InternalsVisibleTo("MLQT.Shared.Tests")]`. Reflection works too but reads
  badly and breaks silently on a rename.
- **`_camelCase` private fields, as everywhere else** — the naming rules above apply unchanged.

**Migrating an existing component.** Move members across verbatim in one commit — no renames, no
signature changes, no "while I'm here" fixes — so the diff reads as a move and the reviewer can see
it is behaviour-neutral. Convert `@inject` to `[Inject]` in the same commit (mechanical). Add the
tests in a *separate* commit. Any real fix the move uncovers is a third commit with its own reason.

### Component Structure

A component with logic is two files. The `.razor` is markup:

```razor
@* 1. Route and using directives — no @inject; see above *@
@using MudBlazor

@* 2. Interface declarations that the markup needs *@
@implements IDisposable

@* 3. Markup only *@
<div class="component-container">
    @if (_isLoading)
    {
        <MudProgressCircular Indeterminate="true" Size="Size.Small" />
    }
    else
    {
        <MudText Typo="Typo.body1">@_data</MudText>
    }
</div>
```

The `.razor.cs` is the code, in a fixed member order:

```csharp
using Microsoft.AspNetCore.Components;
using MLQT.Services.Interfaces;

namespace MLQT.Shared.Components;

public partial class ModelSummary : IDisposable
{
    // 1. Parameters
    [Parameter] public string ModelId { get; set; } = string.Empty;
    [Parameter] public EventCallback<string> OnModelSelected { get; set; }

    // 2. Injected services
    [Inject] private ILibraryDataService LibraryDataService { get; set; } = null!;

    // 3. Private fields
    private bool _isLoading;
    private string _data = string.Empty;

    // 4. Lifecycle methods
    protected override async Task OnInitializedAsync() => await LoadDataAsync();

    // 5. Event handlers
    private async Task HandleClick() => await OnModelSelected.InvokeAsync(ModelId);

    // 6. Private methods
    private async Task LoadDataAsync()
    {
        _isLoading = true;
        try
        {
            _data = await LibraryDataService.GetDataAsync(ModelId);
        }
        finally
        {
            _isLoading = false;
        }
    }

    // 7. Cleanup
    public void Dispose()
    {
        // Unsubscribe from every event subscribed above
    }
}
```

A component with **no** logic — a display surface driven by its parameters — is one `.razor` file
with a short `@code { }` block, and needs no code-behind.

### Event Handling and StateHasChanged

```csharp
// DO: Use InvokeAsync for event handlers that modify state from external events
// When only calling StateHasChanged, use the method group form (shorter, no closure allocation)
private async void OnExternalEvent()
{
    await InvokeAsync(StateHasChanged);
}

// DO: Use the lambda form only when setting state AND calling StateHasChanged together
private async void OnExternalEventWithData()
{
    await InvokeAsync(() =>
    {
        _data = "Updated";
        StateHasChanged();
    });
}

// DO: Avoid calling StateHasChanged after awaited operations in event handlers
// (Blazor calls it automatically)
private async Task HandleButtonClick()
{
    _isLoading = true;
    StateHasChanged();  // Needed to show loading state immediately

    await LoadDataAsync();

    _isLoading = false;
    // StateHasChanged() not needed here - Blazor calls it after the handler
}

// DON'T: Call StateHasChanged unnecessarily
private void UpdateValue(string value)
{
    _value = value;
    StateHasChanged();  // Not needed - Blazor handles this for UI events
}
```

### Component Communication

```csharp
// Parent to Child: Use Parameters
[Parameter]
public string Title { get; set; } = string.Empty;

// Child to Parent: Use EventCallback
[Parameter]
public EventCallback<ModelNode> OnModelSelected { get; set; }

private async Task SelectModel(ModelNode model)
{
    await OnModelSelected.InvokeAsync(model);
}

// Cascading Values: Use for deeply nested components
// In parent:
<CascadingValue Value="@_theme">
    <ChildComponent />
</CascadingValue>

// In child:
[CascadingParameter]
public Theme? CurrentTheme { get; set; }
```

### Two-Way Binding

```csharp
// DO: Implement proper two-way binding pattern
[Parameter]
public string Value { get; set; } = string.Empty;

[Parameter]
public EventCallback<string> ValueChanged { get; set; }

private async Task UpdateValue(string newValue)
{
    Value = newValue;
    await ValueChanged.InvokeAsync(newValue);
}
```

---

## Async/Await Patterns

### Method Naming

```csharp
// DO: Suffix async methods with Async
public async Task<Model> GetModelAsync(string id) { }
public async Task SaveChangesAsync() { }

// EXCEPTION: Event handlers and lifecycle methods
protected override async Task OnInitializedAsync() { }  // Framework convention
private async void OnButtonClick() { }  // Event handler
```

### Async Best Practices

```csharp
// DO: Use async/await all the way down
public async Task ProcessAsync()
{
    var data = await GetDataAsync();
    await SaveDataAsync(data);
}

// DON'T: Block on async code
public void Process()
{
    var data = GetDataAsync().Result;  // Bad - can cause deadlocks
    SaveDataAsync(data).Wait();        // Bad
}

// DO: Use ConfigureAwait(false) in library code (not UI code)
public async Task<string> GetDataAsync()
{
    var result = await _httpClient.GetStringAsync(url).ConfigureAwait(false);
    return result;
}

// DO: Use ValueTask for methods that often complete synchronously
public ValueTask<int> GetCachedValueAsync(string key)
{
    if (_cache.TryGetValue(key, out var value))
    {
        return ValueTask.FromResult(value);
    }
    return new ValueTask<int>(LoadValueAsync(key));
}

// DO: Cancel long-running operations
public async Task LoadDataAsync(CancellationToken cancellationToken = default)
{
    await foreach (var item in GetItemsAsync(cancellationToken))
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProcessItem(item);
    }
}
```

### Parallel Operations

```csharp
// DO: Use Task.WhenAll for independent operations
var task1 = LoadModelsAsync();
var task2 = LoadFilesAsync();
var task3 = LoadSettingsAsync();
await Task.WhenAll(task1, task2, task3);

// DO: Use Parallel.ForEachAsync for CPU-bound parallel work with async
await Parallel.ForEachAsync(items, async (item, ct) =>
{
    await ProcessItemAsync(item, ct);
});
```

---

## Error Handling

### Exception Guidelines

```csharp
// DO: Catch specific exceptions
try
{
    await File.ReadAllTextAsync(path);
}
catch (FileNotFoundException ex)
{
    _logger.LogWarning(ex, "File not found: {Path}", path);
    return null;
}
catch (UnauthorizedAccessException ex)
{
    _logger.LogError(ex, "Access denied: {Path}", path);
    throw;
}

// DON'T: Catch generic Exception unless re-throwing
catch (Exception ex)
{
    // Log and swallow - usually bad
}

// DO: Use exception filters when appropriate
catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
{
    return null;
}

// DO: Throw meaningful exceptions
public void SetModel(ModelNode? model)
{
    ArgumentNullException.ThrowIfNull(model);
    // or for older C#: if (model == null) throw new ArgumentNullException(nameof(model));
}
```

### Result Pattern (Alternative to Exceptions)

```csharp
// DO: Use result types for expected failures
public record OperationResult(bool Success, string? ErrorMessage = null);

public record OperationResult<T>(bool Success, T? Value, string? ErrorMessage = null)
{
    public static OperationResult<T> Ok(T value) => new(true, value);
    public static OperationResult<T> Fail(string error) => new(false, default, error);
}

// Usage
public async Task<OperationResult<Model>> TryLoadModelAsync(string path)
{
    if (!File.Exists(path))
    {
        return OperationResult<Model>.Fail($"File not found: {path}");
    }

    var model = await ParseModelAsync(path);
    return OperationResult<Model>.Ok(model);
}
```

---

## Dependency Injection

### Registration

```csharp
// DO: Register services with appropriate lifetimes
services.AddSingleton<ISettingsService, SettingsService>();     // Shared state
services.AddScoped<IUserService, UserService>();                 // Per-request/circuit
services.AddTransient<IModelValidator, ModelValidator>();        // Stateless

// DO: Use interfaces for testability
services.AddSingleton<ILibraryDataService, LibraryDataService>();

// DON'T: Register concrete types directly (harder to test)
services.AddSingleton<LibraryDataService>();  // Avoid
```

### Constructor Injection

```csharp
// DO: Use constructor injection
public class LibraryDataService : ILibraryDataService
{
    private readonly ILogger<LibraryDataService> _logger;
    private readonly IFileService _fileService;

    public LibraryDataService(
        ILogger<LibraryDataService> logger,
        IFileService fileService)
    {
        _logger = logger;
        _fileService = fileService;
    }
}

// DON'T: Use service locator pattern
public class BadService
{
    private readonly IServiceProvider _serviceProvider;

    public void DoWork()
    {
        var service = _serviceProvider.GetService<IOtherService>();  // Avoid
    }
}
```

---

## Null Safety

### Nullable Reference Types

```csharp
// DO: Enable nullable reference types
#nullable enable

// DO: Be explicit about nullability
public string Name { get; set; } = string.Empty;  // Non-null with default
public string? Description { get; set; }           // Explicitly nullable

// DO: Use null-conditional and null-coalescing operators
var name = model?.Name ?? "Unknown";
var count = items?.Count ?? 0;

// DO: Use pattern matching for null checks
if (model is { Name: not null } validModel)
{
    ProcessModel(validModel);
}

// DO: Guard against null parameters
public void ProcessModel(ModelNode model)
{
    ArgumentNullException.ThrowIfNull(model);
    // Process
}
```

### Avoiding Null

```csharp
// DO: Return empty collections instead of null
public IReadOnlyList<ModelNode> GetModels()
{
    if (!_isInitialized)
    {
        return Array.Empty<ModelNode>();  // Not null
    }
    return _models.AsReadOnly();
}

// DO: Use TryGet pattern
public bool TryGetModel(string id, [NotNullWhen(true)] out ModelNode? model)
{
    return _models.TryGetValue(id, out model);
}
```

### Capturing Return Values as Null Proofs

When a method both sets a nullable property as a side effect AND returns that value, capture the return value and use it directly rather than re-accessing the nullable property. This gives the compiler the proof of non-nullability it needs without suppression operators.

```csharp
// DON'T: Discard the return value and re-access the nullable property
if (_model.EnsureParsed() == null)
    return;
// _model.ParsedCode is still typed as nullable here — compiler warns on use
visitor.Visit(_model.ParsedCode);  // CS8604: Possible null reference argument

// DO: Capture the return value and use it directly
var parsedCode = _model.EnsureParsed();
if (parsedCode == null)
    return;
// parsedCode is proved non-null — no warning
visitor.Visit(parsedCode);
```

This pattern avoids both compiler warnings and the null-forgiving operator (`!`), which silences warnings without adding any safety.

---

## Comments and Documentation

### XML Documentation

```csharp
/// <summary>
/// Loads a Modelica library from the specified path.
/// </summary>
/// <param name="path">The absolute path to the library root directory.</param>
/// <param name="cancellationToken">Token to cancel the operation.</param>
/// <returns>The loaded library, or null if loading failed.</returns>
/// <exception cref="ArgumentNullException">Thrown when path is null.</exception>
/// <exception cref="DirectoryNotFoundException">Thrown when the directory does not exist.</exception>
public async Task<LoadedLibrary?> LoadLibraryAsync(
    string path,
    CancellationToken cancellationToken = default)
{
    // Implementation
}
```

### Code Comments

```csharp
// DO: Explain WHY, not WHAT
// Cache the parsed result to avoid re-parsing on every access
private readonly Dictionary<string, ParseResult> _parseCache = new();

// DON'T: State the obvious
// Increment counter
counter++;  // Bad comment

// DO: Use TODO comments with context
// TODO: Replace with batch operation when API supports it (see issue #123)
foreach (var item in items)
{
    await SaveItemAsync(item);
}

// DO: Mark temporary code or workarounds
// HACK: Workaround for MudBlazor issue #4567 - remove when fixed
```

---

## Testing

### Test Naming

```csharp
// DO: Use descriptive test names that explain the scenario
[Fact]
public async Task GetModelById_WithValidId_ReturnsModel()
{
    // Arrange, Act, Assert
}

[Fact]
public async Task GetModelById_WithInvalidId_ReturnsNull()
{
    // Arrange, Act, Assert
}

[Fact]
public async Task SaveModel_WhenFileSystemFails_ThrowsIOException()
{
    // Arrange, Act, Assert
}
```

### Test Structure

```csharp
[Fact]
public async Task ProcessModels_WithMultipleModels_ProcessesAllInOrder()
{
    // Arrange
    var mockService = new Mock<IFileService>();
    var sut = new ModelProcessor(mockService.Object);
    var models = new[] { CreateModel("A"), CreateModel("B") };

    // Act
    var result = await sut.ProcessModelsAsync(models);

    // Assert
    Assert.Equal(2, result.ProcessedCount);
    Assert.True(result.Success);
}

// DO: Use helper methods for test data
private static ModelNode CreateModel(string name) => new()
{
    Id = Guid.NewGuid().ToString(),
    Name = name
};
```

### A test is not finished until you have watched it fail

**Verify by mutation, not by going green.** Put the defect in — or take the fix out — and watch the
named test fail. A passing test is not evidence about the code until it has been evidence about
itself. This is the single most expensive lesson in the repository's history, and every example
below is a real test that passed while proving nothing:

- A property test that proves a diff script *valid* passes happily on a non-minimal one.
- Two browser journeys passed vacuously on first write: one against a fixture that was already
  canonically formatted, one against a rule that ships switched off.
- A convention sweep enumerated `*.razor`; when the logic moved to `.razor.cs` it ran over markup
  with no code in it and every check passed.
- A guard opened with `if (source is null) return;`, so anywhere the source was not present it
  returned silently — counted as coverage, capable of nothing.
- A test asserted the *shape* of a path and never whether that shape opens the file it names.
- A bUnit test found an element in one render and clicked it in the next; it failed only on a
  slower runner.

```csharp
// DON'T: a guard that can quietly do nothing
[Fact]
public void EveryRuleIsDocumented()
{
    var docs = FindDocumentation();
    if (docs is null) return;          // runs nowhere, passes everywhere
    ...
}

// DO: refuse to be vacuous, and say why in the comment
[Fact]
public void EveryRuleIsDocumented()
{
    // A silent no-op here would reintroduce exactly the failure this test exists to prevent.
    var docs = FindDocumentation()
        ?? throw new InvalidOperationException("documentation folder not found from " + AppContext.BaseDirectory);
    ...
}
```

**Write the positive control beside the guard.** A test that asserts "with the exclusion applied,
nothing is reported" is satisfied by a fixture that reports nothing either way. Assert the fixture
*does* report without the exclusion, in the same file, or the pair rots into two empty sets matching.

**Hold two lists together in both directions.** "Everything measured is built" and "everything built
is measured" are different assertions and a defect hides in whichever one you left out.

### Four ways a test is written that cannot fail

Phase 1 found six tests that asserted something they could not see, every one by accident, and four
of them were written by whoever had just made the fix: writing the test after the change makes it
easy to assert the behaviour you just built rather than the one that was missing. **A test that
cannot fail is worse than no test, because it is counted.** They came in three shapes, a fourth has
been found since, and each needs a different defence:

- **A conditional assertion** — `if (placeholder != null) { assert }`. The excused branch is usually
  the defect: the placeholder test for unparseable files carried a comment saying that producing
  nothing "is still acceptable", and producing nothing *was* the bug (B201). The same shape hid in
  `if (service.IsRunning)` around the second call of a "does not start again" test, closing on
  `callCount >= 1`. Suspect every `if` wrapped around an assertion.
- **An expectation copied from the current behaviour.** `ExtractLoadResource_WithConcatenation_NotSupported`
  asserted two resources from a concatenation — the defect, pinned — while its own name said it was
  not supported. When a test fails after a fix, decide which of the two is wrong before changing
  either; sometimes it is the test (a truncated class the parser salvages *should* keep its node).
- **Reading state the defect duplicates.** B211 made two resource nodes for one file, one broken and
  one fine, so a test that fetched "the" node by name got whichever came first and passed either way.
  **Assert the count, not the contents**, whenever the failure mode is a duplicate rather than a
  wrong value.
- **A method that falls back to a safe answer when it fails.** `ModelicaTokenClassifier.Highlight`
  catches any exception and returns `Plain(source)` — the source untagged, which passes a round-trip
  test perfectly, so a fault that made the emit loop throw passed over 8,367 files as easily as over
  eight (B234). Test the path with no catch around it, assert the thing the fallback cannot produce
  (here, that the output is *tagged*), and keep a control showing the fallback passes the weaker
  assertion, so the stronger one is not later removed as redundant.

Two signals worth treating as defect reports rather than noise:

- **A coverage figure that moves between identical runs.** `StartCheckingAsync`'s early return was
  covered about one run in four because the test only reached it when a race went one way. Baselining
  the low value would have buried a test that never checked what it was named for.
- **A number that can only go one way.** "100% of annotations hidden" is trivially achieved by
  destroying the text; the second number beside it — how many files still parse afterwards — is what
  found 3,199 of 8,367 files broken by the elision (B233). Give every such measurement a partner that
  can move the other way.

### Guard tests: a stated rule that nothing enforces is not a rule

The recurring defect shape here is a promise made in a document, a rule id, or a comment, which no
test holds anyone to — and which is then quietly broken by an ordinary correct-looking change. When
you write such a promise, write the test in the same commit.

- A rule id implies another surface honours it → a test over the catalogue.
- A setting is documented → a test that the name exists in the app.
- A script or workflow must stay in step with a list → read it as text and compare.
- A sweep you found a defect with is worth running twice → make it a test.

Name the likely cause in the failure message. The count alone rarely tells the next person what to
change:

```csharp
Assert.True(problems.Count == 0,
    $"line {row}: {actual} cell separators, header has {expected}"
    + " — an unescaped '|' in a cell splits it, even inside backticks; write it as \\|");
```

### Cross-platform tests assert behaviour, not strings

Path handling is the repeated offender: eighteen tests once assumed Windows paths while the code
under test did not. Build paths through the shared `TestPaths` helper rather than with literals, and
where a test genuinely cannot be expressed the same way on both platforms, branch and **say why** in
a comment. Assert that a path *resolves* — that `Path.Combine(root, relative)` reaches the file —
rather than that it looks a particular way.

**Do not write test source through a shell heredoc.** It turns backslashes into escapes silently,
and the failure is invisible in exactly the cases where the result still compiles.

**`FileShare.None` blocks a read on both platforms and a delete on only one.** .NET implements it on
Unix as an advisory lock other .NET `FileStream`s honour, so holding a file open is a portable way to
make a *read* fail — but `unlink` ignores advisory locks, so on Linux the delete simply succeeds
(B255). To make `File.Delete` fail everywhere, put a directory where the file should be.

### A test that writes proves where it is writing

A test that does VCS or file work builds its repository under `Path.GetTempPath()` and **asserts that
the path it is about to use is still under it before every call** that names it — not merely by being
correct. Under `run-mutation.ps1`, a path in the code under test mutated to `""` sent git to the
process working directory, which is the MLQT checkout, and the run created branches in it, committed
to them and discarded every uncommitted change (B224). `RepositoryServiceTests.SandboxedId` is the
pattern: route reads through it as well as writes, because a read that has strayed is the warning
that the next write will.

### A growth test counts work, it does not time it

A test that a parse does not grow quadratically must not compare two stopwatch readings. Under a
full parallel run the timing is noise: the parser's timed growth tests failed about one run in three
while the same parse measured linear on its own (B459). Use `ParseGrowth.AssertLinear` in
`ModelicaParser.Tests`, which counts the tokens ANTLR looks ahead over with its profiler — exact, and
the same on every machine — and watch it fail against the quadratic grammar it is meant to catch.
The same holds outside the parser: `GraphNodeRemovalTests` counts `DirectedGraph.EdgeSetScans`, the
passes over every edge set that batched removal exists to take once (B461). Where there is nothing to
count and the only bound is wall-clock, drop the bound and keep the functional assertions.

---

## Working a Defect

Distilled from phase 1 (release feedback, 2026-09-17 to 2026-09-24), where more than a dozen items
turned out to have a different cause from the one their backlog row named. The rules below are the
ones that would have saved the most time.

### Establish the mechanism before fixing

- **An item's stated cause is a lead, not a finding.** B169's row blamed prefix matching; the cause
  was library names not being unique. B185, B195 and B236 each described a mechanism that was not
  there, and in every case **running the code** found it where reading did not.
- **A fix that reproduces means the mechanism was never established**, not that another edge case
  remains. B192 was reported fixed after two genuine faults on its path were removed; the
  repositories were arriving through a call whose comment described reading a list and whose body
  opened working copies. **A call whose comment describes less than it does is worth reading the
  body of.** One cause that explains every reported symptom is what having the mechanism looks like.
- **When an item names a screen rather than a symbol, say which screen you took it to mean** before
  building. B194 was implemented, tested and mutation-checked against the wrong dialog; no
  verification can reach an assumption about the target.
- **Verify on a sample known to contain the failing case.** B169's first fix was checked against 38
  real resources, all of them same-library, and looked complete because the measurement agreed with
  it.
- **Ask whether it is reachable.** A stack trace says where something failed, not whether a user can
  get there — B271 was a test-host artefact the single-circuit desktop host cannot produce.

### Measure before changing performance

The profiling recipe is in the `test-tooling` skill (§"Where is the time actually going?"); these are the ways the
measurement itself went wrong.

- **No performance change without a before-and-after number**, from the log or from
  `mlqt check --timings`, with the library and the build it came from.
- **Vary one thing.** B185's first measurement changed the annotations and a block of comments
  together and blamed the annotations; the comments were the whole cost (B235).
- **Check what the run actually did before trusting what it took.** A 244 s "regression" against a
  steady series of 74–95 s was a different operation — the combined analysis path — and was in fact
  the faster one (B190, B257). A consistent series is exactly what makes an outlier persuasive.
- **An intermittent cost that tracks an idle period is a throttle or a cache**, not the work in
  front of you (B253: a throttle's leading edge ran synchronously on whoever raised the event).
- **A per-render cost is invisible where it is added** and expensive where it is measured. Anything
  on a component's render path pays per render, and a check can raise thousands of renders (B190,
  B247).

### A change to what the renderer writes is judged over a whole library

`ModelicaRenderer`, the trimmer and the grammar feed every surface, so a change to their output is
judged by running it over a real library before and after — files written, findings, the
classifier's round trip — not by reading the diff. Every such item in phase 1 (B216, B236, B245,
B252, B235) found something reading had not, and the figure that matters is the comparison with
itself across the change rather than any absolute count.

---

## Summary Checklist

Before committing code, verify:

- [ ] Naming follows conventions (PascalCase for public, _camelCase for private fields)
- [ ] Async methods are suffixed with Async (except event handlers)
- [ ] No blocking calls on async code (.Result, .Wait())
- [ ] Proper null handling with nullable reference types — zero CS8604/CS8602/CS8600 warnings
- [ ] No use of null-forgiving operator (`!`) to suppress warnings — fix the root cause instead
- [ ] XML documentation on public APIs
- [ ] Specific exception types caught (not generic Exception)
- [ ] Services registered with appropriate lifetimes
- [ ] Component logic lives in a `.razor.cs` code-behind partial, not an `@code { }` block (see Blazor Patterns § Code-Behind Files vs `@code` Blocks)
- [ ] Services in a component with a code-behind are injected via `[Inject]` properties, not `@inject`
- [ ] Logic that would run the same way with no UI attached is in `MLQT.Services`, not in the component at all
- [ ] Blazor components properly dispose of event subscriptions
- [ ] StateHasChanged used correctly (with InvokeAsync when needed)
- [ ] No unnecessary StateHasChanged calls after awaited operations
- [ ] Every new test was watched failing against the defect it claims to catch
- [ ] No test can pass vacuously — guards refuse to no-op, exclusion tests have a positive control
- [ ] A rule stated in a document or implied by a rule id has a test holding the code to it
- [ ] Paths in tests come from the shared helper, not from Windows-shaped literals
- [ ] No assertion sits inside an `if`; a duplicate-shaped defect is asserted by count
- [ ] A performance change carries a before-and-after number from a rebuilt binary

---

## Revision History

| Date | Version | Author | Changes |
|------|---------|--------|---------|
| 2026-02-12 | 1.0 | - | Initial draft |
| 2026-03-11 | 1.1 | - | Added null-proof return-value capture pattern; InvokeAsync method-group form; zero-warning checklist items |
| 2026-09-07 | 1.2 | - | Added the code-behind policy: component logic goes in a `.razor.cs` partial class, `@code { }` only for components with no logic worth testing. Reworked Component Structure around the split. Adapted from the guidelines of another .NET workspace for phase 7a |
| 2026-09-17 | 1.3 | - | Added to Testing: verify by mutation rather than by going green, positive controls beside guards, guard tests for stated-but-unenforced rules, and cross-platform path assertions. Distilled from the phase 7a/7b design notes before those notes were retired |
| 2026-09-25 | 1.4 | - | Added "Three ways a test is written that cannot fail" to Testing, and a Working a Defect section (establishing the mechanism, measuring performance, judging renderer-output changes over a library). Distilled from the phase 1 plan before it was retired |
| 2026-09-28 | 1.5 | - | Added to Testing: a fourth way a test cannot fail (a method that falls back to a safe answer), `FileShare.None` across platforms, and "A test that writes proves where it is writing". Distilled from the backlog before it was retired |
