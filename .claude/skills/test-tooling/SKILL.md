---
name: test-tooling
description: "How to run and judge MLQT's tests and measurements - run-all-tests.ps1 and which suites CI runs, live-tool and svn test filters, the installer smoke tests (publish-tools.sh, package-deb.sh), the coverage ratchet (check-coverage.ps1), the opt-in real-library corpora (fidelity, resolution, supplied-load speed), profiling with dotnet-trace, and mutation testing (run-mutation.ps1, survivor-map.py). Use before running a suite you have not run in this session, when a test needs Dymola, omc or svn, when changing the coverage baseline, after changing ModelicaTokenClassifier or a resolver, when investigating performance, or when judging whether tests check anything."
---

# Test Tooling Skill

Comprehensive tests are required for all classes with the goal being >80% coverage for each class.
The ModelicaParser assembly requires >95% coverage for all classes as this is critical to the project.

Two scripts answer two different questions. Run the first before pushing; run the second when you
have added a class or moved code between them.

## "Do all the tests pass?" — `build/run-all-tests.ps1`

```powershell
./build/run-all-tests.ps1                        # all 10 suites, ~4 minutes
./build/run-all-tests.ps1 -Coverage              # ...with a per-assembly coverage summary
./build/run-all-tests.ps1 -CoreOnly -SkipBuild   # what CI runs, against the current build
./build/run-all-tests.ps1 -Configuration Debug   # Release by default, to match CI
```

It also takes `-ResultsDirectory` and `-ReportDirectory` for where the raw results and the coverage
summary go.

`-Coverage` **reports; it does not gate**, and it measures more than the gate can. Two things are
only visible here: what the classes needing a live Dymola or omc add to `DymolaInterface` and
`OpenModelicaInterface` (the gate measures those two from their tool-free classes only, B438), and the
~8 points the browser journeys add to `MLQT.Shared` by exercising the real UI. With `-CoreOnly` the
two tool assemblies are still in the summary, measured from their tool-free classes and marked so
(B437). Both scripts take their assembly lists from
`build/CoverageAssemblies.ps1`, so they cannot disagree about what "our code" means.

It runs **every** suite, which is more than CI does and more than the coverage gate does:

| | Suites |
|---|---|
| `run-all-tests.ps1` | all 10 — the 7 below, plus `DymolaInterface.Tests`, `OpenModelicaInterface.Tests` and `MLQT.Journeys` |
| CI `build-libraries` (Windows) and `linux-tests` (Linux) | the same 7 on each platform, plus the Dymola and OpenModelica suites **without their tool classes** (B399); `ui-journeys` runs the journeys on both |
| `check-coverage.ps1` | the same as CI's test jobs — the 7, plus the Dymola and OpenModelica suites without their tool classes (B438); the journeys contribute no gated coverage. CI's `code-coverage` job runs it |

The rest of `build-and-test.yml`: `build-libraries` also runs `build/validate-sarif.ps1`;
`linux-tests` also publishes the self-contained `linux-x64` CLI and smoke-tests it; and
`desktop-selftest` publishes `MLQT.Photino` on both platforms, captures the `/selftest` report and
compares it with the recorded baseline (`MLQT.Journeys/DesktopHostConformanceTests`).
`nightly-webkit.yml` runs the journeys against WebKit nightly, and `release.yml` builds the installers
and the `.deb` on a tag (see `RELEASING.md`).

**The suite list is read from `MLQT.slnx`**, not written out in the script, so a test project added to
the solution is picked up without anyone remembering a list. This repository has been bitten by the
same rule having two implementations often enough that a list would be a defect waiting to happen.

**Three suites need something the machine may not have** and are the reason this script exists at all:
`DymolaInterface.Tests` (a live Dymola) and `OpenModelicaInterface.Tests` (a live `omc`) run in CI
**only without the classes that drive the tool**, so this is the only thing that runs those;
`MLQT.Journeys` needs `pwsh MLQT.Journeys/bin/Release/net10.0/playwright.ps1 install chromium` once.
On a machine without Dymola or OpenModelica, use `-CoreOnly`, which runs the two suites as CI does.

**A class that needs a live tool says so with a trait** — `[Trait("Requires", "Dymola")]` or
`[Trait("Requires", "OpenModelica")]` — and CI runs the rest with `--filter "Requires!=Dymola"` /
`"Requires!=OpenModelica"` (B399). Most of the Dymola suite needs no Dymola: wire format against a
fake handler, socket stubs, spawn environment. Each suite's `ToolTraitTests` fails when a class using
the tool's fixture is not marked; a class that starts the tool some other way (`TimeLimitTests`) has
to be marked by hand. `LiveToolTestFilterTests` holds the filter strings to the traits.

