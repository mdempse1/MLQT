# ModelicaParser

A .NET 10 parser for the Modelica language built on ANTLR 4, with code formatting, icon extraction, style checking, and external resource analysis.

## Overview

ModelicaParser uses ANTLR to generate a C# parser from the Modelica grammar file (`modelica.g4`). It provides:

- **Parsing** - Parse Modelica source code into an Abstract Syntax Tree (AST)
- **Model Extraction** - Extract model definitions with metadata (name, class type, line numbers, nesting)
- **Code Formatting** - Generate formatted Modelica source from parse trees with configurable rules
- **Icon Extraction** - Parse Icon annotations and render them as SVG
- **Style Checking** - Validate Modelica code against configurable style rules
- **Spell Checking** - Hunspell-based spell checking for description strings and documentation annotations
- **External Resource Extraction** - Detect references to external files and libraries
- **Change Comparison** - Compare two versions of a class and say whether the difference can affect simulation

## Key Concepts

### Generated Parser

The build process automatically generates parser files from `modelica.g4`:

- `modelicaLexer.cs` - Tokenizes Modelica source code
- `modelicaParser.cs` - Parses tokens into an AST
- `modelicaListener.cs` / `modelicaBaseListener.cs` - Listener pattern for tree traversal
- `modelicaVisitor.cs` / `modelicaBaseVisitor.cs` - Visitor pattern for tree traversal

### Visitor-Based Architecture

All analysis is implemented as visitors over the parse tree:

| Visitor | Purpose |
|---------|---------|
| `ModelExtractorVisitor` | Extracts model definitions from source |
| `ModelicaRenderer` | Generates formatted Modelica code (a save-path tool: it rebuilds the text) |
| `ModelicaTokenClassifier` | Syntax highlighting that emits the source verbatim, each token tagged |
| `ElisionFinder` | Finds what to hide (annotations, nested classes) without rebuilding the rest |
| `ClassInterfaceExtractor` / `BehaviorExtractor` / `DocumentationExtractor` | A class's interface, its equations and connections, its documentation |
| `ConnectClauses` | The one reader of a class's `connect` equations, nested ones included |
| `IconExtractor` | Extracts Icon (and Diagram) annotation graphics |
| `ExternalResourceExtractor` | Detects external resource references |
| Style rule visitors | Check code against style guidelines |

## Usage

### Basic Parsing

```csharp
using ModelicaParser.Helpers;

// Parse from string
var parseTree = ModelicaParserHelper.Parse(@"
    model SimpleModel
        Real x;
    equation
        der(x) = -x;
    end SimpleModel;
");

// Parse with error collection
var (tree, errors) = ModelicaParserHelper.ParseWithErrors(modelicaCode);
foreach (var error in errors)
    Console.WriteLine($"Line {error.Line}: {error.Message}");

// Parse with token stream (for comment-preserving operations)
var (tree, tokenStream) = ModelicaParserHelper.ParseWithTokens(modelicaCode);
```

### Extracting Model Definitions

```csharp
using ModelicaParser.Helpers;
using ModelicaParser.DataTypes;

// Extract all models from source code
var models = ModelicaParserHelper.ExtractModels(modelicaCode);

foreach (var model in models)
{
    Console.WriteLine($"Found {model.ClassType}: {model.Name}");
    Console.WriteLine($"  Lines: {model.StartLine}-{model.StopLine}");
    Console.WriteLine($"  Can be standalone: {model.CanBeStoredStandalone}");

    if (model.IsNested)
        Console.WriteLine($"  Nested in: {model.ParentModelName}");
}
```

The `ModelInfo` class provides:

| Property | Type | Description |
|----------|------|-------------|
| `Name` | `string` | Model identifier |
| `SourceCode` | `string` | Full Modelica source code |
| `ClassType` | `string` | model, block, function, record, type, connector, package, class |
| `StartLine` / `StopLine` | `int` | Line number range in source file |
| `IsNested` | `bool` | Whether the model is contained within another model |
| `ParentModelName` | `string?` | Parent model name if nested |
| `CanBeStoredStandalone` | `bool` | Whether the model can be stored as a separate file |
| `IsPartial` / `IsPublic` | `bool` | The `partial` prefix; declared in a public (not protected) section |
| `StartIndex` / `StopIndex` | `int` | Character offsets in the source (-1 when unknown) |
| `ElementPrefix` | `string` | `replaceable`/`redeclare`/`inner`/`outer` prefixes, if any |
| `HasExperimentAnnotation` | `bool` | Carries an `experiment` annotation |
| `ObsoleteMessage` | `string?` | The `obsolete` annotation's message; empty when it is not one string, null when the class is not marked |
| `Version` | `string?` | The `version` annotation, if any |

