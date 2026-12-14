# A check for badly drawn connection lines (B535)

**Status: built, merged into `main` with the connection routing (PR #38), waiting for the release.** The design for turning
the MCP server's route-fault report into a check that the desktop app, `mlqt check` and `mlqt_check`
all run: a connection line through a component, along another connection's line, off its connector,
or diagonal. Written 2026-12-05, after the connection-routing work (`Design/connection-routing.md`,
B534) built the report and showed on MSL what it finds, and built the same day on that branch, at the
user's request. *What was built* at the end says where it departs from the design and what is not
done. Retire this note when the check ships.

## Why

The route-fault report (`MLQT.McpServer/Helpers/RouteFaults.cs`) was written so an agent could
measure a diagram rather than eyeball it, and then served as the oracle for the router. Read over
MSL 4.1.0's hand-drawn diagrams until every report was real, it found faults a person drawing a
library makes and does not see:

| Kind | MSL 4.1.0 | What they are |
|------|-----------|---------------|
| endOffConnector | 149 | 132 are the transformers' lines to `core`, which stop at y=±5 on its edge while its plugs are at its corners; the rest are off by 2 to 4 units |
| throughComponent | 26 | Lines across their own icon to a connector at its middle, across a sensor sitting on a shaft, one doubled back |
| onAnotherLine | 13 | 7 between a class's own lines; 6 where the DC machines' electrical lines are drawn along the thermal lines `PartialBasicDCMachine` draws |
| diagonal | 5 | Real |
| noLine | 4 | Connects between placed components with no `Line`; not a finding for the check (decision 4) |

That is 197 faults in 101 of the 1,006 classes with connects, 193 of them kinds the check reports. A library's own authors get no word
of any of them today: only an agent using the MCP server's layout view does.

## What every analysis shares, and why this is one

A whole-class question answered from the graph is an `IGraphAnalyzer` in `ModelicaGraph/Analysis/`,
registered once in `GraphAnalysisRunner.BuiltIn`. That one registration puts its findings into the
desktop app's Code Review, `mlqt check` (SARIF included) and `mlqt_check`, with the same severities,
fingerprints, `__MLQT` suppression and baselines as everything else, and the settings dialog and the
Code Review filter are derived from `RuleCatalog`. No surface does work of its own, as phase 2
established. The analyzer here is a thin wrapper:
for each checked class with connects, run the report and turn each fault into a `Finding`.

Two phase-2 rules carry over unchanged. **Three-state reporting**: only a definite "this line is
wrong" is a finding, never "MLQT cannot see the component" (§3). **Every new rule is off by
default.**

## Design

### 1. The code moves down, and is split in two

The report and what it stands on live in `MLQT.McpServer`, which neither the CLI nor the desktop app
references. They have to move, and what they need is mostly below them already:

- **Already lower**: `ClassElementResolver`, `RedeclaredClass` and `TypeResolver` (ModelicaGraph);
  `ConnectClauses`, `ClassBodyLocator`, `ModelicaName`, `CoordinateMap`, `DiagramSvgRenderer` and its
  `DiagramComponent` (ModelicaParser). The geometry works on that `DiagramComponent`, not the MCP
  server's DTO of the same name.
- **To move**: the half of `DiagramGeometry.Router` that *locates* - placements with the inherited
  ones and their maps, building a component as the image draws it, a port's point and facing, a
  connector's box, what an icon draws (`DrawnBox`), which components are connectors, nets, the
  bases' written lines - with the parts of `DiagramImage` it calls (`ComponentOn`, `Members`,
  `FromAnnotation`), and `RouteFaults` itself. Their only use of `ILibraryDataService` is
  `CombinedGraph` (22 uses) and `GetModelById` (8), so they take the `DirectedGraph` instead.
- **To stay**: the half that *routes* - `GridSearch`, `Nudger`, `Router.Route` and `RouteTogether`,
  and `ConnectionLineAnnotator` - which writes lines, and only the MCP server writes them. It is built
  on the moved half.

So one type answers "where is this connector and what is in the way" for the router, the layout view
and the check alike, and they cannot disagree - the rule the connection-routing review enforced
(`MLQT.McpServer/CLAUDE.md`). The move is done first and alone, with no behaviour change: every
routing test and the MSL corpus give the same counts before and after.