**A fourth is partly in that position.** `RevisionControl.Tests` has six classes that need an svn
client — `SvnIntegrationTests`, `SvnIntegrationAdvancedTests`, `SvnMergeCommitTests`,
`SvnIntegrationCreateBranchTests`, `SvnIntegrationRevertTests` and `SvnIntegrationCommitTests` — and
`MLQT.Services.Tests` has one, `RepositoryServiceSvnIntegrationTests` (B471), so CI runs both suites
with a filter that excludes exactly those seven. **A new class that needs svn is named
`SvnIntegration…`** so the filter takes it, and one that needs no client (`SvnBranchPathTests`) is not
(`FullyQualifiedName!~SvnIntegration&FullyQualifiedName!~SvnMergeCommit`), and this script applies
it **only when the machine has no svn**. The filter is the same string in four files and a test holds them together
(`MLQT.Shared.Tests/SvnTestFilterTests.cs`), because it was once the substring `Svn`: that also
excluded six classes needing no svn at all, hid 281 of the suite's 673 tests from every automated
run, and hid a failing one among them (B266). **Classify a test by what it needs, never by what it is
called.**

**Every SVN test builds its own repository** — `TestSupport/SvnTestRepository.cs`, with
`svnadmin create` into a temporary folder, the way the Git tests use `Repository.Init`. It is linked
into `RevisionControl.Tests` and `MLQT.Services.Tests` as `InMemorySettingsService` is, not copied.
The tests once shared one repository and working copy kept at a fixed path on the developer's
machine, and because they commit, two runs at once (two worktrees, two agents) moved HEAD under each
other and failed a test that passed alone (B426); on every other machine they returned before
asserting anything (B471). Never point a test at a fixed repository or working copy on the machine.
The `RevisionControl.Tests` classes CI runs take `SvnWorkingCopyFixture`, which is empty where svn is
not installed, so there they still return early.

**A raw string literal's line endings are the checkout's, and a fixture must never be searched for
one.** `"""..."""` carries whatever the *.cs file* carries — CRLF on a Windows checkout, LF on a
runner with `core.autocrlf` off — so `fixture.Replace("x;\r\n", "")` matches on one platform and
silently does nothing on the other, leaving a test that asserts against an edit that was never made.
Normalise the fixture where it is declared and search for `\n`. The same rule in the other
direction: **never write a path as `@"C:\repo\..."`** — on Linux a backslash is an ordinary
character, so such a path is one segment and every `Path.Combine` against it disagrees. Build test
paths with `Path.Combine` from `Path.GetTempPath()`, and give a VCS a forward-slashed relative path,
which is what Git reports on both. Both of these have shipped green on Windows and failed on the
Linux job — see B255, and again in WP7. **Neither is worth a guard test**: the shapes are
indistinguishable from the forty-odd files that use a drive-letter string as test data or search
text they built with CRLF themselves, so the check would be noise.

**A failure is a failure, whichever suite it is in.** An earlier version excused the tool-dependent
suites by category on the grounds that the machine might not have the tool, and immediately excused a
real one — OpenModelica *is* installed on the main development machine, and a test in that suite
was failing against omc 1.26 (backlog B116, since fixed: the test was wrong about what omc does, and
nobody looked while the category was excused). Excusing by
category hides the thing you wanted to find; `-CoreOnly` is a decision, reading past a red line is
not.

## "Would the installer work?" — `build/publish-tools.sh`

One installer per platform carries the GUI, the `mlqt` CLI and the MCP server, so all three are
published into a **single tree** — they share every assembly below `MLQT.Shared`, and each carries its
own `.deps.json`, so together they cost one copy rather than three.

```bash
build/publish-tools.sh --version 1.2.3 --output publish/win-x64 --allow-missing-svn
build/publish-tools.sh --runtime linux-x64 --self-contained --version 1.2.3 --output publish/linux-x64
```

**The smoke tests are the point of it.** Building an installer around a tree nobody has run is how this
phase produced a host that resolved no web assets (B133) and one that shipped no svn client (B144) —
both of which built, published and installed perfectly. So each tool is asked something only a working
build can answer: the CLI prints its version, the MCP server completes an `initialize` handshake over
stdio, and the GUI runs the **16 `/selftest` probes against the published tree**. That last is the
strongest check available anywhere in this repository — it resolves the RCL assets, runs interop,
renders MudBlazor and exercises settings, logging and the svn locator, in the layout that ships.

Its other options: `--configuration` (Release by default), `--self-test-timeout` and
`--skip-smoke-tests`. `build/package-deb.sh` takes `--version`, `--stage` (the published tree),
`--output`, `--arch` and `--skip-smoke-tests`.