### Code Formatting with ModelicaRenderer

```csharp
using ModelicaParser.Helpers;
using ModelicaParser.Visitors;

var (parseTree, tokenStream) = ModelicaParserHelper.ParseWithTokens(modelicaCode);

// Basic formatting
var renderer = new ModelicaRenderer(tokenStream: tokenStream);
renderer.Visit(parseTree);
string formattedCode = string.Join("\n", renderer.Code);

// Formatting with options
var renderer = new ModelicaRenderer(
    showAnnotations: true,           // Include annotations in output
    maxLineLength: 100,              // Wrap lines exceeding this length
    formatting: new FormattingOptions(
        OneOfEachSection: true,          // Merge duplicate equation/algorithm sections
        ImportsFirst: true,              // Sort import statements first
        ComponentsBeforeClasses: true,   // Sort components before nested classes
        InitialSectionsLast: false,
        DeclarationOrder: false),
    tokenStream: tokenStream         // Preserve comments
);
renderer.Visit(parseTree);

// renderForCodeEditor: true adds syntax-highlighting markup, but it has no production caller:
// display uses ModelicaTokenClassifier, which colours the source without rewriting it.

// Exclude specific classes from output
var classesToExclude = new HashSet<string> { "InternalHelper", "PrivateImpl" };
var renderer = new ModelicaRenderer(
    excludeClassDefinitions: true,
    classNamesToExclude: classesToExclude,
    tokenStream: tokenStream
);
renderer.Visit(parseTree);
```

### Icon Extraction and SVG Rendering

```csharp
using ModelicaParser.Visitors;
using ModelicaParser.Icons;

string modelicaCode = @"
model MyModel
  annotation(Icon(graphics={
    Rectangle(extent={{-100,-100},{100,100}}, fillColor={255,255,255},
              fillPattern=FillPattern.Solid),
    Ellipse(extent={{-50,-50},{50,50}}, lineColor={0,0,255})
  }));
end MyModel;";

// Two-step process for more control
IconData? iconData = IconExtractor.ExtractIcon(modelicaCode);
if (iconData?.HasGraphics == true)
{
    string? svg = IconSvgRenderer.RenderToSvg(iconData, size: 32);
}

// With inheritance support (base class icons as background layer)
string? svg = IconSvgRenderer.ExtractAndRenderIconWithInheritance(
    modelicaCode,
    baseClassName => LookupBaseClassCode(baseClassName),  // Resolver function
    size: 24,
    maxDepth: 10  // Prevents infinite loops in circular inheritance
);
```

Supported graphics primitives: `Rectangle`, `Ellipse`, `Line`, `Polygon`, `Text`, `Bitmap`.

### External Resource Extraction

```csharp
using ModelicaParser.Helpers;
using ModelicaParser.Visitors;

var parseTree = ModelicaParserHelper.Parse(modelicaCode);
var extractor = new ExternalResourceExtractor();
extractor.Visit(parseTree);

foreach (var resource in extractor.Resources)
{
    Console.WriteLine($"Path: {resource.RawPath}");
    Console.WriteLine($"Type: {resource.ReferenceType}");
    if (resource.ParameterName != null)
        Console.WriteLine($"Parameter: {resource.ParameterName}");
}
```

Detected reference types:

| Type | Source |
|------|--------|
| `LoadResource` | `Modelica.Utilities.Files.loadResource()` calls |
| `UriReference` | `modelica://` URIs in strings |
| `LoadSelector` | Parameters with `loadSelector` annotation |
| `LoadResourceParameter` | Modification of parameter with `loadResource()` default |
| `ExternalInclude` | `Include` annotation on external functions |
| `ExternalLibrary` | `Library` annotation on external functions |
| `ExternalIncludeDirectory` | `IncludeDirectory` annotation |
| `ExternalLibraryDirectory` | `LibraryDirectory` annotation |
| `ExternalSourceDirectory` | `SourceDirectory` annotation |

### Style Rule Checking

All style rules extend `VisitorWithModelNameTracking` and populate a `RuleFindings` list:

