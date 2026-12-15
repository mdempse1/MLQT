# MCP Server (AI Agent Access)

MLQT ships a headless [Model Context Protocol](https://modelcontextprotocol.io) (MCP) server that exposes MLQT's Modelica capabilities as tools an AI agent — such as Claude — can call. It lets an assistant read, understand, author, check and format Modelica code in your libraries directly, using the same parser, graph and services that power the desktop application, but with no UI at all.

Where the desktop app is for a person working interactively, the MCP server is for an AI agent working on your behalf. The two are complementary: the server operates on the `.mo` files of a loaded library, whether that library lives in a Git/SVN working copy or a plain directory.

The MCP server tells the AI agent:

> Whenever you read, search, create or edit **Modelica code**, use these `mlqt_` tools rather than file tools, grep or the shell: every write is parse-checked, a rename or move rewrites every reference, files keep their encoding and line endings, and read-only libraries, and those loaded for reference, are refused. Beside a simulator's server, MLQT owns the source files and the simulator compiles and simulates them.

Generic version control (commit, log, push, branch) is intentionally delegated to your own Git/SVN CLI or to the MLQT desktop app. The server adds only what a plain CLI lacks: `mlqt_dependencies` maps a working copy's changes, or a revision's, to the classes they touched and what depends on them.

## Prerequisites

| Requirement | Details |
|-------------|---------|
| **MLQT, installed** | The platform installer carries the server; see [Install](#install) below. Nothing else to install — the Windows installer fetches the .NET runtime if it is absent, and the Linux `.deb` bundles it |
| **An MCP client** | Any MCP-capable client that launches servers over stdio — e.g. Claude Desktop, or the bundled [MLQT.McpTester](#testing-a-server-manually-mcptester) |

The server has no dependency on a desktop, Dymola or OpenModelica; model checking with external tools is intentionally not exposed (use the desktop app for that).  Use a separate MCP server for your chosen Modelica tool to fully close the loop and simulate what this MCP builds — see [Working beside a simulator](#working-beside-a-simulator).

## Install

**With MLQT itself.** There is one installer per platform and it carries the MCP server alongside the desktop application and the `mlqt` CLI — one download, all three. See [installation.md](installation.md).

On **Linux**, the `.deb` puts the server at a fixed path:

```
/usr/bin/mlqt-mcp-server
```

That is a symlink into `/opt/mlqt`, and its stability is the point of it: an agent registers the server by path, and `/opt/mlqt` is on nobody's `PATH`.

On **Windows**, it sits beside the other two tools in the install directory:

| Install mode | Path |
|---|---|
| Just for me *(the default)* | `%LocalAppData%\Programs\MLQT\MLQT.McpServer.exe` |
| For all users | `C:\Program Files\MLQT\MLQT.McpServer.exe` |

Unlike the CLI, the server is **not** added to your `PATH`. An MCP client launches it by full path, so there would be nothing for a `PATH` entry to do.

**From source**, if you are working on MLQT itself: build it as [BUILDING.md](../BUILDING.md) describes, then register the executable it produces under `MLQT.McpServer/bin/`.

## Registering the server with a client

The server speaks MCP over **stdio**. Register it by pointing your client at the executable — for Claude Desktop, in the `mcpServers` section of the client configuration:

```json
{
  "mcpServers": {
    "mlqt-modelica": {
      "command": "/usr/bin/mlqt-mcp-server"
    }
  }
}
```

and on Windows, with the path from the table above:

```json
{
  "mcpServers": {
    "mlqt-modelica": {
      "command": "C:/Users/<username>/AppData/Local/Programs/MLQT/MLQT.McpServer.exe"
    }
  }
}
```

**The name you register it under is yours to choose, and it is worth putting "modelica" in it.**
Many clients show an agent the server's name in front of every tool — Claude Code calls
`mlqt_load` `mcp__mlqt-modelica__mlqt_load` — and a client that holds tools back until
they are searched for may show the agent nothing else until it asks. A name that says what the server
is about is what an agent looking for a way to edit a model will find.

After changing the configuration, fully restart the client so it launches the new server process. (Reinstalling or rebuilding alone does not affect an already-running server — the client keeps it alive.)

Logs go to **stderr**; **stdout** carries the JSON-RPC protocol, so never write anything else to stdout. Session settings persist to `%LocalAppData%/MLQT/mcp-settings.json` (`~/.local/share/MLQT/mcp-settings.json` on Linux), apart from the desktop app's settings.

## How an agent uses it

The server returns a short set of instructions to the client on connect, and a `mlqt_get_guidance` tool provides fuller, task-oriented recipes on demand (pass one of `overview`, `workflows`, `simulators`, `views`, `editing`, `diagrams`, `dependencies`, `style`, `rules`, `spelling`, `formatting`, `vcs` or `resources`; `rules` lists every rule id, read from the rule catalog). The essential workflow:

1. **Load first.** Almost every tool operates on an in-memory graph. Load with `mlqt_load`: give it a library directory, its `package.mo` or a single `.mo` file, a Git/SVN working copy or a directory of libraries, or the user's Dymola startup script. It also accepts an **encrypted** library (a directory holding a `package.moe`): its classes are recovered from the vendor's generated documentation so references into it resolve, but it is read-only and never reported on — see [encrypted-libraries.md](encrypted-libraries.md). To start a brand-new project, `mlqt_create_library` writes and loads an empty top-level library on disk.

2. **The dependencies come too.** Nearly every library builds on the **Modelica Standard Library (MSL)**, and most reference others. `mlqt_load` loads what their `uses` annotations name as well, searched as [Loading dependencies](#loading-dependencies) describes, and lists any it could not find with the version expected. Without dependencies loaded, types cannot be resolved and the agent is reduced to reading raw text; with them loaded, search, the views, reference validation and connector/type checks all work across the whole model.

3. **Learn classes from compact views rather than raw source.** `mlqt_get_class` reads one or more classes in the views asked for: `interface` (public parameters, connectors and, for functions, the signature — with inherited members merged in), `elements`, `documentation`, `behavior` (equations and algorithms, its own and then each base class's, nearest first, under the base that declares them), `connections`, `layout`, `resources`, `info` and `source`. The default is `info` and `source`. `mlqt_find` also returns each hit's description and a short documentation snippet so the agent can pick the right class — often a higher-level *aggregate* component the library provides — without opening each candidate.

   **For a class from an encrypted library the views still answer**, from the vendor's generated
   help rather than from source: `mlqt_get_class`'s interface and elements views return its
   parameters, connectors and, for a function, its inputs and outputs, each with the description and
   unit the vendor published. Both results carry `recoveredFromDocumentation: true`, and every
   member's `type` is `null` — the generator does not publish declared types, and MLQT will not
   invent one. `mlqt_get_class`'s info view carries the same flag, and such a class is never writable.

   **A library supplied by a host from memory** — Modelica text describing a library whose source is
   not available, loaded by a host that embeds the server rather than by a tool — is read in full:
   every view answers from its declarations and visible equations, as for any library, and
   `mlqt_find`'s code search searches it as it does any other: over the text the source view shows,
   and nothing more. (A class recovered from documentation is left out of a code search: its source
   is a declaration MLQT wrote from the help pages, not the vendor's code.) Each class
   opens with a comment saying where it came from, `mlqt_session` gives the library's
   `version` and `readOnlySource: "Supplied"`, `mlqt_get_class`'s info view gives the same `readOnlySource`,
   and every edit tool refuses it. Nothing of it is on disk.

4. **Analysis runs when it is needed — and parse errors are always reported.** Loading only parses structure. Dependency edges, impact analysis and external-resource queries need the dependency analysis, which `mlqt_dependencies`, `mlqt_refactor_class` and a library-wide `mlqt_check` run themselves the first time (it can be slow on a large set of libraries). Style checking is opt-in via `mlqt_check`, using each repository's rules. **Parse errors are not opt-in**: `mlqt_check` always reports them (`MLQT.Parse.SyntaxError`, `MLQT.Parse.Failure`) at `Error` severity with source `Parser`, even when no style rules are enabled, and `mlqt_check` on a class that failed to parse returns the parse error rather than refusing. Treat one as a stop sign — every other rule reads a parse tree that is missing the code in question, so "no findings" on a file that did not parse means "never looked", not "fine". They are reported for your own libraries only: a library loaded for reference is not checked, and `mlqt_list_findings` leaves its parse errors out, as the desktop app and the CLI do. A style finding carries the severity the repository configured for its rule, as `Style error`, `Style warning` or `Style info`, so `mlqt_list_findings severity:"error"` selects the rules the team set to Error and not the parse diagnostics' bare `Error`.

5. **A finding carries two line numbers, and they are not interchangeable.** `mlqt_list_findings`
returns `line` — the line in `filePath` — alongside `modelLine`, the same finding's line within the
class's own source. For a class nested a long way down a `package.mo` they are hundreds of lines
apart. Use `line` with `filePath` when editing the file; use `modelLine` when working from
`mlqt_get_class`'s source view. The names match the CLI's JSON report so the two surfaces cannot be read as
meaning different things. (`mlqt_check` returns the class-relative number only,
under `line`, because it answers a question about a class rather than about a file.)

   `modelLine` indexes `mlqt_get_class`'s source view directly when `includeAnnotations: true`. With
   `includeAnnotations: false` (the default) the annotations are cut out of the text rather than the class being
   re-rendered without them: each line comes back as the file wrote it, minus any annotation on it,
   and the lines that held nothing but an annotation are cut, not left blank (a blank line for every
   `Placement` was most of what a diagram-heavy model cost to read). When any line is cut, the answer
   carries a `note` saying how many, that the numbers no longer match `modelLine`, and to ask again
   with `includeAnnotations: true` to find a line by number. It does not list the lines cut: a class
   with dozens of annotated components would give dozens of ranges, and mapping a number through
   them is arithmetic an agent gets wrong. `sourceFromLine` counts the lines of the text as returned.

6. **In a library with accepted debt, ask for what is new.** Where a repository has a committed
   baseline (`.mlqt/baseline.json`, written by [`mlqt baseline`](cli.md)), each finding from
   `mlqt_check` and `mlqt_list_findings` carries a `status`:
   - `New`: the baseline doesn't hold it.
   - `TouchedDebt`: accepted debt in a class the working copy has changed.
   - `AcceptedDebt`: everything else the baseline holds.

   The check's `baseline` field counts each, and also counts as `unclassified` the findings of classes
   whose repository has no baseline. Pass `baseline: "new"` and only the `New` findings come back.
   That is what an agent's change introduced, so check the classes it wrote or edited, or the whole
   library, and fix what is returned. `baseline: "changed"` also returns the debt in the classes it
   touched. With a view, `findingCount` is what the view returns, and the `baseline` counts give the
   whole. Filtering happens before the 200-finding limit, so a library carrying thousands of accepted
   findings still returns the few new ones.

   The classification is the desktop app's. "Touched" means changed in the working copy and not yet
   committed, re-read on every call. That is not what `mlqt check --baseline` means: there, a finding
   is touched debt only when `--changed-from` names a commit the change is measured from, so the two
   can disagree about the same finding. With no baseline, no finding has a status and every view
   returns everything.

   `baselineWarnings` says when the statuses are less than they look:
   - **The baseline could not be read**, a merge conflict in it for example. Its classes then have
     no status, and `new` returns every one of their findings.
   - **The baseline was taken with different rules.** A rule enabled since then reports the findings
     it had all along as `New`, so they are not what the change introduced. `mlqt baseline update`
     records the current rules.

7. **Edit surgically.** `mlqt_edit_class` changes part of one class with a list of operations, all or none: usually `replace`, of text that occurs once in the class (or every occurrence, with `all: true`), and element operations that do what a text patch cannot — `add_connection` refuses incompatible connectors and draws the line, `remove_component` takes the component's connections with it. `mlqt_write_class` writes whole classes, and `mlqt_refactor_class` renames, moves or deletes one with every reference rewritten. Every edit is parse-checked with rollback, refuses read-only files, and can be previewed with `preview: true`.

## Tool names

**Every tool name starts with `mlqt_`** (since 2026-10-07). A Modelica simulator's MCP server usually
has tools of the same names — OpenModelica's has a `load_library` and a `list_classes` that do
something different from MLQT's — and an agent with both connected confused the two: a client that
does not namespace tools by server puts both in one list, and in every client the prose that says
"call load_library" is ambiguous.

**There are 16 tools since the release that carried B503**; before it there were 66, and
[Moving from the 66 tools](#moving-from-the-66-tools) maps each to its replacement. If you allowed
tools by name in your client's permission settings, update those names.

`mlqt_edit_class`'s operations are named after the tools they replaced, and an operation written with
the old tool's `mlqt_` prefix is accepted too, so an agent that has seen one still gets there.

## Loading dependencies

A library resolves only beside the libraries it uses. Without them, types stay unresolved, and an agent falls back to reading the MSL straight from a simulator's install folder. `mlqt_load` loads them for you.

**First, the libraries you name.** Pass the paths of every library the user's simulator has loaded, in one call. They are loaded first, as given, so that MLQT has the versions the simulator has.
- With OpenModelica, `getLoadedLibraries()` lists them.
- Dymola cannot say what it has loaded. If the user loads their libraries with a startup script, pass the script as `script`. It is **read, not run**. The libraries opened by its `openModel`, `openModelFile` and `import` lines are loaded, following its `cd`, `RunScript`, `AddModelicaPath` and MODELICAPATH changes. A backslash in a path is a folder separator, as Dymola reads it. A path built from string variables and `getEnvironmentVariable` is worked out. A call to a function in a library the script opened, such as a small loader library the user keeps, is followed. Its inputs are bound to the call's arguments or their defaults, and the `if` branches its Boolean inputs pick are taken. Other functions of the same library are followed, five deep at most. Anything that can't be worked out, whether a loop, a condition on a number or a computed path, is listed with its file or function and line rather than guessed at. Lines that load nothing, such as `Advanced.*` settings, are listed as ignored.

A path holding no `package.mo` of its own - a Git or SVN working copy, or a folder of libraries - is loaded as a repository, so its `.mlqt/settings.json` and its changes are known; every library in it counts as one you named. The settings are read when the repository is loaded, and again by `mlqt_session`'s reload, which takes up a change made outside the server - in the desktop app, by hand, or by a pull or branch switch - and says whose settings changed. A file that no longer parses leaves the settings in use as they are. A folder with no library in it at all is reported, not loaded. `discoverOnly: true` lists a repository's libraries and loads nothing.

A library you name replaces a copy an earlier search loaded. Two copies you named yourself need `replace: true`, because then you have to choose. A library the host supplied counts as one you named. An encrypted build of the release the host supplied never replaces it, even with `replace: true`: the supplied copy is the vendor's own description of that release, which MLQT can only approximate from the build's help pages. This holds for each library in a folder of libraries or a working copy too, and a library is known by the name its files declare, not by its folder's name. An encrypted build of a library whose readable source is loaded is not another copy: the source is used, and the answer says so. Every library that another copy takes the place of is listed under `replaced`, and a copy that fails to load leaves the one it was replacing loaded.

**Then what they use.** With `withDependencies` on (the default), each library their `uses` annotations name that nothing has loaded is looked for, in this order:
1. the folder holding the library that needs it, then its repository's root;
2. the simulation tool's library folders, for the `tool` named, with the release it runs - `"Dymola 2026x Refresh 1"` or `"OpenModelica 1.27.0"`:
   - Dymola: `<install>/Modelica/Library`;
   - OpenModelica: the user's library folder (`%AppData%\.openmodelica\libraries`, `~/.openmodelica/libraries`), or `OPENMODELICALIBRARY`; and an older install's `<install>/lib/omlibrary`, where it exists.

   **Name the release** the simulator runs - the one its own MCP server was told to open. MLQT then searches that install, found by its folder name (`Dymola 2026x Refresh 1`, `/opt/dymola-2026x-x86_64`, `OpenModelica1.27.0-64bit`), and refuses a release that is not installed, naming those that are, rather than search another release's MSL. An OpenModelica install whose path names no version, such as Linux's `/usr/bin/omc`, is taken and the answer says it could not be checked. With a bare `"dymola"` or `"openmodelica"` the install is `toolInstall` if given, else (for Dymola) the one running now, else the one in the desktop app's External Tools settings, else the newest found. The answer says which (`toolInstallChosen`), because the newest Dymola on a machine need not be the one the simulator is running; when the newest was taken it names the other installs, and says so when the newest is a beta. When it is not the one in use, name the release in `tool`; the answer for a guessed install says so too. `toolInstall` is for an install in a folder of its own choosing. A load naming another install than the session's last search used unloads the libraries that search found, and those a startup script's `import` or `openModelFile` by name found in the old install's library folder - not those you named by path - and searches again from the new one; the answer lists each that moved under `replaced`, and says which it no longer finds. The settings file is only read, never written;
3. the folders a startup script added to its ModelicaPath, when one was given;
4. MODELICAPATH.

**Which copy is taken:**
- The exact version asked for wins. Of two copies of one release, the larger build wins, so `Modelica 4.1.0+maint.om` is taken over `Modelica 4.1.0`.
- Failing that, the newest copy whose `conversion(noneFromVersion=...)` names the version asked for.
- Failing that, nothing is loaded, and the answer lists every copy it saw.
- When `uses` names no version, the first folder holding a copy wins, and in it a copy whose name carries no version, else the newest.
- A search never replaces a library already loaded. If a loaded version differs from the one asked for, the answer warns. A library you named is kept, because it is what the simulator uses.

The answer names each library, its version, its path, whether you named it or the search found it, where, and by which rule.

## A server that outlives a conversation, or serves several

An MCP server runs as long as its client keeps it. Claude Code keeps its servers across `/clear` and a new session in the same process, and the desktop app across its sessions, so an MLQT server can hold what an **earlier conversation** loaded. Subagents of one session use its servers, and so may sessions of one app running at once, so a server can also be **shared by tasks working at the same time**. MCP gives a server no conversation id, so MLQT cannot tell these apart. What it does instead:
- **Every library says when it was loaded** (`loadedAt` in `mlqt_session`'s answer), so an agent can see that what is loaded predates it.
- **A second copy of a library is refused, and the refusal says why.** MLQT holds one copy of each library, and a class id does not say whose. The refusal says when the loaded copy came in, that it may be another task's or an earlier conversation's, and that replacing it moves every later edit to that library's classes - the other work's included - onto the new copy. Pass `replace: true` only when the conversation loaded the other copy itself, or the user says so. This holds whatever the copy's folder is called: a clone in `MyLib-copy` is recognised as `MyLib` once loaded.
- **A reset goes back to empty**: `mlqt_session` with action `reset`. Every library and repository is unloaded and the findings and analysis are forgotten. A library a host supplied from memory is kept, since only the host can supply it again.

**Calls sent together are taken in the order they were sent.** An agent sends the tool calls of one message at once, and the calls that only read - reading a class, drawing a diagram, finding, browsing, listing findings, the session's status - run side by side. Every other call (a load, a reload, an edit, a check) waits for the calls before it and runs alone, and a call sent after it waits for it. So a diagram sent in the same message as a reload shows what the reload read. Before this, it could be drawn while the reload had the library's classes out, and their components came out as dashed boxes, as though their types were not loaded.

**Stopping a long call frees the session.** When the agent's client cancels a call (MCP's `notifications/cancelled`, which a client sends when the call it is waiting on is stopped), a load, reload, check, dependency question, library format or rename stops at the next point where nothing is half done: between libraries, between batches of classes, between files. The calls after it then run at once instead of waiting for it to finish. What a stopped call had finished stays: libraries it loaded stay loaded, files it formatted stay formatted. A stopped check records no findings, and a stopped analysis is run again by the next call that needs it.

**Tasks that edit their own copies of one library at the same time each need a server of their own** - a separate `claude` process for each. Sharing one server, they share one copy (B505).

## Working beside a simulator

MLQT checks Modelica **source**; it does not compile or simulate it. To close the loop, connect a
simulator's MCP server (OpenModelica, Dymola) beside this one. The two divide the work:

| | MLQT | The simulator |
|---|---|---|
| Owns | The `.mo` files: reading, writing, refactoring, formatting | Translation: compiling, instantiating, simulating, results |
| Checks | Style, spelling, references, connector compatibility (`mlqt_check`) | Types, units, equation balance (its `check_model` or equivalent) |
| Loads a library | By **path**, into MLQT (`mlqt_load`) | Usually by **name**, into the simulator (its `load_library`) |

They are two separate sessions over the same files, and neither sees what the other has loaded.
**Every library has to be loaded into both**: an agent that loads the MSL with the simulator's
`load_library` and then searches with `mlqt_find` is searching an empty MLQT. The server says
so where it matters most — every tool called on an empty session answers that a simulator's load does
not count here, and how to get the path: a simulator that has the library loaded knows where it came
from, and in OpenModelica `getLoadedLibraries()` lists each library with the directory
`mlqt_load` takes. For the MSL that is three — `Modelica`, `Complex` and `ModelicaServices`.

The loop the server's instructions and its `simulators` guidance topic teach an agent:

1. Read and edit with MLQT. The change is written to disk.
2. Load or reload **that file** in the simulator — a simulator does not see an edit until it re-reads it.
3. Check or simulate there, and read its errors.
4. Fix with MLQT, and go back to step 2.

An agent must not author a model by sending it to the simulator as a string (OpenModelica's
`load_string`, or a raw scripting command): the model then exists only in the simulator's memory, is
never written to your library, and MLQT cannot see, check or format it. And if the simulator, or
anything else, writes a `.mo` file, `mlqt_session`'s reload brings MLQT up to date.

The server does not watch your files, and it composes every edit from the text it read. So a tool that
would write a file changed on disk since MLQT read it — by an editor, a script, `sed` or a pull — refuses
and names the file rather than putting the old text back; reload, read the class again, and repeat the
edit. Importing with `mlqt_write_class`'s `importFrom` reads the files as they are now, so a file a
generator rewrote in place is adopted, not refused.

## Making an agent reach for it

An agent always has its own tools for reading and editing files, and prefers them by default; the
server's instructions say when to use these instead, and why, but a client may give a server's
instructions less weight than its own. If an agent in your project keeps editing `.mo` files as
text, say so in the instructions your agent reads for that project — `CLAUDE.md` for Claude Code,
`AGENTS.md` for most others:

```markdown
## Modelica

This project's Modelica libraries are edited through the MLQT MCP server. For any `.mo` file, find
classes with `mlqt_find`, read them with `mlqt_get_class` (several at a time) and change them with
`mlqt_edit_class`, `mlqt_write_class` or `mlqt_refactor_class` — never with file read/edit/write
tools, grep or shell commands. Load the libraries first with `mlqt_load`, dependencies included.
To check that a model compiles or to simulate it, reload the edited file in the simulator's server
and use its check; `mlqt_check` is a style check only.
```

To see whether it is working, turn on the [tool-usage log](#reviewing-how-an-agent-worked-tool-usage-log)
and give an agent a task that changes a model. The log records only this server's calls, so it
answers by absence: a model that changed with no `mlqt_` edit in the log was changed with something
else.

## What the tools cover

The server exposes 16 tools. The full list, with each tool's arguments, is in [MLQT.McpServer/README.md](../MLQT.McpServer/README.md):

| Work | Tools |
|------|-------|
| **Session** | `mlqt_load` takes library paths, a working copy or a startup script, and then finds what they depend on: beside them, in the simulation tool's library folders, and on MODELICAPATH, choosing the version their `uses` annotations ask for (see [Loading dependencies](#loading-dependencies)). `mlqt_session` says what is loaded and when, and unloads, reloads from disk or resets; a reload lists under `replaced` any library another copy took the place of, as `mlqt_load` does. `mlqt_create_library` starts a new project, refusing a name already loaded until that library is unloaded |
| **Read** | `mlqt_find` finds classes by name, documentation prose (every word of the query, in any order; a `"quoted phrase"` as written), shape, or **a line of their code** (`match: code`), covering every loaded library: code search is the one to use instead of grep, and names the innermost class for each line, with its file line. `mlqt_browse` walks the package tree. `mlqt_get_class` reads up to 20 classes in the views asked for. Its documentation view is Markdown by default: the paragraphs, lists, tables, links and code blocks of the `Documentation` HTML are kept, a `modelica://` link to a class keeps its scheme so the agent can read that class next, and a resource that exists on disk is given as its file path (`documentationFormat: html` for the HTML itself, `text` for its words alone). It gives each base class's documentation too, nearest base first and labelled with its class. It skips bases with none and icon classes (over MSL that leaves 1,513 of its 6,486 classes with base documentation, the median 431 characters), names a base whose library is not loaded, names the rest when a long chain reaches its size cap, and gives a base shared by several classes in one call once (`includeBaseDocumentation: false` for the class alone). `mlqt_get_diagram_image` draws a class's diagram |
| **Write** | `mlqt_edit_class` changes part of one class with a list of operations, all or none: `replace` of text that occurs once (or every occurrence, with `all: true`), and the element, diagram, documentation, suppression and spelling operations. `mlqt_write_class` writes several whole classes in one call, creating each, or replacing it with `replace: true`; with `importFrom` (a `.mo` file or a folder of them, such as a data generator's output) and `importInto` (a package stored as a folder) it imports classes written outside MLQT instead — each into a file of its own with the package's `within` clause (a header comment above it kept), formatted by the repository's rules where its settings apply them, and listed in `package.order`, all or none (a write that fails partway puts back what it had written), and reloaded. A file already as it would be written is left untouched, so importing a package's own folder after a generator rewrote part of it changes only those files. `importFrom` is a full path. `mlqt_refactor_class` renames, moves or deletes a class with every reference rewritten, and with `rename_component` renames a parameter, constant, variable or connector with every place that names it — in derived classes, through components, in modifications and named arguments — refusing a name already declared there. A `replace` whose old text is not found as written is looked for again ignoring differences in white space and line breaks — formatting reflows a class, so text copied before a format still matches — with strings matched exactly and the answer noting it — and then allowing for the annotations `mlqt_get_class`'s source view hides by default, so text copied from that view matches and the annotations it did not show are kept where they were; it can be limited to whole words (`wholeWord: true`), and an edit that would declare a name twice is refused. `mlqt_format` formats a class's file, a whole library, or text; a class or library from a repository is laid out as the repository's settings say (one of each section, imports first, components before classes, declaration order), and an option passed overrides only itself |
| **Check** | `mlqt_check` runs the style, spelling, reference and resource checks on a class, a library or text (given none, every library of your own that is loaded). **Only Modelica source you work on is checked**: a library loaded for reference or a read-only one (encrypted, or supplied by the host) is left out of a check with no target, and naming it, or a class in it, is refused with how to check it instead - load its source as a library of your own. `mlqt_list_findings` pages through what the style check found. Both narrow to one rule (`ruleId`, or the start of one such as `MLQT.Diagram.`) and one class or package (`classPrefix`), and `summary: true` counts the findings by rule and by class instead of listing them, which is where to start on a library. Style and spelling each return at most 200 findings, with the full count and `truncated`, and the checks in a reply share `maxCharacters` (30,000 unless asked otherwise) - style, spelling, references and resources, in that order, each getting at least 2,000 and saying when that cut it - so it fits what an agent's client accepts; spelling is not recorded, so for the rest of a library's misspellings check its classes one at a time. `mlqt_style_settings` reads or changes a repository's rules and its accepted spellings — `acceptSpellings` adds words the spell check accepts in every class of every library in the repository (its committed `.mlqt/dictionary.txt`, which the desktop app and `mlqt check` read too), `removeSpellings` takes them out, and `accept_spelling` in `mlqt_edit_class` remains for a word right in one class only. For rules it merges, so name only the rules you are changing — it writes the repository's committed `.mlqt/settings.json`, so an agent that sent a whole object to change one rule would rewrite the lot |
| **Analyse** | `mlqt_dependencies` answers what classes use and what uses them, transitively if asked, for class ids, a working copy's changes or a revision, or a resource file. It runs the dependency analysis itself |
| **Guidance** | `mlqt_get_guidance` gives task recipes by topic |

## Checking that types resolve

`mlqt_check` with `checks: ["references"]` reports the component types and `extends` base classes that
do not resolve to a loaded class: a misspelt `Modelica.Blocks.Sources.Sinee`, or a library that was never
loaded. Give it `classId` for one class (a package is checked with every class inside it) or
`libraryId` for a whole library: one call covers them all. Each unresolved reference names its class,
its line in the class's source, and its file and line on disk; the list is ordered by class and paged
with `limit`/`offset`, and `unresolvedCount` is the total. Classes whose source would not parse are
listed in `unreadable` rather than skipped silently. Load the libraries the code depends on first, or
every reference into them is reported.

The style setting `validateModelReferences` is a different check, despite its name: it reports
`modelica://` links in strings such as documentation HTML that name a class MLQT can tell is not
there. A link into a library that is not loaded is not reported, since MLQT cannot tell whether it
is broken. Type references in code are `checkUndeclaredNames`'s
(`MLQT.Reference.Undeclared`). The setting keeps its name because it is what each repository's
`.mlqt/settings.json` stores; its description in the tool schema says what it does.

## When edits are written formatted

**A whole class written with `mlqt_write_class` is always formatted**, whatever **Apply formatting rules** says: the agent has finished composing it. It is laid out by its repository's layout options, and where they are all off - the default settings, or a library in no repository - each line is laid out and nothing is reordered. The answer's `note` says when the layout options are all off, and when **Apply formatting rules** is off, because then the edits that follow are not formatted. Classes brought in with `importFrom` are formatted the same way, so the tool writes every class alike however it arrived.

Edits are formatted only where the repository formats its writes: its settings have **Apply formatting rules** on, which they do not unless someone turns it on. `mlqt_load` and `mlqt_session` say which repositories those are (`formatsWrites`). There, `mlqt_edit_class` and a move with `mlqt_refactor_class` write the changed file already formatted with that repository's rules — the same rules, and the same whole-file formatting, the desktop app applies to a file that has changed. A `preview` shows the file formatted, as it would be written, and there is no need to call `mlqt_format` after an edit. An `mlqt_edit_class` call is formatted once, after its last operation, so a `replace` later in the call can name text an earlier operation wrote exactly as it was written.

Everywhere else, `mlqt_check` still judges the layout rules the repository turns on, so a class written with its imports after its `extends` is reported, and `mlqt_format` is what fixes it. When `mlqt_check` or `mlqt_list_findings` reports layout findings on classes whose writes are not formatted, its `note` says so and why. An agent that took writing to format everything — the guidance used to open with "edits format themselves" — wrote class after class into a repository that did not, and called `mlqt_format` before every commit to catch up.

An edit's file is written as composed instead — compact, as the operation built it — when the library came from no repository (there are no rules to apply), when the repository does not apply its formatting rules, and when a class in the file is excluded from formatting (`__MLQT(format=false)`, `preserveOrder=true`, or the repository's excluded list). A rename, a delete and a spelling correction change names and text in place, and are not reformatted.

**A library made with `mlqt_create_library` belongs to the folder it is created in, as a repository.** If that folder has a `.mlqt/settings.json`, its settings apply from the first class, whether or not the repository is loaded; if it has none, one holding the default settings is written there, so `mlqt_style_settings` can change them straight away. Only the new library is loaded, not the folder's other libraries, and `mlqt_session`'s reload re-reads only the libraries loaded from it. A folder inside another repository's folder is refused, because the repository would not see a library at that depth: create it in the repository's folder. So is a library folder (one holding a `package.mo`) or any folder below one, whose subfolders are that library's packages. The default settings turn no style rule on and leave `ApplyFormattingRules` off, and whenever they are written into a new file - by `mlqt_create_library`, or by `mlqt_load` loading a folder that had none - the answer says so and names `mlqt_style_settings` as the way to turn rules on. `mlqt_check` says it too: a style check made with settings that turn no rule on looks for parse errors only, and its `note` says so, naming the libraries concerned when it checked several. Until formatting is turned on everything written is written as composed; `mlqt_format` formats it all the same - `ApplyFormattingRules` decides only whether a class is formatted as it is written, never whether a format you ask for happens: run it on the library once its classes are written. It lays the code out by the repository's four layout options (one of each section, imports first, components before classes, declaration order), and the defaults turn none on; then it lays out each line and reorders nothing, and its `note` says so. `mlqt_format` with `preview` writes nothing and says which files a format would change.

## Waiving a rule

`mlqt_edit_class`'s `suppress_rule` writes `__MLQT(suppress="<rule id>", reason="…")` onto a class, or with `component` onto one component — the same annotation the desktop app's Code Review writes (see [Code Review](code-review.md)). The id must be the finding's own `ruleId`, as `mlqt_check` and `mlqt_list_findings` give it, with or without its `MLQT.` prefix, or `*` for every rule; `mlqt_get_guidance("rules")` lists every id with its title. A waiver matches an id exactly, so an id that is not a rule would waive nothing: it is refused, and the answer names the nearest rule ids. Until it was, a guessed `MLQT.Style.NamingConvention` — the rule is `MLQT.Naming.Convention` — was written into the class and did nothing. To find such a waiver written before then, search the code for `suppress=` with `mlqt_find`'s code match.

## Automatic diagram connections

When you position components on the diagram with `mlqt_edit_class`'s set_component_placement, the server automatically draws the connection lines: a `connect(...)` ending on the component you placed, whose other end is placed too, gets (or has refreshed) a `Line` annotation routed **orthogonally** between the two connector positions, coloured by connector type. add_connection draws the line of the connection it adds in the same way. It is enough to position the components — no separate call is needed.

**A routed line goes round what is in the way.** It leaves and enters each connector the way the connector faces, keeps out of every other component, never runs along the line of a connection it is not joined to, crosses one only where it must, and puts its bends on the diagram's grid (the `grid` of its `coordinateSystem`, else 2) with as few bends as it can. A feedback line goes below the forward path. Once routed, a line is moved sideways into the middle of the gap it runs through, so it does not run against a component's edge or right beside another line, and several lines through one gap are spread across it; a move never takes a line through a component, onto another line or across one more line. A component's connectors are part of it, including those placed outside its icon's extent, so a line meets each from outside and never runs between them and the icon. Lines joined to the same connector share a trunk, as a fan-out is drawn by hand: a new line runs along one already drawn for as long as that is on its way. Lines to different signals of an expandable bus are different connections: each takes its own path and arrives at its own point on the bus, a grid step from the next, on the side it comes from and in the order the lines come in; only lines to the same signal share. Two lines that would still cross are swapped where drawing them the other way round crosses less. Each line is routed against everything already drawn, in the order the connections are added, so add connections after placing the components they pass, and a fan-out's shortest connection first. If no way round is found, the line is drawn as though nothing were in the way, and add_connection's answer says so; it also says when the only way round the components lies along another connection's line. `mlqt_get_diagram_image` draws a connect that has no `Line` the way route_connections would write it, routing those together, shortest first, and marks with a dot each point where a fan-out's lines part. The dot is only in the picture; nothing is written into the class for it.

**Routing lines again, and setting one by hand.** Two operations change lines without moving anything:

- **`route_connections`** routes lines again. `{portA, portB}` routes that connection and `{name}` every connection ending on that component, whatever their lines are now. Given neither, it routes only the lines that break a rule: one through a component, one along another connection's line, or a connection with no line or no points. Every sound line stays as written, whether you drew it or the library did. A line with an end off its connector, or a diagonal segment, is left too, and the answer names each one: route it with `{portA, portB}`, or its component's with `{name}`. The lines are routed shortest first, so a fan-out's lines share a trunk, and then any of them that crosses another is routed again against all the rest, and kept where it crosses fewer, so the first line's choice of way round does not force a later one across it. The answer lists each line it changed, any it could find no way round for, any it left alone (one inside a `for`, `if` or `when`, a smoothed line, a line whose points are not plain numbers), and any rule a changed line still breaks.
- **`set_connection_points{portA, portB, points}`** writes a line's points as you give them, `[[x, y], ...]`, so a route can be fine-tuned without a `replace`. Only `points` changes; the colour, thickness and the rest of the `Line` stay, and a connection with no `Line` gets one coloured by its connectors. If the line then breaks a rule, such as an end off its connector or a diagonal segment, it is written anyway and the answer says what is wrong. A connection written twice has both its lines set. A connection inside a `for`, `if` or `when` is set too, and the answer reminds you that its one line is drawn for every index or branch, and that `routeFaults` does not judge it. A `Line` written as something other than `Line(...)` has no points to set, and is refused.

**Only what an edit touches is changed.** add_connection draws only the connection it adds; set_component_placement changes only the lines of connections ending on the component it moves; remove_connection removes its own and nothing else. If you move a component onto another connection's line, that line is left as it is, and the answer names it so you can run `route_connections` to mend it. Every other line is left exactly as written, so a library's hand-drawn lines, and lines you have improved from the default route with a `replace`, survive later edits. A changed line keeps its colour, thickness and anything else it says; only its `points` change. Because a move rewrites those lines, a `replace` of one of them later in the same `mlqt_edit_class` call no longer finds its text, and the whole call fails: the error says an earlier operation changed it. Put the `replace` before the move, or make it a call of its own.

**Routes are what a person would draw.** The router never runs a line back over itself: two connectors facing each other closer than the short lead it gives each are joined directly, and where one end leaves sideways and the other up or down it turns at the corner that does not double back. A line moved with its component loses any point repeated where it stands, and any spur it would go out along and straight back.

**The layout view says what is wrong with the lines.** `mlqt_get_class`'s layout view carries `routeFaults`: for each of the class's own connections (and a base's connection whose line runs through a component of this class, below), what is wrong with the line it is drawn with, judged against the diagram `mlqt_get_diagram_image` draws. A fault's `kind` is `throughComponent` (a segment crosses a component's box, named in `other`), `onAnotherLine` (a segment lies along the line of a connection not joined to this one, so the two read as one; `other` is that `connect`), `endOffConnector` (an end is not where its connector is drawn; `other` is the port), `diagonal`, or `noLine` (both ends are placed but the connect has no `Line`, so other tools draw nothing for it). `detail` gives the coordinates. Connections joined through a shared connector are one connection here, so a fan-out drawn along one trunk is not a fault, and a line may leave a connector that sits inside its own component by the component's nearer edge. A line within one unit of a component's edge runs along the edge, not through the component, as an end within one unit of its connector is on it. What MLQT cannot see is never a fault: a component whose class, or a base of it, is not loaded is not in the way and its connectors are not judged, nor is a connector whose class is not loaded, or one of a replaceable component, whose redeclaration decides where it is. A smoothed line (`smooth = Smooth.Bezier`) is judged only at its ends, since its points are a curve's control points rather than where it runs. A connect inside a `for`, `if` or `when`, a line whose points are not plain numbers and a base class's lines are not judged, with two exceptions, because each is something only this class can mend. A line of its own lying along a base's line is `onAnotherLine`, naming the base's `connect`. A base's line running through a component this class declares is `throughComponent`, reported under the base's `connect`, and the fix is to move the component.

**A base class's diagram is fixed.** The components and lines a class inherits are in the way of every line it routes, and are never moved or rewritten: only the class's own connections are routed, `route_connections` included. `{name}` may name an inherited component, and routes the class's own connections to it. An inherited component cannot be moved with `set_component_placement`; the error names the class it comes from. Moving a component of its own onto a base's line leaves that line as it is, and the answer says to move the component off it. An empty list means every line is sound.

**A port reached through a replaceable component is not judged.** `driver.stepped`, where `driver` is replaceable, is whatever the redeclaration makes it, and that can be written in an `extends` modifier or in the modifier of the instance holding it. add_connection adds the connection with a note saying it could not verify the port, just as the incompatible-connections rule leaves it to the redeclaration.

**A turned component is written with its `origin`.** set_component_placement's `x1..y2` box is the component before it is turned, and it is turned about the box's centre: the centre is where it ends up, and a quarter turn swaps its width and height (a 40×20 box at `rotation=90` covers 20×40), so only a square box is exactly where it ends up. With a `rotation`, the placement is written the way Dymola and OMEdit write one: an extent centred on `{0,0}`, the rotation, and the box's centre as `origin` (the box `{{-10,-40},{10,-20}}` turned 90° is `extent={{-10,-10},{10,10}}, rotation=90, origin={0,-30}`). Modelica turns a component about its `origin`, which is `{0,0}` when none is written. So an absolute extent with only a rotation beside it puts the component somewhere else, turned about the middle of the diagram. Earlier versions wrote that form, and drew it where it was meant to be rather than where other tools put it. A placement written that way now appears in the image where every other tool shows it, and re-placing the component fixes it.

**Moving a component keeps its lines' routes.** Each line ending on the moved component has only that end brought to the connector's new position, and only as many of its other points as keep the line horizontal and vertical where it was: moving a component along its lead changes one point, across it two, and a route drawn round other components is otherwise kept as it was. A kept route that the move makes run through a component or along another connection's line is routed again instead, and the answer names it; a line that already broke that rule before the move is left as it was. Where the line ran straight to a component that did not move, one dogleg goes into it rather than moving that component's end. A move that keeps the component's size and rotation carries each connector by exactly the move, so this works even where the connector's position cannot be worked out (its type not loaded, say); after a resize or rotation the end goes where the connector is now found, and a line whose connector cannot be found is left as it was. A line with both ends on the moved component moves whole, and a connection with no line yet is routed. Numbers on a line that the move does not change keep their exact text (`-40.0` stays `-40.0`), and a line whose points are not plain numbers (`points=pts`, an expression) is left alone. A `connect` inside a `for`, `if` or `when` that carries a line of its own has that line follow a move that keeps size and rotation; one without a line is never given one.

This applies to a `connect(...)` written directly in an equation section. One inside a `for`, `if` or `when` equation is left exactly as you wrote it: one line in a loop body cannot stand for every index's wiring, and one in an `if` branch would be drawn whether or not the branch applies. If such a connect carries a `Line` of its own, `mlqt_get_diagram_image` still draws it. `mlqt_get_class`'s connections, behavior and layout views all report nested connects, each with `within` naming the branches it is in (for example `["for i in 1:n"]`).

Removing a component with `mlqt_edit_class`'s remove_component also removes every `connect(...)` that names it, nested ones included, and lists them in the result's note — left behind, they would name nothing and the model would no longer translate. Other equations that use the component are left for you to change.

**A class has one annotation, and `set_class_annotation` writes into it.** An experiment, an Icon or a vendor setting added with `replace` as a second `annotation(...);` before `end` would not parse, so it is refused, and the error names this operation. `annotation` is what goes inside `annotation(...)` (the keyword and `;` may be included): a name the class annotation lacks is added, and one it has is merged argument by argument, as Modelica merges modifications, so `experiment(StopTime=10)` changes the stop time and keeps the tolerance already there. A value, such as `graphics={...}` or `info="..."`, replaces the old one whole. `remove` takes dotted names (`["experiment.Interval"]`) and runs first, so removing and giving the same name replaces it whole. An argument left empty goes, and so does an annotation left empty. A class with no annotation gets one before `end`. The external clause's annotation of a function is never written into, and `__MLQT` is left to `suppress_rule` and `accept_spelling`. The answer lists each change.

## Looking at a diagram

An agent laying out a model places components and wires them up, and is then told in coordinates what
it just did. `mlqt_get_diagram_image` renders the class instead: each component drawn with its own type's
icon at its `Placement`, the connection lines between them, and whatever the class draws on its own
diagram layer, returned as a PNG. Overlapping components, a signal running right to left and a
connector left on the wrong edge are obvious in the picture and invisible in the numbers.

What it draws is what a Modelica tool draws, which took getting several things right that are easy to
miss and are invisible until a render is put beside one: a Placement's `extent` is stated **relative
to its `origin`**; the components on a diagram include the **inherited** ones (a block usually gets
its `u` and `y` from a base class and declares no connector of its own) and the **protected** ones
(protection hides a component from the class's users, not from its diagram), and a base's
**connections, diagram graphics and coordinate system are inherited** with them, so `extends PartialX`
is drawn wired; a **connector placed on a
diagram is drawn with its diagram layer, not its icon layer**, which are different drawings; a
component shows **its own type's connectors on its icon**, which is what makes a diagram look wired
rather than like a row of boxes; **line thickness and arrow size are millimetres**, so the units they
come to depend on how far the view is zoomed; and a component placed with a reversed extent is
mirrored, but its label is not. **A redeclared component is drawn as the class it is redeclared to**,
icon, connectors and `%name` alike: a `redeclare` in an `extends` clause or a short class, one in a
class's body (keeping the placement of the declaration it replaces when it states none), and a
replaceable class the component is declared with (`replaceable model Engine = PartialEngine`, then
`redeclare model Engine = Diesel`). What the redeclaration gives the component is what its icon shows:
its label values and which of its optional connectors are there come from `redeclare Diesel engine(k = 7)`,
not from the declaration it replaced. A model built from a template, whose components are declared
against partial classes with empty icons, is otherwise a page of blank boxes. Only when nothing
redeclares a component is it drawn as its declared class. A short class with no icon of its own
(`model Gearbox = Manual`, `connector AliasPort = Port`) is drawn with its base's. `mlqt_get_class`'s
layout view reports the same absolute extents and the same inherited and protected components, and
names the class a redeclaration makes each component (`redeclaredTo`: its id, or the name as written
when that class is not loaded), so the numbers and the picture describe one diagram.

A component's parameters are read the way Modelica reads them — the modification the instance was
given, then the type's own default — and that answers two things at once. A connector declared
`if <expr>` **exists only where that expression is true**, so a component whose optional heat port or
support flange was never switched on does not draw one; and an icon labelled `J=%J` says `J=1`.
`mlqt_get_class`'s interface and elements views report a conditional connector's `condition` too,
because listing it without saying so tells you that you can connect to a port that may not be there.
Where the expression is past what MLQT evaluates, the connector **is** drawn: showing a port that is
switched off is a smaller lie than hiding one that is switched on.

**The interface view is the class's whole interface**, not what its own text declares. Members
inherited through `extends` are merged in and say where they came from (`inheritedFrom`), and
`replaceableClasses` lists the classes a user of the class configures by redeclaration -
`replaceable package Medium` in a fluid base, `replaceable model FlowModel` - with the base they are
declared in. Where a redeclaration between the class and that base changes one, `redeclaredTo` says
what it is now: a `WaterPipe` that `extends Pipe(redeclare package Medium = Water)` still lists
`Medium`, as `Water`, and a template's `replaceable Engine engine` redeclared as `Diesel` in a `Car`
says so on the component. `extends` is the class's own clauses as written; `bases` is every base,
nearest first, and `unloadedBases` names any that is not loaded, so a short list does not read as
complete. A class recovered from an encrypted library's documentation is given what its readable
bases declare and the documentation left out.

`mlqt_get_class`'s elements view also reports what an instance is given that is not a value. `arraySubscripts`
are a component's dimensions as written (`Real[2] x[3]` is `[3, 2]`, the declaration's first), and
are null for a scalar. The interface view gives them on every parameter, connector, public component
and function argument, and the layout view on every component, so `RealInput u[nin]` reads as a
vector of ports and `Resistor r[3]` as an array of components;
`redeclarations` lists each `redeclare` its modification makes, keyed by the path to the element it
replaces (`Medium`, or `b.Medium` for `b(redeclare package Medium = Water)`), with the replacing type;
and a nested type alias such as `type Torque = Real(unit = "N.m")` reports `Real` as its `type` and the
modification in `typeModification`.

**`typeModification` changed form on 2026-10-02**, in both `mlqt_get_class`'s interface and
elements views: it is the text as written, with the spaces between its tokens and **without any
comment inside it**. Before, it ran the tokens together and kept the comments - `x(/* note */ unit = "m")`
gave `(/*note*/unit="m")` and now gives `(unit = "m")`, and `b(start = p and q)` gave the unreadable
`(start=pandq)`. An agent that compared it as a string against the old form will see every one change.

Two deliberate differences from a Modelica tool's diagram window:

- **Nothing is clipped.** A viewer scales to the declared coordinate system and cuts off anything
  beyond it. Here the view grows to hold everything drawn and the declared canvas is outlined, so a
  component placed off-canvas is the first thing you see rather than the one thing you cannot.
- **A component whose type is not loaded is still drawn**, as a dashed box carrying its name. "This
  library is not loaded" and "there is no component here" must not look the same.

Labels differ from a Modelica tool's in two smaller ways: a `%parameter` value is shown **without
its unit** (`J=1` where Dymola writes `J=1 kg m2`), and text is **not truncated** to the icon's
width. Otherwise they read as a tool's do. A value naming a constant or an enumeration literal is shown by its last segment —
`controllerType=Modelica.Blocks.Types.SimpleController.PI` reads `PI`, as it does in Dymola — while a
reference to another component's variable, such as `pulse.y`, is shown whole. A reference MLQT cannot
resolve is left as written (`%J`) rather than blanked, so a missing value cannot be mistaken for an
empty one.

`mlqt_get_guidance("diagrams")` carries the conventions to lay out by — sizes, the grid, left-to-right
signal flow, and which edge a connector sits on.

## Testing a server manually (McpTester)

[MLQT.McpTester](../MLQT.McpTester/README.md) is a small desktop app, on Windows and Linux, for exercising **any** stdio MCP server by hand. It launches a server, shows the instructions it returned on connect, lists its tools, generates an input form from each tool's JSON Schema, calls the tool, and shows the result. It is the quickest way to try the MLQT server's tools without wiring up a full AI client, and it **displays image content rather than describing it** — so `mlqt_get_diagram_image` shows you the diagram, which is the only way to judge whether a layout is right.

```bash
dotnet run --project MLQT.McpTester/MLQT.McpTester.csproj
```

The **Use MLQT server** button fills in the MLQT server it finds beside the tester or in the server project's build output for the same configuration, and is disabled when it finds none; otherwise type the path to wherever your server actually is — the installed paths are under [Install](#install) above. A field whose schema declares a default starts filled with it. Optional booleans render as a three-way selector — `(default)` / `true` / `false` — so an unset tri-state parameter (such as `mlqt_find`'s `hasExperiment`) is omitted rather than sent as `false`.

## Reviewing how an agent worked (tool-usage log)

The server can record every tool call — name, arguments, duration and whether it errored — as one JSON object per line in `%LocalAppData%/MLQT/mcp-tool-usage.jsonl`. This is useful for reviewing how an agent used the server (for example, whether it relied on the compact views or asked for full source).

Tool-usage logging is **off by default**. To turn it on, create a file named `mcp-tool-logging.enabled` in `%LocalAppData%/MLQT` (the same folder the log files are written to) and restart the server — the file can be empty; only its presence matters. To turn logging off again, delete that file. When logging is enabled the server prints the log path to stderr at startup; when it is off it prints a reminder of the file to create.

The `MLQT_MCP_TOOL_LOG` environment variable overrides the marker file: set it to a path to force logging on at that path (regardless of the marker file), or to `off` to force it off.

## Measuring how well the toolset works (evaluation harness)

The log above says what one agent did; `build/mcp-eval.py` says how well agents do **across a fixed set of tasks**, so a change to the toolset — a description reworded, two tools merged, one removed — can be judged by the numbers rather than by impression. It runs each task in [TestFixtures/McpEval/tasks.json](../TestFixtures/McpEval/tasks.json) headless through Claude Code (`claude -p --output-format stream-json`) against a fresh copy of a small fixture library, with this server as the only MCP server and its tool-usage log pointed at that run. It then checks the files and the answer, and reads the transcript for what the agent did.

```bash
python build/mcp-eval.py check-tasks                     # free: proves every task fails before it is done
python build/mcp-eval.py run --msl <MSL>/Modelica --label baseline --repeats 3 --parallel 3
python build/mcp-eval.py compare McpEvalRuns/<baseline> McpEvalRuns/<candidate>
```

`--msl` (or `MLQT_EVAL_MSL`) is the directory holding the Modelica Standard Library's `package.mo`. The server is the newest build under `MLQT.McpServer/bin` unless `--server` names one, so **build it first**. Each run folder in `McpEvalRuns/` (git-ignored) holds `report.md`, `results.json`, and per run the prompt, the transcript, the server's log and the diff the agent left.

The report gives, per task and over all of them:

| Measure | What it says |
|---|---|
| **Pass** | every check of the task held — the files changed as asked, or the answer named what it should |
| **Calls / MLQT** | tool calls in all, and those to this server. Many redundant calls point at a tool returning too little or needing a mode it lacks |
| **Errors** | tool results flagged as errors. Many for invalid parameters point at a description or schema |
| **Bypass** | calls to the agent's own file tools (Read, Grep, Glob, Edit, Write). The work directory holds only Modelica, so each is Modelica read or changed without MLQT |
| **Expected tools** | whether the agent reached for a tool the task was written for (`expected_tools`, alternatives separated by `\|`). Informational: a different route that passes is not a failure |
| **Tokens, seconds, cost** | from the run's final `result` event |

and, per tool, its calls, errors, mean result size and mean server time, plus the **tools no run called**.

Each run calls the model and is charged: a task costs roughly $0.20–0.40 at the default model, so all eighteen tasks three times is around $15. `--tool-search false` loads every tool definition up front instead of on demand, which is the setting to compare a large toolset against a small one under. `--server-env KEY=VALUE` (repeatable) sets an environment variable for the MLQT server, so one build can be run in two configurations. `--setting-sources` defaults to `project`, which leaves your own Claude Code settings and hooks out of the run. `--tasks` runs only the task ids named (comma-separated), `--model` picks the model, `--timeout` (default 600 seconds) kills a run that takes longer, `--keep-work` keeps each run's work directory, and `python build/mcp-eval.py report McpEvalRuns/<run>` rebuilds a run's `report.md` from its `results.json`.

**A new task needs checks that fail before it is done** — `check-tasks` runs every task's checks against the untouched fixture with an empty answer and fails if any task passes there, since a check that holds before the agent starts measures nothing.

### Real-world scenarios

[TestFixtures/McpEval/scenarios](../TestFixtures/McpEval/scenarios/README.md) holds two scenarios, one with Dymola and one with OpenModelica, cut down from real model-building sessions to 30–60 minutes each. They are run by hand in a fresh session, with the MLQT log pointed at the run, and read with `analyse --dedicated`. Their README says how. Each has a *Done when* list and a results table, so runs on different builds can be compared.

### Analysing real sessions

The tasks are small and fixed; real work is neither. `analyse` reads sessions as Claude Code saved them — `~/.claude/projects/<folder>/<session id>.jsonl`, with each session's subagents in `<session id>/subagents/` beside it — and reports the same per-tool figures as a run. Since there is nothing to check, it reports no pass rate. It calls no model.

```bash
python build/mcp-eval.py analyse --project C:/Projects/MyLib --latest 3 \
    --server-log %LocalAppData%/MLQT/mcp-tool-usage.jsonl --library-dir C:/Projects/MyLib
python build/mcp-eval.py analyse <session>.jsonl [<session>.jsonl ...]   # or a directory of them
```

`--project` picks the newest sessions saved for a folder. The report goes to `McpEvalRuns/<time>-analyse/` and holds:

- **per session:** calls, MLQT calls and their errors, ToolSearch calls, bypasses and tokens;
- **per tool:** MLQT's tools first, with each one's errors, result size and, given `--server-log`, server time;
- **unused tools:** the MLQT tools no session called, from the server's own tool list (it starts the newest build to ask, or `--server`);
- **detail:** each MLQT error, the bypass calls, and each session's MLQT calls in order.

Two things differ from a harness run:

- **A bypass needs a Modelica target.** A real session may also work outside Modelica, so a Read, Edit, Write, Grep or Glob counts as a bypass only when the file or path it is aimed at is a `.mo` file, a `package.order` or under a `--library-dir`. A shell command is judged on its whole text, so its count is approximate. **For a session given only to Modelica work, pass `--dedicated`**: every built-in file or shell call then counts, as in a harness run, all of them are listed with their input, and the call sequences show every call. This is how to see what an agent does for itself that MLQT could have done.
- **The server log is matched by time.** It carries no session id, so two sessions running at once share each other's server times. For a clean comparison, give each experiment its own log with `MLQT_MCP_TOOL_LOG`, set in the server's `env` in your client configuration, and restart the client so the server starts with it.

The server is also tolerant of clients that send boolean or numeric arguments encoded as JSON strings (e.g. `"standalone":"true"`): such scalars are coerced to the type the parameter declares before binding, so a quoted value behaves the same as the bare value. A single string given for a list, such as `"classIds":"P.A"` for one class, is read as a list of one, and a list sent as the text of a JSON array (`"classIds":"[\"P.A\"]"`) as that list.

## When the client says the server disconnected

A client that reports *"Server disconnected"* or *"Server transport closed unexpectedly"* is telling
you the process exited before the protocol got started — which means **MLQT's own log will have
nothing in it**, because the failure happened before logging was set up.

Look in the **client's** log instead, which is where the server's stderr goes. Claude Desktop keeps
one per server at `~/.config/Claude/logs/mcp-server-<name>.log` (`%AppData%\Claude\logs\` on
Windows); Claude Code keeps one per session under `~/.cache/claude-cli-nodejs/<project>/mcp-logs-<name>/`.
The .NET stack trace of whatever went wrong will be in there, above the client's own disconnect
message.

To check the server outside any client, ask it for a handshake directly — this is what the release
build does as a smoke test:

```bash
{ printf '%s\n' '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"manual","version":"1"}}}'; sleep 5; } | mlqt-mcp-server
```

A working server answers with its name and version. The `sleep` matters: a pipe that closes as soon
as the request is written ends the session before the server has replied, which looks exactly like a
server that cannot start.

On Linux, one startup failure has a cause outside MLQT — see
[inotify limits](troubleshooting.md#file-monitoring-stops-working-on-linux-inotify-limits) in the
troubleshooting guide.

## Moving from the 66 tools

Until the release that carried B503 the server had 66 tools; it now has 16. Nothing was kept under
its old name, so a host built on the server, or a client allowing tools by name, moves to the new
names in that release. Each old tool and what does its work now:

| Old tools | Now |
|---|---|
| `mlqt_load_library`, `mlqt_load_repository` | `mlqt_load` with `paths` - a library, its `package.mo`, a `.mo` file, a working copy or a folder of libraries - or `script`. It loads their dependencies too, unless `withDependencies: false` |
| `mlqt_discover_libraries` | `mlqt_load` with `discoverOnly: true` |
| `mlqt_server_info`, `mlqt_list_libraries`, `mlqt_list_repositories` | `mlqt_session` (action `status`, the default) |
| `mlqt_unload_library`, `mlqt_reload` | `mlqt_session` with action `unload` or `reload`; `reset` unloads everything |
| `mlqt_search_classes`, `mlqt_list_classes`, `mlqt_search_text`, `mlqt_search_by_interface` | `mlqt_find` with `match` `name`, `text` or `interface`; `code` is new |
| `mlqt_get_package_tree` | `mlqt_browse` |
| `mlqt_get_class_info`, `mlqt_get_class_source`, `mlqt_get_class_interface`, `mlqt_list_class_elements`, `mlqt_get_class_documentation`, `mlqt_get_class_behavior`, `mlqt_list_connections`, `mlqt_get_diagram_layout`, `mlqt_get_class_resources` | `mlqt_get_class` with `views` `info`, `source`, `interface`, `elements`, `documentation`, `behavior`, `connections`, `layout`, `resources`, for up to 20 `classIds` |
| `mlqt_create_class`, `mlqt_update_class_source` | `mlqt_write_class`; replacing a class needs `replace: true` |
| `mlqt_batch_edit`, `mlqt_add_component`, `mlqt_remove_component`, `mlqt_set_component_modifier`, `mlqt_add_equation`, `mlqt_add_connection`, `mlqt_remove_connection`, `mlqt_set_component_placement`, `mlqt_set_class_description`, `mlqt_set_component_description`, `mlqt_set_class_documentation`, `mlqt_suppress_rule`, `mlqt_accept_spelling_in_class`, `mlqt_correct_spelling` | `mlqt_edit_class`, one operation each, of the same name (`accept_spelling` for `mlqt_accept_spelling_in_class`) and fields, on one class. A batch across classes is one call per class |
| `mlqt_add_extends`, `mlqt_add_import`, `mlqt_add_statement` | `mlqt_edit_class`'s `replace`: these were plain text insertions, and no recorded agent session ever called them |
| `mlqt_rename_class`, `mlqt_move_class`, `mlqt_delete_class` | `mlqt_refactor_class` with action `rename`, `move` or `delete`. It runs the dependency analysis itself |
| `mlqt_format_class`, `mlqt_format_code` | `mlqt_format` with `classId`, `library` or `source` |
| `mlqt_check_class`, `mlqt_check_library`, `mlqt_check_style`, `mlqt_spell_check`, `mlqt_spelling_suggestions`, `mlqt_validate_class_references`, `mlqt_get_resource_warnings` | `mlqt_check` with `checks` `style`, `spelling` (each finding carries its suggestions), `references` and `resources`, on a class, a library or source text |
| `mlqt_get_style_settings`, `mlqt_set_style_settings` | `mlqt_style_settings`: it reads, and writes when `settings` is given |
| `mlqt_analyze_dependencies`, `mlqt_get_dependencies`, `mlqt_find_usages`, `mlqt_analyze_impact`, `mlqt_analyze_change_impact`, `mlqt_get_changed_classes`, `mlqt_find_resource_usages` | `mlqt_dependencies` with `classIds` and `direction` `uses` or `used_by` (`transitive` for impact), `repositoryId` and an optional `revision` for a change, or `resourcePath`. It runs the analysis itself |

`mlqt_create_library`, `mlqt_get_diagram_image`, `mlqt_list_findings` and `mlqt_get_guidance` are
unchanged. Why the set was cut, and what was measured before and after, is in the history of
`Design/mcp-tool-consolidation.md`, the plan for it, retired when it shipped.

## Related documentation

- [MLQT.McpServer/README.md](../MLQT.McpServer/README.md) — full tool list, project layout, and developer notes
- [MLQT.McpTester/README.md](../MLQT.McpTester/README.md) — the manual MCP test client
- [Getting Started](getting-started.md) — setting up MLQT and your first repository