`--allow-missing-svn` is needed locally because the payload is fetched by `build/fetch-svn-tools.ps1`
and is not committed. It defaults to **failing**, so a release cannot ship without the client by nobody
remembering a flag — which is exactly how B144 happened.

**Shell, not PowerShell**, and it is `build/package-deb.sh`'s reason applied to its own input: pwsh is
not installed on a plain Ubuntu desktop, so a PowerShell publish step made the Linux half of the build
unrunnable on an ordinary Linux box even though the packaging script beside it was shell. On Windows it
runs under Git Bash. One consequence worth knowing: `mkfifo` under Git Bash makes an MSYS-emulated fifo
that a native `.exe` cannot read from, so the MCP handshake here holds stdin open with an ordinary
pipeline rather than the fifo `package-deb.sh` uses.

The Windows installer is `build/installer/mlqt.iss` (Inno Setup 6), built from that tree. It refuses to
compile if any of the three tools is missing.

The Linux installer is `build/package-deb.sh`, which takes the same tree and writes a `.deb`.
**Shell rather than PowerShell**: `dpkg-deb` exists only on a Debian machine, and pwsh is not on a
plain Ubuntu desktop, so a `.ps1` would be a packaging script you cannot run on the machine that makes
the package. It applies the same "prove it before shipping
it" rule one layer further out — `publish-tools.sh` proves the three tools run, this proves the
package puts them somewhere they still run from, by extracting it and asking each of them again,
self-test probes included. Run it under `xvfb-run -a` on a machine with no display, or that last and
strongest check is skipped.

Its inputs are in `build/packaging/linux/`. **The desktop entry there is not cosmetic**: on a Wayland
session it is the only thing that gives MLQT an icon anywhere — dock, Alt-Tab and window list — and
it works by being named after the window's `app_id`, which is the GUI executable's file name. Rename
either without the other and the icon silently disappears. `MLQT.Shared.Tests/DebianPackageTests`
holds that chain together, as `WindowsInstallerTests` does for the Inno script.

## "Would the coverage gate pass?" — `build/check-coverage.ps1`

**CI enforces the per-class bar** — this script runs the measured suites, merges their reports,
and fails the build per class. `DymolaInterface` and `OpenModelicaInterface` are measured from their
suites' tool-free classes, with the same `Requires!=` filters CI's test jobs use; code only a live tool
reaches is ledger debt saying so (B438). Run it locally the same way:

```powershell
./build/check-coverage.ps1                 # build each suite in Release, then gate
./build/check-coverage.ps1 -SkipTests      # re-judge coverage already collected
./build/check-coverage.ps1 -UpdateBaseline # re-record accepted debt; review the diff
```

**It builds what it measures.** The suites run with `--no-build`, and until 2026-11-26 the script did
not build them either, so it measured whatever Release binaries were on disk: once a timing
experiment's, built with a change switched off, and it failed tests that passed in every build of the
source. `-SkipBuild` is for a caller that has just built them - CI's `code-coverage` job, which builds
each suite in a step of its own (B370) and passes it; `CoverageSuitesTests` holds both halves.

Also `-Configuration`, `-BaselinePath`, `-MinimumLines` (25, below which a class is not gated),
`-ResultsDirectory` and `-ReportDirectory`. The suites it runs are the `$suites` list in the script,
which CI's `code-coverage` job builds by hand and must match.

It is a **ratchet, not a flat threshold**, for the same reason MLQT offers its users one: some debt
predates the bar, and some of it cannot be paid on a runner at all — the SVN tests need an svn client
no runner has. `build/coverage-baseline.json` records the classes currently below their
bar, and the build fails when one goes further backwards, when a class that met the bar stops meeting
it, or when a new class arrives below it.

That file is a debt ledger, so **every entry carries a `reason` and the build fails on one that does
not** — `-UpdateBaseline` writes a `TODO` placeholder for anything new, which the gate then refuses.
"Needs a working SVN server" and "nobody has written the tests yet" are both acceptable reasons and
are *different facts*: the ledger existed for a while with six ordinary in-process classes sitting
beside the untestable ones, indistinguishable from them and never asked about again.

Classes under 25 coverable lines are measured but not gated (a four-line record whose only uncovered
lines are the compiler's `Equals`/`GetHashCode` reads as 50%, and chasing that produces tests that
assert nothing), as is source-generated code. `MLQT.Shared` joined the ratchet in phase 7a-5 at 80%,
measuring `.razor.cs` and **not** filtering `.razor` — measured, a component's `BuildRenderTree` is not
counted at all, and the filter the plan called for would have removed five ordinary classes from the
report instead. See the `gui-testing` skill.

## "Does the viewer still show the user's own file?" — a real library, by hand