```csharp
using ModelicaParser.Helpers;
using ModelicaParser.StyleRules;

var parseTree = ModelicaParserHelper.Parse(modelicaCode);

// Check that classes carry the required annotations (Documentation info/revisions, Icon)
var rule = new CheckClassAnnotations(
    checkDocumentationInfo: true, checkDocumentationRevisions: true, checkIcon: true,
    basePackage: "MyLibrary");
rule.Visit(parseTree);

foreach (var finding in rule.RuleFindings)
    Console.WriteLine($"{finding.ModelName} line {finding.LineNumber}: {finding.Summary}");
```

#### VisitorWithModelNameTracking and Nested Class Skipping

All style rule visitors extend `VisitorWithModelNameTracking`, which provides model name context and enforces a nested-class skip policy:

- Style rule visitors only check the **outermost class definition** in the parse tree.
- Nested class definitions are skipped when the depth exceeds 1, because each nested class has its own `ModelNode` in the graph and is checked independently.
- This prevents duplicate findings when a parent package's code includes nested class source code.
- The nesting-level counter is used to skip deeper class definitions (depth > 1) — **except** non-standalone classes (those with a `replaceable`/`redeclare`/`inner`/`outer` prefix), which are stored in their parent and so are still visited in place.

Available style rules:

| Rule | Description |
|------|-------------|
| `CheckClassAnnotations` | Classes must have the required annotations (Documentation info/revisions, Icon) |
| `CheckClassDescriptionStrings` | Classes must have description strings |
| `ExtendsClausesAtTop` | Extends clauses should appear at the top |
| `ImportStatementsFirst` | Import statements should come first |
| `InitialEquationFirst` | Initial equation/algorithm sections should come first |
| `MixConnectionsAndEquations` | Don't mix connect() calls with equations |
| `OneOfEachSection` | Only one of each section type (public, protected, equation, etc.) |
| `PublicParametersAndConstantsHaveDescription` | Public parameters and constants need descriptions |
| `FollowNamingConvention` | Checks class/element names against configurable naming conventions |
| `SpellCheckDescriptions` | Spell checks description strings on classes and components |
| `SpellCheckDocumentation` | Spell checks Documentation annotation HTML content |
| `CheckModelReferences` | A `modelica://` class link MLQT can tell is broken - never one into a library that is not loaded (the verdict is passed in, `WithVerdict`) |
| `DuplicateDeclarations` | No duplicate declarations, and no duplicate imports, in a class |
| `MissingUnits` | A plain `Real` variable or parameter should declare a unit |
| `ComponentsBeforeClasses` | Component declarations should come before nested class definitions |
| `DeclarationOrder` | Declarations in a section follow the conventional order: inputs/outputs, constants, parameters, variables, components |
| `GrammarConformance` | Reports each place a class relies on a grammar widening beyond MLS 3.7 |

Every rule's id, title, category and default severity live in `RuleIds.cs` / `RuleCatalog.cs`; the
settings dialog and the Code Review rule filter are both derived from the catalogue, so a new rule is
registered there and nowhere else.

Both spell-check visitors extend `SpellCheckVisitorBase`, which owns the names that count as words
inside the class being checked: everything it declares, collected before any of its text is checked,
plus everything it inherits (supplied by the caller — resolving a base class needs the dependency
graph, which this layer does not have).

### Spell Checking

The spell checking system uses WeCantSpell.Hunspell with embedded English dictionaries and supports additional languages:

```csharp
using ModelicaParser.SpellChecking;

// Create a spell checker with default dictionaries
var checker = SpellChecker.Create();

// Check a word
bool isCorrect = checker.IsCorrect("temperature");

// Check with context words (e.g., component names that are valid in scope)
var contextWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "rflx", "pOut" };
bool isCorrect = checker.IsCorrect("rflx", contextWords);

// Get spelling suggestions
IReadOnlyList<string> suggestions = checker.Suggest("temperture");

// Add a custom word at runtime
checker.AddCustomWord("Dymola");

// Extract text from HTML documentation for checking
string plainText = TextExtractor.StripHtml("<html><p>Check this text.</p></html>");

// Tokenize into words with character offsets
foreach (var (word, offset) in TextExtractor.TokenizeToWords(plainText))
{
    if (!TextExtractor.ShouldSkipWord(word) && !checker.IsCorrect(word))
        Console.WriteLine($"Misspelled: {word} at offset {offset}");
}
```

