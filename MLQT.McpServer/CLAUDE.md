# MLQT.McpServer

Loaded when working in `MLQT.McpServer/` or `MLQT.McpServer.Tests/`. The repository-wide rules are in
the root `CLAUDE.md`; user documentation is `Documentation/mcp-server.md`, and the API is
`MLQT.McpServer/README.md`. How `mlqt_load` finds dependencies, and what was measured about getting
agents to use the tools, is the `mcp-library-loading` skill.

Headless Model Context Protocol (MCP) server exposing MLQT's Modelica capabilities as tools over
stdio; reuses the service layer with no UI at all.

- **Every tool is `mlqt_`-prefixed**, so it cannot be confused with a simulator's server beside it
- **The connect-time instructions (`Services/ServerInstructions.cs`) stay under 2,000 characters**,
  because Claude Code drops what follows; detail goes in `mlqt_get_guidance`. `ToolNamingTests`
  holds both
- **Another server can be built on it** with `AddMlqtMcpServer` (`MlqtMcpServerExtensions.cs`), which
  is the whole server bar the process - `Program.cs` is it plus stdio; every service is `TryAdd`ed,
  so a host's own registration wins, and the coercion filter reads each tool's schema, so a host's
  tools are coerced too
- **Tool calls run concurrently unless the gate stops them** (`Services/ToolCallGate.cs`). Claude Code
  sends one message's calls together and the SDK runs them as they arrive, while `ILibraryDataService`
  is safe to read only while nothing loads, reloads or edits. A diagram drawn beside a reload showed
  the components as dashed "not loaded" boxes. So the reading calls share and every other call runs
  alone, in arrival order. **A new tool runs alone until it is put on `ToolCallGate.IsShared`'s list**,
  and only a tool that changes nothing in the session may go there - not even recorded findings or the
  dependency flag, which is why `mlqt_check` is not on it. The tools' `ReadOnly` annotations do not
  answer this: they are about the user's files, and `mlqt_load` is `ReadOnly`
- **A call keeps its turn until it returns**, so a cancel frees a running call only if the tool stops.
  **Every tool takes the call's `CancellationToken`** unless it answers at once (the list in
  `ToolCancellationTests`, which holds the rule), and stops where the session is whole: between
  libraries, between batches of classes (`GraphBuilder.AnalyzeDependenciesAsync`, which takes back a
  stopped run's edges), between files, and before a check records findings - never inside a load or a
  write, and with the analysis forgotten when a stopped load or reload changed what is loaded. The C#
  client does not send `notifications/cancelled` when its token is cancelled, so a test of the protocol
  sends it by hand
- **Every write formats through `EditFormatting.Apply`** (`Helpers/`), with the repository's rules and
  only where its settings have `ApplyFormattingRules` on, or inside `EditFormatting.Force()`, which
  `mlqt_write_class` holds so a whole class is always formatted - never a tool's own call to the renderer, or
  one path formats and its sibling does not. A tool that applies several operations wraps them in
  `EditFormatting.Defer()`, so the file is formatted once at the end and a later operation can name
  text an earlier one wrote as it was written. The settings are the repository's as last read: at
  load, and again by `mlqt_session`'s reload
- **A check refuses what is not the user's source** (`Helpers/CheckScope.cs`): a library loaded for
  reference, a read-only one, or a class of either, named to `mlqt_check`'s style, spelling,
  references or resources check, is refused with how to check it instead, and a check given no target leaves them
  out (`ReferenceOnlyScope.UsersLibraries`). A new check taking a class or a library asks it first;
  `SuppliedLibraryToolTests` accepts the refusal from the check methods alone
- **The promised surface** is that method, its options (and the `ToolUsageLogger` they name) and the
  tool names (`MlqtMcpServerSurfaceTests`, `ToolNamingTests`), not the assembly's other public types

- **Connection lines are routed by `Helpers/GridSearch.cs`** (A\* round components and other nets'
  lines), driven by `DiagramGeometry.Router` - `Route` for one line, `RouteTogether` for several:
  shortest first, then `GridSearch.Untangle`, then `Nudger`. **Where a connector is and what is in
  the way is not decided here**: `DiagramGeometry.Router` wraps ModelicaGraph's `ConnectorLocator`
  (`ModelicaGraph.Diagrams`, B535), and `RouteFaults` maps `DiagramLineFaults` - the same report the
  `MLQT.Diagram.*` check runs in the desktop app and the CLI - to the layout view's
  `routeFaults`, with the class's repository's `BusLinesMayGather` (pass the session to
  `RouteFaults.Find`, so the view and the check agree). It is the router's oracle: **the router must never draw what the report calls a fault**,
  so a rule taught to one - what is a frame, which segment may cross an end's own component - is
  taught to the other, with a test that routes and then judges. `ConnectionLineAnnotator` writes
  lines (only `points` change), and the image routes the class's own unannotated connects as
  `route_connections` would write them. What a base class draws is fixed: in the way, never
  rewritten, and the report judges the class's own lines against it (`InheritedDiagramRoutingTests`,
  `Router.InheritedLines`). The opt-in MSL corpus (`RouteFaultCorpusTests`) is in the
  `test-tooling` skill, and is run after changing any of these. How the router works is below