**The strongest test in this repository runs nowhere automatically** (backlog B234).
`ModelicaTokenClassifierTests.RoundTripsOverAWholeLibrary` is the whole fidelity claim — strip the
highlight tags and what comes back is the source, character for character — and it is asserted over
**8,367 files and 1.1M lines** of real Modelica. A library that size cannot live in the repository,
so it is opt-in, which means **neither CI nor `run-mutation.ps1` ever executes it**, and the
surviving mutants in the classifier's emit loop are exactly the ones it would kill.

**Run it by hand after any change to `ModelicaTokenClassifier`, and before a release that carries
one:**

```powershell
$env:MLQT_FIDELITY_CORPUS = "C:\Projects\Modelica\ModelicaStandardLibrary;C:\Projects\Modelica\Modelica-Buildings-Original"
dotnet test ModelicaParser.Tests --filter "FullyQualifiedName~RoundTripsOverAWholeLibrary"
```

Several libraries are separated by `;`. With the variable unset the test returns immediately, so an
ordinary run is unaffected — which is the trap, not a convenience: a green suite says nothing about
fidelity unless this has been run.

The same variable drives `ModelicaParser.Tests/Visitors/AnnotationElisionCoverageTests`, a
measurement rather than an assertion: how much of an equation section hiding annotations hides.

It also drives `ModelicaParser.Tests/Documentation/HtmlToMarkdownCorpusTests`, the documentation
view's converter over every `info`/`revisions` string. **Run it after any change to `HtmlToMarkdown`**,
over as many libraries as are to hand (`--filter "FullyQualifiedName~HtmlToMarkdownCorpusTests"
--output Detailed` prints the figures per library). It holds three things:

- **Nothing breaks**: no string throws; no word is lost - the original's words as a browser shows
  them (an inline tag joins, a block or cell separates) against the Markdown's as Markdig renders
  them, so emphasis, escapes and link syntax are a renderer's business, not the check's guess; and
  no tag is left outside a table kept as HTML but `<sub>`, `<sup>` and a cell's `<br>`
- **The structure survives** (`DocumentStructure`): both sides counted the same way - list items and
  definition terms, headings, code blocks, tables and cells (rows x columns without a span, as a pipe
  table pads them), images, and link targets as many times as the original gives each. Each code
  block's lines must stand in the Markdown verbatim, behind one indent or `> ` prefix, which does not
  depend on Markdig. A failure names the string and what changed (`list items 2 -> 3`). One Markdig
  quirk is allowed for: it pairs a `*` across a pipe table's cells
- **A report to read by eye**: with `MLQT_MARKDOWN_REPORT` naming an `.html` file (put it under the
  ignored `artifacts/`), a page with, per library, a summary row and a sample - every string the
  structure check flagged, the tables kept as HTML, the ten largest and a seeded random draw
  (`MLQT_MARKDOWN_REPORT_SAMPLE`, default 30) - each as the original drawn, the Markdown as an agent
  is given it (a resource on disk as its file, through `GraphBuilder.ResolveModelicaLinkTarget`, as
  the MCP server does), and that Markdown drawn. The sizes are of the conversion without resolving,
  the same figures the test prints

The corpus reader takes `info`/`revisions` only inside a `Documentation(...)` annotation. Measured on
2026-12-01 over ten libraries, MSL and Buildings among them: 46,530 strings, the Markdown 78.6% of the
HTML's size, 460 of the 15,964 `<table>` elements kept as HTML, and nothing failing. Getting there
found twelve converter defects no unit test had: Markdown inside a table kept as HTML (where nothing
reads it as Markdown), `<p>` between `<li>`s made items, a link inside `<code>` lost, a target wrapped
over two lines, prose starting a line with `- ` or `|` read as a list or table, `*` pairs in prose
(`cv*m*der(T)`) read as emphasis, a table in a list item without the blank line before it, a space
lost at the edge of `<code>`, `<sub>` and an empty-labelled link, and `<tt>&nbsp;</tt>` between two
words dropped. A first version of the checks also reported dozens of strings the converter had right;
each such case is now a rule in the check, written down where it is made.

## Other opt-in measurements

`MLQT.Shared.Tests/Components/LargeClassCostTests` (`MLQT_LARGE_CLASS_COST` set to anything) times
opening a very large class on the Code Review page by shape and prints a table (B185, B235). The
journeys read `MLQT_JOURNEY_BROWSER` and `MLQT_JOURNEY_TRACE`, and `MLQT_DOC_SCREENSHOTS` turns on
the documentation screenshots (see the `gui-testing` and `user-documentation` skills).

## "Does every type still resolve?" — two real libraries, by hand