#### Built-in term lists

`SpellChecking/Dictionaries/modelica_terms.txt` is the vocabulary every Modelica library needs and
no English dictionary carries — the language and its tools, and the engineering, thermodynamic,
electrical and mathematical terms the bundled en_US/en_GB dictionaries lack. It is always loaded,
alongside `modelica_terms_en_US.txt` / `modelica_terms_en_GB.txt`, which hold the spellings that
differ between dialects and are loaded only for the languages the caller asked for — so a repository
that has settled on one dialect is not handed the other's spelling.

The lists take `#` comments and have no affix rules: a form the dictionaries cannot derive (a
plural, a participle) needs its own line. Nothing belongs in them that the bundled dictionaries
already accept.

### In-source suppression (`__MLQT` annotations)

A finding can be waived where it occurs, with a Modelica vendor annotation that survives reformatting
and is ignored by Dymola and OpenModelica.

```csharp
using ModelicaParser.StyleRules;

// Read the directives out of a parse tree
var extractor = new MlqtSuppressionExtractor(basePackage);
extractor.VisitStored_definition(parseTree);
SuppressionSet suppressions = extractor.Build();
bool waived = suppressions.IsSuppressed(finding);

// Write one: a rule for a class or one of its components...
MlqtSuppressionWriter.TryAddSuppressionToFile(
    fileContent, classPath, component, ruleId, reason, out var newContent, out var error);

// ...or a single word, accepted as spelled correctly in that class alone
MlqtSuppressionWriter.TryAddSpellingExceptionToFile(
    fileContent, classPath, word, reason, out newContent, out error);
```

Recognised arguments: `suppress="<rule ids>"` (comma-separated, `*` for all), `spelling="<words>"`,
and `preserveOrder=true` / `format=false` for a class whose declaration order is deliberate. An
optional `reason="…"` records why. The writer merges into an existing annotation rather than adding
a second one, and the caller is expected to persist through a path that re-parses, so a malformed
splice is caught rather than written.

### Comparing Two Versions of a Class

Telling an edit that changes what is simulated from one that only changes how it looks is a question
about **classes, not text** — a diff cannot answer it, because reformatting, a re-worded description
and a component dragged across a diagram all show up as changed lines.

```csharp
using ModelicaParser.Comparison;

// One file's two versions, compared class by class.
IReadOnlyDictionary<string, ClassChangeKind> kinds =
    ClassChangeClassifier.Compare(committedText, workingCopyText);

// Keyed by full Modelica name - the same string GraphBuilder.GenerateModelId produces.
kinds["MyLib.Components.Resistor"];   // AffectsSimulation
kinds["MyLib.Components"];            // Unchanged - the package's own text did not move
```

| Kind | Meaning |
|------|---------|
| `Unchanged` | The class's own text is identical to the committed version |
| `Cosmetic` | The text changed but the meaning did not: layout, comments, descriptions, documentation, graphics |
| `AffectsSimulation` | An equation, a declaration, a modification, or an annotation a translator acts on |
| `Added` | No committed version of this class |
| `Unknown` | Either version could not be parsed, or there is nothing to compare against |

Three properties of the comparison are worth knowing before relying on it:

- **A class's signature excludes its nested classes**, which appear only as their name. Each nested
  class has an answer of its own, so editing one class in a package leaves the package `Unchanged`
  rather than marking every package above it. Renaming, adding or removing one *does* change the
  parent, because the placeholder carries the name.
- **Annotations are filtered, not ignored.** `SimulationAnnotations` lists the display-only names —
  `Icon`, `Diagram`, `Placement`, `Documentation`, `Dialog`, `choices` and the rest — and
  **everything else is significant**, including every vendor annotation the list does not name. So
  `Evaluate`, `Inline`, `smoothOrder`, `experiment`, `uses` and the external-function annotations
  are all changes that affect simulation, and an unrecognised `__SomeVendor_x` is treated as one
  too. The two mistakes are not symmetric: calling a graphical edit significant costs a second look,
  while calling a simulation change graphical hides it from someone relying on the answer.
- **An unparseable version yields `Unknown` for every class**, not a partial answer. A signature
  built from a half-recovered parse tree could be missing an equation, and would then report a real
  change as no change at all.

### File Encoding