### How the router works (B534)

The design note (`Design/connection-routing.md`) was retired on 2026-12-14; git history has it,
with every measurement taken while it was built. What a change to the router needs to know:

- **Never change a sound line nobody asked to change.** Agents lost hand-adjusted routes, colours and
  thickness to a whole-class re-route (565e60f9). A line changes only when an edit touches it, the
  agent names it, or it breaks a rule and the agent asks for the class to be put right; re-routing
  replaces only its `points`
- **The diagram as the search sees it**, built once per class: an obstacle per part of each placed
  component - what its icon draws and a box per connector it shows (`ConnectorLocator.DrawnParts`),
  not padded, since padding shut MSL's packed diagrams; a frame (a box holding another component
  whole) is no obstacle, judged on the boxes the fault report uses. A connector component is lifted
  for its own lines. Each port has a point and facing; one on or outside an edge of what its icon
  draws faces out of that edge (`OutOfDrawing`), and one with no facing leaves by the nearer edge.
  Bounds are everything placed plus a few grid steps
- **The grid** is the class's `coordinateSystem` grid, else 2 (the user's decision; what 13 of MSL's
  16 declarations say). End points stay exactly on their connectors, often off the grid. Past
  `GridSearch.CellCap` (40,000) or `TotalCellCap` (160,000) the step doubles, so the arrays scale with
  the diagram and never the library
- **The search** is A\* over (point, direction): a step costs 1, a bend a few, a crossing a few, a run
  along its own net's line a tenth (`TrunkCost`, so a fan-out shares a trunk), and running on a
  component's edge, a step from it, or two, three, one and a quarter. Inside an obstacle (bar a lead)
  and along another net's line are not allowed. A line running right to left pays a little above the
  forward path, so feedback goes below. Neighbour order is fixed and straight on wins a tie, so the
  same diagram gives the same text. With no path it tries again with the facings let go, then clear
  of components only, and last falls back to `DiagramGeometry.Route`, saying so
- **Nets**: connects sharing a connector are one net (union-find; `g[1].p` joins `g`'s `p`); a plug's
  pins share their component's net, but **each signal of an expandable bus is a net of its own**,
  arriving at its own point on the bus a grid step from the next (`ConnectorLocator.Arrival`), decided
  over all the class's and bases' connects so a line routed alone lands where it would with the rest.
  Array elements are one net. The image dots a point a net leaves three or more ways
  (`DiagramSvgRenderer.BranchPoints`); nothing is written for it
- **Several lines** (`RouteTogether`): shortest first; then up to three rounds of `GridSearch.Untangle`,
  re-routing a line that crosses another net's and keeping the new route only where it crosses fewer
  and lies along no more; then `Nudger` moves each segment between bends to the middle of its channel
  (or two grid steps off an open side), and `Nudger.Uncross` swaps two crossing lines' parallel
  segments where that crosses fewer. A move is kept only if it crosses no new component, overlaps no
  new line, adds no crossing and puts no corner on another line; a shared trunk does not move
- **The user's decisions (2026-12-05)**: a moved component's kept route that now breaks a rule is routed
  again, one that broke it before the move is not; `route_connections` given nothing routes only lines
  that break a rule (through a component, along another net's line, no points), and naming one routes
  it regardless; the interior grid is the class's own, else 2; the image draws branch dots
- **Left as written, on purpose**: a nested connect (one Line cannot be every index's), a smoothed
  Line, points written as an expression, and a base's lines. A hand-drawn segment a few tenths off
  level is "along" to neither the router nor the report. Why our own router rather than MSAGL or
  libavoid is under *Decided against* in `Design/roadmap.md`; automatic placement is the next design
  there, since a placer needs a router

**Testing it by hand:** `MLQT.McpTester` is a Photino Blazor desktop app (Windows and Linux) for
manually testing any stdio MCP server: connect, list tools, auto-generate parameter fields from each
tool's JSON Schema, call, and view results - **images included**, shown as pictures rather than as
`[image content]`, which is what makes `mlqt_get_diagram_image` worth having here. Uses MudBlazor +
the ModelContextProtocol client SDK. See `MLQT.McpTester/README.md`.

**Measuring how well an agent uses it:** `TestFixtures/McpEval/` is the library and task list
`build/mcp-eval.py` runs Claude Code against (pass rate, tool calls, errors, calls that bypass MLQT,
tokens), so a change to the toolset can be compared run against run. **It calls the model and costs
money**, so nothing runs it automatically; `python build/mcp-eval.py check-tasks` is free and proves
no task passes on the untouched fixture, and `analyse` reports the same figures for real sessions
from their saved transcripts, also without calling a model. The fixture's flaws are deliberate - see
its README.