`ModelicaGraph.Tests/ResolutionCorpusTests` holds the two facts `Design/unit-consistency.md` is built
on: every component type of the loaded libraries resolves, and a package redeclared on an instance
gives each member the unit the constraining type does — so a unit check may resolve against the
constraining type. Opt-in like the fidelity corpus, and for the same reason. **Run it after any change
to `TypeResolver`, `ClassElementResolver` or `UnitResolver`:**

```powershell
$msl = "C:\Projects\Modelica\ModelicaStandardLibrary"
$env:MLQT_RESOLUTION_CORPUS = "$msl\Modelica;$msl\ModelicaServices;$msl\Complex.mo;C:\Projects\Modelica\Modelica-Buildings\Buildings"
dotnet test ModelicaGraph.Tests --filter "FullyQualifiedName~ResolutionCorpusTests"
```

Everything named is loaded into **one graph**, because a library resolves only beside its
dependencies — so name each library's directory, not MSL's repository root, which also holds a test
library written against 3.2.3. On 2026-10-03: 124,977 types, none unresolved; 6,239 redeclarations,
no unit changed; about a minute. Taking away the lookup among inherited classes fails both tests.

## "How long does a supplied library take to load?" — one real library, by hand

`MLQT.Services.Tests/ExternalDocs/SuppliedLoadSpeedTests` reads a library's files into memory and
times `AddLibraryFromSourceAsync` alone — what a host holding a library in memory pays when a session
starts. Opt-in, and it reports rather than asserts a time:

```powershell
$env:MLQT_SUPPLIED_CORPUS = "C:\Projects\Modelica\ModelicaStandardLibrary\Modelica"
dotnet test MLQT.Services.Tests --filter "FullyQualifiedName~SuppliedLoadSpeedTests" --output Detailed
```

On 2026-10-09: 2,939 files, 6,487 classes in 4.3 s, about 1,500 classes a second.

## "Is a text search fast, and does skipping classes lose a hit?" — real libraries, by hand

`MLQT.McpServer.Tests/TextSearchCorpusTests` loads the libraries named in `MLQT_TEXT_SEARCH_CORPUS`
(directories or `.mo` files, `;`-separated) and runs a set of `mlqt_find` text queries twice, timing
both, then again parsing every class. It asserts the results are identical, which is what holds
`TextSearchPrefilter` to "skip only what could not match". **Run it after changing how a text search
reads a class** — the description, the documentation, `TextExtractor.StripHtml` — since the prefilter's
reasoning rests on them. It also reports how many packages fail to parse with their inline classes
replaced by a placeholder (`TextSearchPrefilter.ReducedSource`): each of those is parsed whole, so
that figure should stay at nought. Use `-c Release` and **server GC** for times worth quoting -
the search parses in parallel, and under the test host's workstation GC that gains nothing:

```powershell
$env:DOTNET_gcServer = "1"
$env:MLQT_TEXT_SEARCH_CORPUS = "C:\Program Files\Dymola 2026x\Modelica\Library\Modelica 4.1.0;C:\Program Files\Dymola 2026x\Modelica\Library\Complex.mo;C:\Program Files\Dymola 2026x\Modelica\Library\ModelicaServices 4.1.0"
dotnet test MLQT.McpServer.Tests -c Release --filter "FullyQualifiedName~TextSearchCorpusTests" --output Detailed
```

On 2026-11-26, MSL 4.1.0 with Complex and ModelicaServices (6,530 classes; 479 packages with inline
classes, none failing without them): 0.02-0.09 s for a query of words, and 0.24-0.41 s for one the
prefilter cannot narrow (`&`, `ä`, `x`, `e.g.`), against 3.7 s for the search as it was - every class
parsed whole, one at a time, every tree kept. With eight Dymola libraries beside them (9,655 classes):
0.04-0.15 s and 0.27-0.51 s, against 5.4 s.

The same file's `AnInterfaceSearch_OverRealLibraries` times `mlqt_find`'s interface search and holds
every class's parameter and connector counts to the count as it was made before the search shared an
`InterfaceCache` and ran in parallel. **Run it after changing how the interface search counts.** Over
the 9,655 classes on 2026-11-26: 0.02 s unfiltered (only the page returned is counted), 0.33 s for
models with five parameters or more, 2.3 s for classes with two connectors or more - against 11.7 s
for the old count, and 15 s for the old unfiltered search.

## "Does the route-fault report call a sound line a fault?" — MSL's diagrams, by hand