Modelica source files carry no encoding declaration, and the population in the wild is mixed:
older libraries use single-byte Windows-1252 for curly quotes and accented characters, while most
files are UTF-8 with no byte-order mark. Neither encoding reads all of them, so it is detected per
file — and, critically, a file is **written back in the encoding it was read in**.

```csharp
using ModelicaParser.Helpers;

var (text, encoding) = ModelicaFileEncoding.ReadAllText(path);
// ... modify text ...
ModelicaFileEncoding.WriteAllText(path, text, encoding);

// Callers that only read:
string source = ModelicaFileEncoding.ReadAllTextOnly(path);

// Callers that only write: the existing file's encoding is preserved automatically.
ModelicaFileEncoding.WriteAllText(path, rendered);
```

**Every `.mo` and `package.order` read and write must go through this class.** Reading here and
then writing with a plain `File.WriteAllText` re-encodes whatever was decoded: a Latin-1 read of
the two UTF-8 bytes for `ü` yields two characters, which UTF-8 then writes as four bytes — and the
damage doubles again on every subsequent save.

### Reading an Encrypted Library's Documentation

Commercial libraries ship as a single encrypted `package.moe` with no readable source, but almost
all include the vendor's generated HTML documentation. `ExternalDocs/` recovers from it the three
things the checks need — whether a class exists, what it extends, and whether it has an icon.

```csharp
using ModelicaParser.ExternalDocs;

// Read a whole library's help directory
DymolaHelpDocument document = DymolaHelpReader.Read(@"C:\...\VendorLib 1.0.0\help");

// Or the help.zip that Dymola 2027x ships in its place, read without unpacking it
DymolaHelpDocument packed = DymolaHelpReader.ReadArchive(@"C:\...\VendorLib 1.0.1\help.zip");

foreach (DocumentedClass documented in document.Classes)
{
    Console.WriteLine(documented.FullName);        // VendorLib.Interfaces.Limiter
    Console.WriteLine(documented.Description);     // Interface model for a limiter
    Console.WriteLine(documented.ExtendsClasses);  // null = NOT KNOWN, empty = extends nothing
    Console.WriteLine(documented.HasIcon);         // null = NOT KNOWN
}

// A single file, if you already have the content
ParsedHelpFile parsed = DymolaHelpParser.ParseFile(html);
```

Two things to know before changing this code:

- **`ExtendsClasses` and `HasIcon` are nullable on purpose.** "The documentation did not say" and
  "the documentation says there is none" are different answers, and collapsing them is what turns a
  missing input into a fabricated finding.
- **Scanning is tag-oriented and must stay that way.** Dymola 2024x Refresh 1 shipped a generator
  regression that emits a literal numeric token where newlines belong (~57k times in MSL alone),
  collapsing whole tables onto one line. Anything that anchors a marker to "the next line" cannot
  read that release.

### Using the Visitor Pattern

```csharp
using Antlr4.Runtime.Tree;

public class MyModelicaVisitor : modelicaBaseVisitor<object>
{
    public override object VisitClass_definition(modelicaParser.Class_definitionContext context)
    {
        // Custom logic for visiting class definitions
        return base.VisitClass_definition(context);
    }
}

var parseTree = ModelicaParserHelper.Parse(modelicaCode);
var visitor = new MyModelicaVisitor();
visitor.Visit(parseTree);
```

### Using the Listener Pattern

```csharp
using Antlr4.Runtime.Tree;

public class MyModelicaListener : modelicaBaseListener
{
    public override void EnterClass_definition(modelicaParser.Class_definitionContext context)
    {
        base.EnterClass_definition(context);
    }
}

var parseTree = ModelicaParserHelper.Parse(modelicaCode);
var walker = new ParseTreeWalker();
var listener = new MyModelicaListener();
walker.Walk(listener, parseTree);
```

## Building

The parser is automatically regenerated from the grammar file during build:

```bash
dotnet build ModelicaParser.csproj
```

## Dependencies

- **Antlr4.Runtime.Standard** (4.13.1) - ANTLR runtime for C#
- **Antlr4BuildTasks** (12.14.0) - MSBuild tasks for generating parser code from grammar files
- **WeCantSpell.Hunspell** (7.0.1) - Managed .NET Hunspell port for spell checking

## License

MIT License — see [LICENSE](../LICENSE) for details.

## Grammar

The grammar file (`modelica.g4`) is based on the Modelica language specification and is licensed under the BSD license. See the file header for complete license information.