**The moved types are public in ModelicaGraph** (decision 5), in a namespace of their own,
`ModelicaGraph.Diagrams`, and each member is listed in `PublicAPI.Unshipped.txt`. So the projects that
build ModelicaGraph from source can locate connectors and judge a diagram's lines too, and the MCP
server calls them as any consumer would. Only what the MCP server and the analyzer need is made
public; the rest stays internal, since every public member is a surface a consumer may come to rely
on (`CODING_GUIDELINES.md`, *Public API of the Assemblies Others Build On*).

### 2. The rules

One rule per kind (decision 1), each with its own severity and suppression, so a library that draws
its transformers' lines to `core`'s edge can turn off one kind and keep the rest. They are a new
category, `MLQT.Diagram` (decision 2), since they are about the drawing, not the equations:

| Rule id | Reports | Element and discriminator |
|---------|---------|---------------------------|
| `MLQT.Diagram.LineThroughComponent` | A segment crosses a component's box; names it | the connect; the component |
| `MLQT.Diagram.LineAlongAnotherLine` | A segment lies along an unjoined connection's line, own or inherited | the connect; the other connect |
| `MLQT.Diagram.LineEndOffConnector` | An end is more than one unit outside its connector's box (decision 3) | the connect; the port |
| `MLQT.Diagram.DiagonalLine` | A segment is neither horizontal nor vertical | the connect |

**A connect with no `Line` is not a finding** (decision 4): Modelica allows it, and a connection
written without a picture is a choice, not a fault. The MCP server's layout view keeps reporting
`noLine`, because there it tells an agent that `route_connections` will draw one; the check does not.

A finding is on the class, at the connect equation's line. Its `ElementPath` is the connect with its
ports written without white space, `connect(a.p,b.n)`, so a fingerprint survives reformatting; the
`Discriminator` keeps two faults of one kind on one line apart. A base's line through a component the
class declares is reported on the class under the base's connect, at the component's declaration,
because the component is what the class can move. The message says where, in diagram coordinates, as
the report's `Detail` does now.

### 3. What it cannot tell

The report already leaves alone what it cannot read: a connect inside a `for`, `if` or `when`, points
written as an expression, a smoothed line's control points (judged only at its ends; until the
2026-12-14 release review the segments between them were judged too), and a base's lines. A check run on every
repository has to go further, because a component it cannot see is common there and rare in MSL:

- **A component whose type is not loaded or does not resolve.** It is drawn as a dashed box with no
  connectors, so every port on it is guessed and its box is its Placement. No finding about a line
  ending on it, and no through-component finding across it: an icon may draw a third of its box, as a
  machine's terminal box does, and "not loaded" says nothing about the line. A change from the report
  today, which judges such a component by its Placement box.
- **An encrypted component** whose icon MLQT recovers from the vendor's help, or not at all. Where
  its connectors' places are not known (`ConnectorBox` is null, the port is guessed): no end-off
  finding for it, and no through-component finding for the segment at that end, which the report
  already excuses. Where its icon is not known either, it is treated as not loaded.
- **A port reached through a replaceable component**, whose connector is whatever the redeclaration
  makes it: no end-off finding, as `MLQT.Connection.Incompatible` leaves it alone.

How many MSL faults involve a guessed port has not been measured, and is the first thing increment 2
counts, with the MSL corpus run again with one library left unloaded, to show the "cannot tell"
branches keep it silent.

### 4. Cost

Measured on MSL 4.1.0 (2026-12-05, `RouteFaultCorpusTests.TheFaultsInHandDrawnDiagrams_...`): the
report over the 1,006 classes with connects takes 50.9 s, median 42 ms a class, the slowest 433 ms
(`Modelica.Fluid.Examples.IncompressibleFluidNetwork`, 23 connects). That is too slow to be on for a
whole library by default, and is why the rule ships off, but it scales with the classes checked, not
the libraries loaded - the invariant `Design/roadmap.md` holds every check to.

Where the time goes is not yet measured. The likely place is building each component as the image
draws it - its icon down the extends chain, its connectors, its parameter values - once per class
that uses it: the router caches a component within a class (B392) but not across classes, and MSL's
examples place the same few hundred types over and over. Increment 1 traces it with `dotnet-trace`
(the `test-tooling` skill) before anything is changed, and caches across classes only if that is
where the time is. The figure to beat is a full `mlqt check` of MSL with the rules off, measured
beside it.