`MLQT.McpServer.Tests/RouteFaultCorpusTests` runs the layout view's route-fault report
(`ModelicaGraph.Diagrams.DiagramLineFaults`, B534/B535) over every class with connects in the
libraries named in `MLQT_ROUTE_FAULT_CORPUS`, and writes the counts with 25 samples of each kind to
`route-faults.txt`, with what the `MLQT.Diagram.*` check reports by rule and how long it took, and
every fault to `route-faults-all.txt`, beside the test assembly. It asserts only that nothing throws.
**Run it after changing `DiagramLineFaults`, `ConnectorLocator`'s boxes, or how a Line's points are
read**, and read
the samples: a kind whose count jumps is the report being wrong until a sample shows otherwise.
**Set `DOTNET_gcServer=1` before trusting the check's time**: the analysis is GC-bound, and the test
host runs workstation GC where every MLQT host runs server GC (B281) - 9.3 s against 0.9 s over MSL.
For where the time goes, trace `mlqt check` with only the four `MLQT.Diagram.*` rules on.

```powershell
$env:MLQT_ROUTE_FAULT_CORPUS = "C:\Projects\Modelica\MSL\Modelica;C:\Projects\Modelica\MSL\ModelicaServices"
$env:DOTNET_gcServer = "1"
dotnet test MLQT.McpServer.Tests -c Release --filter "FullyQualifiedName~RouteFaultCorpus"
```

