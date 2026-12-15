# MLQT.McpServer

A standalone, headless [Model Context Protocol](https://modelcontextprotocol.io) server that exposes
MLQT's Modelica capabilities as tools for AI agents (Claude, etc.). It reuses the MLQT service layer
(`MLQT.Services`, `ModelicaGraph`, `ModelicaParser`, `RevisionControl`) with no UI at all.

Dymola / OpenModelica model checking is intentionally **not** exposed (those have their own servers).

## Running

```bash
dotnet run --project MLQT.McpServer/MLQT.McpServer.csproj
```

The server speaks MCP over **stdio**. Register it with an MCP client by pointing at the built
executable, e.g. in a client config:

```json
{
  "mcpServers": {
    "mlqt-modelica": { "command": "C:/Projects/MLQT/MLQT.McpServer/bin/Debug/net10.0/MLQT.McpServer.exe" }
  }
}
```

Logs go to **stderr**; stdout carries the JSON-RPC protocol. Settings persist to
`%LocalAppData%/MLQT/mcp-settings.json` (`~/.local/share/MLQT/mcp-settings.json` on Linux), separate
from the desktop app's `settings.json`, which the server only reads, for a simulation tool's install path.

**Tool-usage log.** Optionally records every tool call (name, arguments, duration, error) as one JSON
object per line in `%LocalAppData%/MLQT/mcp-tool-usage.jsonl` — handy for reviewing how an agent uses the
server (e.g. views vs. full source). It is **off by default**; enable it by creating an (empty) file named
`mcp-tool-logging.enabled` in `%LocalAppData%/MLQT` (the same folder as the log files), then restart the
server. The `MLQT_MCP_TOOL_LOG` environment variable overrides the marker file: set it to a path to force
logging on at that path, or to `off` to force it off.

**Lenient scalar arguments.** Some clients/LLMs send boolean and numeric tool arguments as JSON strings
(e.g. `"standalone":"true"`, `"count":"5"`). A request filter coerces these to the JSON type the
parameter actually declares before the argument is bound, so a quoted scalar behaves the same as the
bare value instead of failing with an opaque "An error occurred invoking '<tool>'". The coercion is
directed by each tool's input schema, so a parameter that is genuinely a string is never altered, and a
tool a host built on this server adds is covered as MLQT's are. A list of strings is treated the same
way: `"classIds":"P.A"` is a list of one, and the text of a JSON array (`"classIds":"[\"P.A\"]"`) is
that array.

## What an agent is told

Three layers, each kept to what it is for (and each held by a test in `ToolNamingTests`):

- **The instructions** (`Services/ServerInstructions.cs`), returned on connect. **At most 2,000
  characters**: Claude Code keeps about the first 2,048 and drops the rest, and the 5,000-character
  version before them was cut off before it said anything about editing. They say *when* to use these
  tools rather than an agent's own file tools, how to work beside a simulator's server, and the minimum
  to start. Anything else goes in the guidance.
- **The tool names**, every one `mlqt_`-prefixed, because a simulator's server has a `load_library` and
  a `list_classes` of its own. Each description names Modelica in its first sentence, which is what a
  client that defers tools until searched for matches on.
- **`mlqt_get_guidance`**, the recipes: `overview` carries what the instructions had no room for, and
  `simulators` the division of work with a simulator.

The instructions and the guidance are hard-wrapped to fit the source, and are **unwrapped before they
are sent** (`Helpers/Prose.cs`): a wrap means nothing to an agent, and sent as written every source
line reached it ending in the checkout's CRLF. A blank line still separates paragraphs and a list item
still starts a line; an item's wrapped lines must be indented past its marker, because a line that is
not ends the list.

**A class id that does not resolve is diagnosed, not just refused** (`ToolDiagnostics.ClassNotFound`,
which every tool taking a class id goes through): nothing loaded; the id's library not loaded, with
how to load it; or the library loaded without that class, naming the deepest package of the id that
does exist. A near match leads when there is one - the same id in another case, or classes elsewhere
with the same last name, which is what an id missing its leading packages finds.

## Building another server on this one

`AddMlqtMcpServer` (`MlqtMcpServerExtensions.cs`) is the whole of MLQT's server except the process: it
registers the services, the tools, the instructions and the coercion filter, and returns the
`IMcpServerBuilder`. MLQT's own `Program.cs` is that call plus a stdio transport, a stderr console
logger and the tool-usage logger. A host serving tools of its own does the same and adds them:

```csharp
builder.Services.AddSingleton<ISettingsService>(new InMemorySettings()); // before: TryAdd keeps it
builder.Services
    .AddMlqtMcpServer(new MlqtMcpServerOptions { ConfigureServer = o => o.ServerInstructions = MyText })
    .WithTools<MyTools>()
    .WithStdioServerTransport();
```

- **It sets the invariant culture**, as `AddMlqtCore` does; a host need not. It is the process-wide
  default, so it reaches every thread of the host that sets no culture of its own - a host that
  formats for its users sets its culture explicitly where it does.
- **Every service is `TryAdd`ed**, so one a host registers first is kept. `HeadlessSettingsService`
  creates and writes `%LocalAppData%/MLQT/mcp-settings.json`; a host that must write nothing there
  registers its own `ISettingsService`. A host may register its own `SessionState` too: the call
  filter gives it the server's `IRepositoryService` before any tool runs, which is what edits are
  formatted with (each repository's formatting rules). Until it did, a `SessionState` the host
  registered had none, and every class written through it went unformatted.
- **The coercion filter is the first call filter, so the outermost**: a filter the host adds after
  sees the arguments already coerced, and the host's own tools are coerced too, from their schemas.
- **The same filter lets one call that changes the session run at a time** (`Services/ToolCallGate.cs`).
  A client sends one message's tool calls together, and the SDK runs them as they arrive. So
  the calls that only read (`mlqt_get_class`, `mlqt_get_diagram_image`, `mlqt_get_guidance`,
  `mlqt_find`, `mlqt_browse`, `mlqt_list_findings`, `mlqt_session`'s `status`) run together, and every
  other call runs alone, in the order they arrived. **A host's own tools run alone**, since the gate
  cannot tell what they touch, and a host's filters run inside the call's turn.
- **A call keeps its turn until it returns, cancelled or not**: a cancel frees a call still waiting
  for its turn, and a running one only by stopping it. So **a host's tool that can run for long takes
  the call's `CancellationToken` and stops when it is cancelled**, at a point where the session is
  whole; one that ignores it keeps every later call of the session waiting until it ends. MLQT's own
  long tools do this (load, reload, check, dependencies, format, and the analysis a rename or
  resources view runs first).
- **It does not** choose a transport, add a logger, start the NLog file log, or construct a
  `ToolUsageLogger` (which reads its marker file from MLQT's folder) unless the options pass one.
- **Set `<ServerGarbageCollection>true</ServerGarbageCollection>` in the host's project**, as every
  MLQT host does (B281): a check parses from every core, and under the default workstation GC it spends
  most of its time suspended waiting for collections. `HostGarbageCollectionTests` holds MLQT's hosts
  to it, and cannot see a host outside this repository.
- **The instructions are MLQT's** unless `ConfigureServer` replaces them, which it runs after setting
  them. A host whose tools differ should replace rather than append: MLQT's use 1,998 characters of
  a 2,000-character budget, and Claude Code keeps only about the first 2,048, so appended text is
  what gets dropped.
- **The tools are the 16 since B503**, and a host built on an earlier release moves with that one: the
  old names are not kept. `Documentation/mcp-server.md` §Moving from the 66 tools maps each to its
  replacement.

**What a host may rely on** is `AddMlqtMcpServer`, `MlqtMcpServerOptions` and the `ToolUsageLogger`
they name - held by `MlqtMcpServerSurfaceTests` rather than the public-API analyzer, which cannot track
two types without listing every tool class and result type, public only because the SDK binds them -
and the tool names, held by `ToolNamingTests`. A tool's result fields are not part of that promise; a
host that depends on one pins it in its own tests.

## Key concepts

- **Load first.** Almost every tool operates on an in-memory graph. `mlqt_load` takes library
  directories, `.mo` files, encrypted `package.moe` libraries (whose classes come from the vendor's
  shipped documentation), Git/SVN working copies, or a Dymola startup script, and loads their
  dependencies too.
- **Class ids are fully-qualified dotted names** (e.g. `Modelica.Blocks.Continuous.Integrator`). Use
  `mlqt_find` to find one.
- **Analysis runs when needed.** Loading only parses structure. Dependency edges, impact and external
  resources need the dependency analysis (potentially slow), which `mlqt_dependencies`,
  `mlqt_refactor_class` and a library-wide `mlqt_check` run themselves the first time. Query results
  carry a `dependenciesAnalyzed` flag so an empty result is unambiguous.
- **Writes.** `mlqt_write_class`, `mlqt_edit_class`, `mlqt_refactor_class` and `mlqt_format` write
  `.mo` files and update the graph (unless `preview: true`). `mlqt_edit_class`'s `correct_spelling`
  changes the word and nothing else — the file keeps its layout and line endings, so the edit is a
  one-word diff; use `mlqt_format` when reformatting is what you want. `mlqt_format` with `source`
  and `mlqt_check` with `source` are stateless. `mlqt_format` refuses a file holding a class excluded
  from formatting (`__MLQT(format=false)`, `preserveOrder=true`, or the repository's excluded list),
  as the desktop app's formatter does, and its `declarationOrder` option resolves types the way
  `mlqt_check` does, so it clears exactly the `MLQT.Style.DeclarationOrder` findings that tool reports.
  **A file changed on disk since it was loaded is not written**: the server watches no files and
  composes every edit from the text it read, so the write would put the old text back.
  `FileWritability` refuses it, naming the file, and `mlqt_session`'s reload clears it; an
  `importFrom` import, which reads the files as they are now, is the one write not refused.
- **VCS.** `mlqt_dependencies` maps a working copy's changes, or a revision's, to the classes they
  touched and what depends on them. Generic git/svn (commit, log, push, branch) is left to the CLI.
- Call **`mlqt_get_guidance`** (optionally with a topic) for workflow recipes.

## Tools

| Tool | What it does, and its arguments |
|------|--------------|
| `mlqt_load` | Loads `paths` (library folders, `package.mo` or single `.mo` files, Git/SVN working copies, folders of libraries) and/or the libraries a Dymola startup `script` opens (read, not run; `startDirectory` is the folder Dymola starts in, default the script's own), then their dependencies: `withDependencies` (default true), `tool` (the simulator and its release, as `Dymola 2026x Refresh 1` or `OpenModelica 1.27.0`; a bare `dymola` or `openmodelica` guesses the release; `none`, the default) and `toolInstall` say whose library folders to search. A release named that is not installed is refused. `replace` (default false) loads a path over a copy of the same library loaded explicitly; `discoverOnly` (default false) lists a repository's libraries without loading. A repository with no `.mlqt/settings.json` has one written holding the default settings, and a warning says they turn no rule on and leave `ApplyFormattingRules` off |
| `mlqt_session` | `action`: `status` (the default: each library, its version, class count, `loadedAt`, `origin` (`explicit` or `search`) and the declared dependencies not loaded - all of them with `detailed: true` - and each repository with its branch, revision and `formatsWrites`: whether an `mlqt_edit_class` edit or a move there is written formatted with its rules, its settings' `ApplyFormattingRules`; `mlqt_write_class` formats either way), `unload` (`library`, by name or id), `reload` from disk (`target`: a `.mo` file, a library or repository by name or id, or nothing for everything), `reset` |
| `mlqt_create_library` | Writes an empty top-level library - `name` (a Modelica identifier) in a new folder under `directory`, holding `package.mo` and an empty `package.order` - with an optional `description` and `version`, and loads it unless `loadIntoSession: false`. `directory` is the library's repository: its `.mlqt/settings.json` applies, and where there is none one with the default settings is written; only the new library is loaded, and the answer names the repository, the settings file, whether it was created and `formatsWrites`. Refuses a folder that exists, a name already loaded, a `directory` that is itself a library, and one inside another repository's folder; `preview` returns the `package.mo` and the settings it would take without writing |
| `mlqt_find` | `match`: `name` (the default; with no `query`, a page of every class, filtered by `classType`), `text` (classes whose description and documentation prose hold every word of `query` between them, in any order; a `"quoted phrase"` is one term), `interface` (shape: `classType`, `hasExperiment`, `minParameters`, `minConnectors`, and `query` as part of the id; for it and `name`, a `query` with spaces inside is refused, pointing at `text`, unless it holds a quoted identifier) or `code` (each line of source containing `query`, with `regex` and `ignoreCase`; a line over 200 characters is cut to the 200 around the match, with `…` where it was cut). `library` limits any of them to one library; `limit` (default 50) and `offset` page the results, and every page is also cut to `maxCharacters` (default 30,000, least 2,000), with a `note` naming the next `offset` |
| `mlqt_browse` | The package tree from `root` (a class id; omit for every library's top), `depth` levels down (default 1, at most 8), breadth first, each package's children in its `package.order`; the starting classes always, then at most `maxNodes` classes in all (default 200, at most 500) and about 40,000 characters, and when cut, `truncated` and a `note` naming the packages not expanded |
| `mlqt_get_class` | Up to 20 `classIds`, in the `views` asked for: `info`, `source`, `interface`, `elements`, `behavior`, `connections`, `documentation`, `layout`, `resources` (default `info` and `source`). `includeAnnotations` (source, default false), `includeInherited` (interface and elements, default true), `includeProtected` (elements, default false), `documentationFormat` (`markdown`, the default - paragraphs, lists, tables, links and code blocks kept, a `modelica://` class link as written and a resource on disk as its file path - `html`, the HTML itself, or `text`, the words alone; each with Modelica's string escapes read), `includeBaseDocumentation` (documentation, default true: each base class's description and info too, nearest first and labelled; undocumented and icon-only bases skipped and counted in `skippedBases`, bases not loaded named in `unloadedBases`, a long chain capped with the rest named in `moreBases`, and a base shared by several classes in one call given once, the later ones naming it with `givenWith`), `sourceFromLine` (source, default 1, applied to every class named, counted in the text as returned). With annotations hidden, the lines that held only an annotation are cut, and a `note` says how many and that the line numbers then differ from a finding's `modelLine`: ask with `includeAnnotations: true` to find a line by number. An answer is kept to about 40,000 characters: a class that does not fit says so in `truncated`, and a long source is cut at a line, naming the `sourceFromLine` to ask for that class alone with next |
| `mlqt_get_diagram_image` | Renders `classId`'s diagram as a PNG, `width` pixels wide (default 800, 200-2000) |
| `mlqt_write_class` | Writes `classes`, each `{parentId, source, standalone?}`, in order: created in its parent (and listed in its `package.order`) or, with `replace: true`, replacing the class of that name. A `within` clause opening a `source` is dropped when it names the `parentId`, and refused when it names another package. Each is written formatted with its repository's layout, whatever `ApplyFormattingRules` says, and so is each imported class; a `note` says when the layout options are all off (nothing reordered), when `ApplyFormattingRules` is off (`mlqt_edit_class` will not format), or when the library is in no repository. `preview` returns each file without writing. Instead of `classes`, `importFrom` (the full path of a `.mo` file or a folder of them) and `importInto` (a package stored as a folder) import classes written outside MLQT: a file each, the package's `within` clause, listed in `package.order`, all or none; a file already as it would be written is left alone |
| `mlqt_edit_class` | `operations` on one `classId`, in order and all or none: `replace{old, new, all?, wholeWord?}` (found as written, then ignoring white space, then stepping over the annotations the source view hides, which are kept), `add_component{type, name, modifier?, description?, visibility?, prefix?, condition?, constrainedBy?, comment?}`, `remove_component{name}`, `set_component_modifier{name, modifier}`, `add_equation{equation, comment?}`, `add_connection{portA, portB, comment?}`, `remove_connection{portA, portB}`, `set_component_placement{name, x1, y1, x2, y2, rotation?}`, `route_connections{portA?, portB?, name?}`, `set_connection_points{portA, portB, points}`, `set_class_description{description}`, `set_component_description{name, description}`, `set_class_documentation{info?, revisions?}`, `set_class_annotation{annotation?, remove?}` (merges into the class's one annotation, or adds it: a name already there is merged argument by argument, a value replaced whole; `remove` takes dotted names and runs first; `__MLQT` is left to `suppress_rule` and `accept_spelling`), `suppress_rule{ruleId, component?, reason?}`, `accept_spelling{word, reason?}`, `correct_spelling{word, newWord}`. `preview` returns the file without keeping it. A `replace` that would add a second class annotation is refused, pointing to `set_class_annotation` |
| `mlqt_refactor_class` | `action` on `classId`: `rename` (`newName`, a short name), `move` (`newParentId`), `delete`, or `rename_component` (`component`, `newName`: a parameter, constant, variable or connector, renamed wherever it is named, derived classes included); a rename or move rewrites every reference. `preview` returns what would change |
| `mlqt_format` | Formats one of `classId` (its file), `library` (every file of it) or `source` (text, returned). A class or library from a repository is laid out by that repository's settings; `oneOfEachSection`, `importStatementsFirst`, `componentsBeforeClasses` and `declarationOrder` each override one of them (with no repository, each defaults to false). `preview` formats without writing, and `changed` (a library: `changedFiles`) says what a format would rewrite. It formats whatever `ApplyFormattingRules` says, which governs only formatting as a class is written; when none of the four layout options is on, a `note` says the format reordered nothing and how to turn them on |
| `mlqt_check` | `checks` (default `style`): `style`, `spelling` (with suggestions), `references`, `resources`, on one of `classId`, `libraryId` (or nothing, for every library loaded except read-only and reference ones; naming one of those, or a class in one, is refused) or `source`. `settings` overrides the style rules for this call only - a rule it leaves out is off; `limit` (default 100) and `offset` page references and resources; `baseline` (`all`, `new`, `changed`) filters style findings against the repository's committed baseline; `ruleId` (a rule id, or the start of one: `MLQT.Diagram.`) and `classPrefix` (a class and those inside it) narrow them, and `summary: true` returns `counts` by rule and by class in place of the findings (the classes kept to `maxCharacters`, most findings first, `classesNotShown` counting the rest). Style and spelling each show at most 200 findings, with the full count and `truncated`, and the parts of the reply - style, spelling and its suggestions, references and resources, in that order - share `maxCharacters` (default 30,000). Each part gets what those before it left and at least 2,000, so a reply holding several checks can run up to 2,000 a check past it; each part's `note` saying when that cut it and, for references and resources, the next `offset`. When the settings a style check used turn no rule on, its `note` says it looked for parse errors only, naming the libraries concerned. `resources` lists the missing files the target refers to, and runs the dependency and resource analysis first when the session has not; it checks no source text |
| `mlqt_list_findings` | Pages through the findings known: parse errors (unless `includeParseErrors: false`) and what checks stored, filtered by `severity` (a substring), `source` (`Parser` or `StyleChecking`), `classId`, `baseline`, `ruleId` and `classPrefix` as `mlqt_check` takes them; `limit` (default 100, at most 1000), `offset`, and a page cut to `maxCharacters` (default 30,000), its `note` naming the next `offset`. `summary: true` gives `counts` by rule and by class instead of items, the classes cut as `mlqt_check`'s are |
| `mlqt_style_settings` | Reads a repository's rules and accepted spellings (`repositoryId`, optional with one repository loaded), or merges `settings` in and writes them. With no repository loaded it gives the built-in defaults and a `note` saying they are not the repository's - MLQT starts empty after a restart; `acceptSpellings` and `removeSpellings` change the words its committed `.mlqt/dictionary.txt` accepts, comments in it kept |
| `mlqt_dependencies` | One target: `classIds` with `direction` (`uses`, the default, or `used_by`; `transitive` with `used_by` is the full impact), `repositoryId` for a working copy's changes (against `revision` if given; `transitive` for their impact), or `resourcePath` for the classes that use a file. `limit` (default 100) and `offset` page transitive answers |
| `mlqt_get_guidance` | Recipes by `topic`: `overview` (the default), `workflows`, `simulators`, `views`, `editing`, `diagrams`, `dependencies`, `style`, `spelling`, `formatting`, `vcs`, `resources` |

`mlqt_check` always reports parse errors (`MLQT.Parse.SyntaxError`, `MLQT.Parse.Failure`) at `Error` severity with source `Parser`, regardless of which style rules are enabled — the same diagnostics the desktop app and `mlqt check` report, with identical wording and line numbers.

Each finding carries its `ruleId` and, where the repository has a committed `.mlqt/baseline.json`, a `status`: `New`, `TouchedDebt` (accepted debt in a class the working copy has changed) or `AcceptedDebt`. This is the desktop app's classification (`IBaselineStatusService`). The working-copy status of each repository that has a baseline is re-read on every call, because this server runs no file monitor to clear the cached status; a repository without one is never scanned. `baseline: "new"` returns only the `New` ones, and filters before the 200-finding limit. `baselineWarnings` reports a baseline that could not be read and one taken with different rules, as `mlqt check` does on stderr. Two components declared before one `constrainedby` share one annotation and description, so the placement, description and waiver tools refuse to change one of them alone.

A style finding carries the severity the repository configured for its rule, as `Style error`, `Style warning` or `Style info`, so `mlqt_list_findings severity:"error"` selects rules the team set to Error without also matching the parse diagnostics' bare `Error`. Checking a library uses that repository's accepted spellings (`.mlqt/dictionary.txt`) as well as its rules, so the finding count matches the desktop app and `mlqt check` on the same source.

`mlqt_style_settings` **merges**: every rule toggle is optional, and one you leave out keeps the value it had. It writes the repository's committed `.mlqt/settings.json`, so this matters — sending a whole object to change one rule would otherwise rewrite every other rule. Besides the rule toggles it carries `spellCheckLanguages`, `acceptedToolBuiltIns` (`Dymola`, `OpenModelica`, both or neither) and `busLinesMayGather` (accept lines to different signals of one bus sharing the last stretch into it), each kept when left out. `busLinesMayGather` is read by the layout view's `routeFaults` and a plain `route_connections` as well as the check, so a class drawn in that style is neither reported nor re-routed. `mlqt_style_settings` reports whether each rule is *switched on*, not whether it would currently run, so reading, changing one key and writing back is faithful even for a rule sitting behind a prerequisite that is off.

## Project layout

- `Program.cs` — the stdio host: transport, stderr logging, the tool-usage logger.
- `MlqtMcpServerExtensions.cs` / `MlqtMcpServerOptions.cs` — `AddMlqtMcpServer`: DI wiring (the desktop host's list, minus what needs a window), tools, instructions, the coercion filter.
- `Tools/` — the 16 tools, in the 11 `[McpServerToolType]` classes, and the classes they call, which hold each behaviour. Those were tools of their own until B503 cut 66 to 16, which is why each still reads as one: its methods are `internal` now, and the tests call them directly.
- `Dtos/` — trimmed, serialization-friendly result types (no UI/layout fields).
- `Helpers/` — editing and resolution helpers: `ClassBodyEditor`, `ModelFilePersistence`, `EntityResolver`, `ModelicaNav`, `GraphRefresh`, `FileWritability`, `ToolDiagnostics`, `EditRollback`, `ReadOnlyClassGuard`, `CodeSearch` (`mlqt_find`'s `code`), the diagram helpers (`DiagramGeometry`, `ConnectionLineAnnotator`, `ConnectorColor`, `ConnectorCompatibility`, `DiagramImage`), and `mlqt_load`'s (`DependencyLoader`, `LibraryCandidates`, `LibraryChoice`, `ModelicaVersion`, `ToolLibraryFolders`, `StartupScriptReader`; the `mcp-library-loading` skill describes them).
- `DiagramImage` composes a class's diagram — each component's own icon at its placement, plus the connection lines — through `ModelicaParser`'s `DiagramSvgRenderer`, and rasterises it with Svg.Skia. **SkiaSharp's drawing is a native library published per runtime identifier**, so `build/publish-tools.sh` checks it is in the tree: it is not loaded until a diagram is asked for, and a tree missing it answers every other tool perfectly.
  The check pipeline itself is **not** here: `StyleCheckRunner`, `StyleCheckContext` and `LibraryCheckSession` live in `MLQT.Services/Checking/`, shared with the CLI and the desktop app so all three report the same findings.
- `Services/HeadlessSettingsService.cs` — JSON settings store, separate from the desktop application's.
- `Services/SessionState.cs` — tracks whether opt-in analysis has run.
- `Services/McpServerJson.cs` / `McpServerJsonContext.cs` — the options every tool is registered with, and the compiled JSON contracts of every record in `Dtos/`, so a client reads the same field names from an obfuscated build (B502). A new result or argument record is listed in the context; `ObfuscationReadinessTests` fails until it is.
- `Services/ToolParameterCheck.cs` — refuses to start a server whose tool parameters have been renamed, which would otherwise bind no client's arguments.
- `Services/ToolArgumentCoercion.cs` — turns a quoted boolean or number into the scalar a tool's input schema asks for, and one string into a list of strings.
- `Services/ToolCallGate.cs` — the reads run together, every other call alone, in the order they arrived.
- `Services/ServerInstructions.cs`, `ToolUsageLogger.cs`, `McpHostSettings.cs` — the connect-time instructions, the opt-in usage log, and the generic host's settings.
- `Helpers/WireNames.cs` — the text each enum in a result is sent as, spelled rather than taken from `ToString()`.
- `dev/smoke.sh` — an `initialize` handshake over stdio. Calling tools by hand is what McpTester is for, and `InProcessServer` in the tests.

## Tests

```bash
dotnet test MLQT.McpServer.Tests
```

`MLQT.McpServer.Tests` exercises the tools against temporary Modelica libraries (real services; VCS
tools use a mocked `IRepositoryService`). Beyond the tools themselves:

- `MlqtMcpServerExtensionsTests` run a real server and client over in-process pipes (`InProcessServer`):
  the tool list, coercion of a host's own tools, filter order, instructions, `TryAdd`.
- `MlqtMcpServerSurfaceTests` hold the surface a host built on this server is promised.
- `ObfuscationReadinessTests` hold what an obfuscated build depends on: every record in the compiled
  contracts with reflection's names, no anonymous object in any shipped assembly, enum text spelled,
  `[Obfuscation]` on every tool class, and `ToolParameterCheck` refusing renamed parameters.