### 5. The surfaces

Nothing of their own, by the registration. What each needs is documentation and the settings that
come from the catalogue:

- **`RuleCatalog`** entries with titles and descriptions; the settings dialog and Code Review's rule
  filter follow (`EveryRuleId_IsRegistered`, `RuleSettingsLayout.UnreachableRules()`).
- **`Documentation/`**: `settings-reference.md` and `code-review.md`, with a picture of each kind
  from the generated screenshots (the `user-documentation` skill), and `cli.md` if it lists rules.
  *As built:* `settings-reference.md` holds the rules and the picture; `code-review.md` was not
  changed, since findings reach the Code Review page as any rule's do.
- **The MCP server**: `mlqt_check` reports the rules like any other. The layout view's `routeFaults`
  stays, now a view of the same report; its guidance says the check exists for a whole library.
- **Mending.** The desktop app and the CLI only report. An agent mends with `route_connections` and
  `set_connection_points`; a person mends in their modelling tool. A desktop "route again" action
  would need the router in the app, and is out of scope here.

## Increments

1. **Move and split** the locating half and the report into ModelicaGraph (§1), with no behaviour
   change: the MCP suite, `InheritedDiagramRoutingTests` and the four MSL corpus tests give today's
   counts. Trace the report over MSL and record where the time goes; cache across classes if that is
   where it is. Size M.
2. **Three-state** (§3): a component not loaded, encrypted, or behind a replaceable is "cannot tell".
   Count MSL's faults that involved a guessed port, and run the corpus with a library unloaded to show
   it adds no finding. Size S.
3. **The analyzer and the rules** (§2): `DiagramLineAnalyzer` in `GraphAnalysisRunner.BuiltIn`, the
   catalogue entries off by default, fingerprints, suppression at the connect and at a component's
   declaration, and the parity test that the desktop app, the CLI and the MCP server report the same
   findings on one fixture. Size S.
4. **Documentation** and the screenshots (§5). Size S.

## Testing

- **The report's tests move with it** (`RouteFaultsTests`, `InheritedDiagramRoutingTests`'s report
  cases) and stay green unchanged - the proof that the move changed nothing.
- **The analyzer**: each kind found once on a fixture, each "cannot tell" case silent, a nested
  connect silent, an `__MLQT(suppress=...)` honoured at the class and at a component, and a
  fingerprint unchanged by reformatting the connect.