On 2026-12-05, MSL 4.1.0 (1,006 classes, 9,525 connects of their own): 98 classes with a fault -
throughComponent 26, endOffConnector 149 (132 of them the transformers' lines to `core`), onAnotherLine
7, diagonal 5, noLine 4, every one read and real. The history is in the retired
`Design/connection-routing.md` (git history; `MLQT.McpServer/CLAUDE.md` *How the router works* has
what outlives it).

The same file's `TheRoutersLines_OverTheSameDiagrams_AreWrittenOut` routes every one of those connects
again with the router (`GridSearch`) and judges the result, writing `route-faults-routed.txt`: the
faults by kind beside the hand-drawn ones, how many fell back and why (asked of the search with the
other lines, then the components, taken away), and the slowest classes. **Run it after changing
`GridSearch` or what `Router.Route` gives it.** On 2026-12-05: none fell back, 15 faults against 191,
46 s, the slowest class 443 ms; with fan-out trunks (increment 3), 13 faults; after the branch review
made the router and the report agree (frames, centre ports, leads), 9 faults, 47 s.

`MendingEveryClass_ChangesOnlyBrokenLines_AndIsWrittenOut` is `route_connections` given nothing over
every class with a fault, writing `route-faults-mended.txt`: how many lines it changed and the faults
by kind before and after. **Run it after changing `ConnectionLineAnnotator.RouteAgain` or `Breaking`.**
On 2026-12-05: 34 lines routed again across MSL, none fell back; throughComponent 26 to 2,
onAnotherLine 13 to 0 (6 of them own lines along a base's, which the report holds to since the
inheritance review), noLine 4 to 0, and every other line untouched.

`RoutingEachClassWhole_WithAndWithoutUntangling_IsWrittenOut` routes each class's own connects
together, as the image routes a class with no lines, three ways - plain, untangled
(`GridSearch.Untangle`), and untangled then nudged (`Nudger`) - writing `route-faults-whole.txt`:
crossings between nets, close runs between lines, segments hugging a component, faults and time for
each. It fails if untangling or nudging ever adds a crossing. **Run it after changing `Untangle`,
`Nudger` or `RouteTogether`.** On 2026-12-05, after the branch review: crossings 1,123 to 1,068 to
1,068; close runs 534 to 548 to 252; hugs 2,061 to 2,062 to 722; faults 15 to 13; no time added.

## "Where is the time actually going?" — `dotnet-trace`

`mlqt check --timings` says which *phase* a run spent its time in, and the application log keeps the
same breakdown for every check the GUI runs. That is the first question and usually enough. When it
is not — when a phase is 91% of the run and nothing in it looks expensive — the answer is a sampling
profiler, not a third guess.

```bash
dotnet tool install --global dotnet-trace          # once

dotnet-trace collect --format nettrace --output run.nettrace \
  --providers Microsoft-DotNETCore-SampleProfiler \
  -- MLQT.Cli/bin/Release/net10.0/mlqt.exe check <library> --config <settings>

dotnet-trace report run.nettrace topN -n 25        # the flat answer
dotnet-trace convert run.nettrace --format Speedscope   # ...for anything else
```

**`topN` is rarely the answer on its own**, because the top of it is thread-pool idle
(`PollGCWorker`, `LowLevelLifoSemaphore`, `GetQueuedCompletionStatus`) and the rest is whatever
library the work happens to be inside — for MLQT that is always ANTLR, which says nothing about
*which* of MLQT's callers asked for a parse. The useful question is a stack question: convert to
Speedscope, whose profiles are an evented open/close stream per thread, walk it keeping a stack, and
attribute each sample to the frame you care about. Three that earned their keep on B174:

- **self time per leaf**, excluding idle frames and the converter's `CPU_TIME` /
  `UNMANAGED_CODE_TIME` pseudo-leaves — skip those and take the frame below or everything reads 50%
- **which of our frames entered the parser**, i.e. the nearest MLQT frame above the first ANTLR one
- **the path between two frames** — the one that found B174, by printing every frame between
  `MissingUnits` and the parse underneath it

**A 19-second run traces to about 9 MB**, so there is no need to shrink the input first.

**Rebuild before you believe a negative result.** B174 cost an hour to a cached experiment that
reported no improvement because the binary under test had not been rebuilt; the same change measured
properly was a 56% cut. If an experiment says a change did nothing, check that the change is in the
assembly before concluding anything about the change.

## "Do the tests actually check anything?" — `build/run-mutation.ps1`

Coverage says a line ran. **Mutation testing says it was checked**: Stryker changes the code in small
ways — an operator flipped, a condition inverted, a string emptied — and reports the changes no test
objected to. A surviving mutant is a statement the suite executes and does not depend on.

```powershell
dotnet tool install --global dotnet-stryker      # once

# One file, a few minutes - the everyday use, after a fix or before trusting a guard
./build/run-mutation.ps1 -Mutate '**/ProjectNameRules.cs'
./build/run-mutation.ps1 -Project ModelicaParser -Mutate '**/Helpers/*.cs'

# Every measured assembly, about two and a half hours, resumable - the audit
./build/run-mutation.ps1 -All
./build/run-mutation.ps1 -Summarise          # rebuild the report from runs already done
```

`-Project` defaults to `MLQT.Services`, which is why the first line needs no `-Project`. Other
parameters: `-TestProject` (the suite to judge with, by default the project's own `.Tests`),
`-Configuration`, `-Concurrency`, `-Output` and `-Force` (re-run a project whose report is already
there).

**For a single run, always pass `-Mutate`**: one file takes about three minutes, most of it the build
and the baseline test run, and a whole assembly takes many times as long.

**`-All`** mutates the eight assemblies the coverage gate measures other than the two tool interfaces
(`MLQT.UI.Theme` judged by `MLQT.Shared.Tests`, which holds its tests and so references it directly -
Stryker mutates only an assembly the suite names, and without the reference it failed with "Failed
to analyze project builds"), smallest first so the early
ones calibrate the machine before anything committing starts. **It takes about two and a half
hours** (38,073 mutants on 2026-12-06; the code grew by half since September's 24,901 in 52 minutes),
not the many hours it took before B267: each assembly is now judged by its own suite rather than by
every suite that references it. That also means **scores from before and after B267 are not
comparable** for any assembly something else depends on. It writes to `MutationReport/`
(git-ignored) and **is resumable** — a project whose report is already there is skipped, so Ctrl-C and
run it again to continue. Each project's result is printed as it finishes, and the run ends with
`MutationReport/mutation-survivors.md`: one list of every surviving mutant, grouped by project and
file, with the line each one changed. `-Summarise` rebuilds that file from whatever is on disk
without mutating anything.

**Read a large survivor list by group, never end to end** — `build/survivor-map.py` takes a
Stryker report and prints one line per method, so the question becomes *which decisions are
unguarded?* rather than *what are these 272 mutants?*:

```bash
python build/survivor-map.py $TEMP/mlqt-run/reports/mutation-report.json --file ModelicaRenderer
python build/survivor-map.py <report> --file ModelicaRenderer --method VisitComposition   # then read one
python build/survivor-map.py <report> --file Foo --status NoCoverage                      # the other list
python build/survivor-map.py <report> --all                                               # every group, not the top 30
```

It exists because B227 was 272 survivors in one 3,500-line file, and reading that many in order is
how such a pass produces tests that assert the code's **current output** instead of its contract.
Grouped, the answer came out as: two groups had something written down to test against, the largest
group had only thresholds nobody had chosen, and the reason one group was unguarded at all was that
the test harness deleted the line before asserting. **Judge a group as a whole, and leave the ones
with no specification alone** — or write the specification down first.

**It reports, it does not gate** — some survivors are equivalent mutants no test can kill, and some
are in code nobody should test (an entry in a literal list of C header names). Read the survivors, not
the score.

**Two survivor shapes are equivalent mutants, not missing tests**, and each is easily reported as a
gap before it is understood: a short-circuit in front of a slower answer that agrees with it (forcing
the slow path changes nothing), and the first of two filters for the same thing (removing it changes
no observable result while the second, downstream, still runs). **Nor is a ratio a finding** — the
two worst files of the 2026-09-22 run were theme hex-colour literals and a colour table. Read what
survived before opening an item on a score.

**The last whole-solution run, for comparison** (2026-12-06, 38,073 mutants, 2h 23m of Stryker time;
*Sept* is the 2026-09-22 run, 24,901 mutants in 53 minutes). *Unreached* is code no test runs, which
is the coverage ratchet's business. *Kill on reached* is what a suite does with the code it does
execute, and it is the number to compare:

| Project | Mutants | Unreached | Survived | Kill on reached | Sept |
|---------|--------:|----------:|---------:|----------------:|-----:|
| ModelicaParser | 10,461 | 276 | 1,960 | 80.8% | 81.9% |
| RevisionControl | 1,896 | 301 | 361 | 77.4% | 69.7% |
| MLQT.McpServer | 7,689 | 581 | 1,730 | 75.7% | 62.8% |
| ModelicaGraph | 5,005 | 530 | 1,216 | 72.8% | 73.2% |
| MLQT.Cli | 1,442 | 0 | 427 | 70.4% | 67.8% |
| MLQT.Services | 4,976 | 455 | 1,385 | 69.4% | 67.7% |
| MLQT.UI.Theme | 51 | 0 | 22 | 56.9% | - |
| MLQT.Shared | 6,553 | 3,696 | 1,245 | 56.4% | 54.9% |

**Code that moves between assemblies leaves its tests behind.** Each assembly is judged by its own
suite alone (B267), so a class moved from the MCP server into ModelicaGraph is judged by
`ModelicaGraph.Tests` only, however well the MCP server's tests check it. The December run found
exactly that: `Diagrams/DiagramPlacements.cs` killed 20% of what it reached, `DiagramComponents.cs`
37%, most survivors in placement parsing, all of it moved from the MCP server for B535.
`ModelicaGraph.Tests/Diagrams/` now holds both to their documentation (75% and 83%; what survives
is static regex initialisers Stryker cannot switch on, depth guards, and cache-or-not switches).
**When a class moves, look at where its tests are.**

**`DymolaInterface` and `OpenModelicaInterface` stay out of `-All`, by decision (B453).** The
coverage gate measures them from their suites filtered with B399's `Requires!=Dymola` /
`Requires!=OpenModelica`, but that filter cannot reach Stryker's MTP runner: Stryker 5.0.0's
`test-case-filter` (config file only) is read by its VSTest runner alone. Measured with the filter set
in a `stryker-config.json`: coverage was captured for 266 tests where the filtered suite has 240, and
Dymola started two minutes in. VSTest is not a way round it — xUnit v3 is MTP. A single `-Project
DymolaInterface` run still works, and warns that it starts the tool. Revisit when a Stryker release
passes the filter to MTP; `LiveToolTestFilterTests` holds the list until then.

Four things about it are not discoverable and cost an afternoon between them:

- **Where it is run from decides which suites it runs.** Stryker walks up looking for a solution,
  and from the repository root it finds `MLQT.slnx` and switches to solution mode — where it works
  out the test projects itself, every one that transitively references the mutated assembly, and
  **`--test-project` is ignored**. For `ModelicaParser` that is all of them, `MLQT.Journeys`
  included: 5,790 tests, the journeys erroring while sharing one host with six other suites, and
  Stryker aborting with "Initial testrun has more than 50% failing tests" before mutating anything.
  The script now runs from the test project's own directory, where no solution is found and the
  suite it was started from is the one used — 2,078 tests for the same run (B267). **A solution
  cannot be taken away by argument, only by not standing where it can be found.**

- **`--test-runner mtp` is required.** Every test project here is xUnit v3, which *is*
  Microsoft.Testing.Platform, and Stryker defaults to VSTest. Without it Stryker fails with "not yet
  supported by Stryker, see issue 3094" naming every test project, which reads as *this repository
  cannot be mutation tested*. It can; the option is in `--help` and not in that message.
- **A mutant can write outside its test's folder, and the next suite pays.** On 2026-12-06 an
  MLQT.Cli mutant of `SettingsResolver`'s walk up to a repository's root left
  `.mlqt/metrics-history.json` in the temp folder and every folder above it, the home folder
  included. Temp then read as a repository, and MLQT.McpServer's baseline run failed every test
  creating a library under it - "more than 50% failing tests", nothing to do with its code. The
  script now refuses to start while such a folder exists, and removes one a run created.
- **A filter that matches nothing reports every mutant as `Ignored` and a clean score.** The script
  fails loudly on that instead, because a run that mutated nothing looks exactly like a suite that
  caught everything. `-Mutate` is relative to `-Project`, so naming a file from another assembly is
  the easy way to get a hollow pass.

It exists because phase 1 produced six tests that asserted something they could not see, each found
by accident. Pointed at its first file it immediately found two real gaps: a public method with no
test at all, and a user-facing message that could be emptied unnoticed (B212).