- **Parity**: one fixture checked by the desktop app's service, `mlqt check` and `mlqt_check` gives
  the same findings with the same line numbers (the shared check pipeline's rule).
- **MSL**: `RouteFaultCorpusTests` stays the opt-in corpus; it gains the count of findings the check
  reports, which must equal the report's less the "cannot tell" ones.

## Decisions

All taken by the user on 2026-12-05:

1. **One rule per kind**, so a library can turn off what it draws on purpose and keep the rest.
2. **A new category, `MLQT.Diagram`.**
3. **An end off its connector is reported at the report's tolerance**: more than one unit outside the
   box its connector is drawn in. All 149 of MSL's are reported, the 132 where the transformers'
   lines stop on `core`'s edge four units from its plugs included: a wider tolerance would not
   separate that habit from the slips, and a library that draws so turns this one rule off or
   suppresses it in those classes.
4. **A connect with no `Line` is not a finding**: Modelica allows it.
5. **The moved code is public in ModelicaGraph**, tracked in its `PublicAPI.Unshipped.txt` (§1).

## What was built

- **Increment 1.** The locating half and the report are `ModelicaGraph.Diagrams` (`ConnectorLocator`,
  `DiagramPlacements`, `DiagramComponents`, `DiagramLines`, `DiagramNets`, `DiagramLineFaults`), and
  take a `DirectedGraph`. The MCP server's `DiagramGeometry.Router` wraps a `ConnectorLocator`, and
  `RouteFaults` maps the report to its DTO. The MCP suite passed unchanged, and the MSL corpus wrote
  the same 197 faults, line for line, before and after. **Traced** with `dotnet-trace` over
  `mlqt check` (§4's guess was right): 70% of the analyzer's CPU was building each placed component
  again in every class placing it, and three quarters of its threads' time was waiting on garbage
  collection, so what costs is parsing. `DiagramTypeCache`, one per run, keeps each placed class's icon
  and connectors and each base's connects, lines and placements, with the run's `AncestorCache` and
  `InterfaceCache`; each class is `Borrow`ed so it is parsed once. The analyzer went from 6.7 s to
  1.9 s over MSL with all 185 findings identical, and the rules add about 2 s to a 3 s check.
- **Increment 2.** `ConnectorLocator.CanSee` and `IsReplaceable`, and the report's ends: a component
  MLQT cannot see is neither in the way nor judged at its ends, and an end on a replaceable
  component's connector or on a recovered class's guessed port is not judged. MSL's 197 faults are
  unchanged by it, since nothing there is unloaded or replaceable at a line's end. **The corpus run
  with a library left unloaded** (Buildings without MSL, 2026-12-05) found two gaps, both fixed: 3,501
  findings appeared only with MSL unloaded. A component whose own class loads but whose base does not
  (a Buildings class extending an MSL interface) drew as a box with no icon, so `CanSee` now asks
  `ClassCompleteness` too. And a port whose connector member or its type is not loaded had no box to
  land on, so the line read as ending off it (`ConnectorLocator.IsPortUnknown`). After both, Buildings
  alone reports 546 findings, every one among the 744 it reports with MSL loaded, and PlanarMechanics
  none either way. A spot check against the pictures then found lines drawn along a component's edge
  a fraction of a unit inside it, which Buildings does at every volume placed 0.2 off the grid,
  reported as through it. A line is now through a component only more than one unit inside its box,
  the tolerance an end already has. That took 155 findings off Buildings and 4 off MSL, all slivers.
  A review then found the unknown-port rule had made every undeclared signal of an expandable bus
  "cannot tell", where before it landed anywhere on the bus (fixed: a connector component's member is
  never unknown), and closed two narrower edges: a component of a replaceable class is "cannot tell"
  at its ends, as `MLQT.Connection.Incompatible` has it, and a component with an unseen one inside
  it is taken for a frame, since the unseen one may be drawn wholly inside it.
- **Increment 3.** `DiagramLineAnalyzer` and the four rules, category `Diagrams` in the catalogue and
  the settings dialog, with `Check*` switches in the settings file and `mlqt_style_settings`.
  `CrossToolParityTests` holds the CLI/MCP path and the desktop app's service to the same findings.
  Over MSL (2026-12-05) it reported 185 findings in 98 classes - the report's 193 faults of the four
  kinds, 26 lines through components being 18 connects - and 181 after increment 2's edge tolerance. The corpus test measured 46 s for it, which
  was mostly the test host's workstation GC on a GC-bound analysis: after the cache it takes 9.3 s
  there and 0.9 s with `DOTNET_gcServer=1`, and `mlqt check`, on server GC (B281), took 6.7 s before
  the trace and 1.9 s after.
- **Increment 4.** `settings-reference.md` and `cli.md`, and `settings-reference-9`, generated like
  the other pictures: the journeys' fixture library gained `Wiring`, a class with one badly drawn line
  of each kind and nothing else wrong, and the picture is Code Review over it. The desktop app does not
  draw diagrams, so the picture is the four findings, not the lines.

**Three departures from §2**, all found while building it:

- **`ElementPath` is the connect's two ports, normalised and sorted (`b.n, c.p`)**, not
  `connect(a.p,b.n)`: the form `MLQT.Connection.Duplicate` already uses for a connect, so the two rules
  name one connect alike, and either way round is one connect. The `Discriminator` is the component
  or the port, and none for a line along others.
- **One finding per connect and kind**, with every place in the message, rather than one per fault: a
  line through one component in two segments, or with three diagonal segments, is one thing to mend.
  A line along others is one finding naming them all, with no `Discriminator`: first built one per
  pair, Buildings' room model, a trunk of heat-port lines, gave 554 findings on its own.
- **Suppression is on the class**, except for a base's line through a component the class declares,
  which is on the component's declaration (`ElementPath` its name). A `connect` equation cannot carry
  an annotation, and Code Review's **Suppress** already writes a class waiver for an `ElementPath` that
  is not a simple name.

## Not in scope

- **A desktop action that routes a line again.** The router stays in the MCP server (§5).
- **Judging a base class's lines in a class that extends it.** They are the base's findings, reported
  when the base is checked; only what the extending class can mend is its own (§2).
- **The icon layer.** Only diagram lines are judged.
