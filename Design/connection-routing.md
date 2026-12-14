# Connection routing — design note

**Status: all six increments done (B534), merged into `main` (PR #38), not yet released** - the route-fault report
(`RouteFaults`, in the layout view), the grid router (`GridSearch`) behind `add_connection` and the
image, nets (fan-outs share a trunk, and the image dots a branch), the two new operations,
`route_connections` and `set_connection_points`, with a move routing again a kept line it broke,
untangling lines routed together where they cross, and nudging each into the middle of its channel. This is the design for routing the connection lines the MCP server
writes so that they avoid components and each other, which agents report as their main complaint about
the diagram tools: the routes the server draws are not a usable starting point, so they re-draw them
by hand. Written 2026-12-05, from a reading of the router and a probe model built through the MCP
tools (see *What there is now*). Retire this note when the router ships, moving what is durable into
the code, the `diagrams` guidance topic and `MLQT.McpServer/CLAUDE.md`.

## What it is for

An agent building a model through `mlqt_edit_class` places components with `set_component_placement`
and wires them with `add_connection`, which writes each connect's `Line(points=...)` annotation. The
agent then looks at `mlqt_get_diagram_image`. What it should see is a diagram it would accept or only
fine-tune: no line through a component, no line lying on another connection's line, few bends, points
on the grid. What it sees today often needs every line re-drawn, and the only way to re-draw one is a
text `replace` of the annotation.

**What it must never do is change a sound line nobody asked it to change.** That rule came from agents
losing hand-adjusted routes, colours and thickness to a re-route of the whole class (565e60f9), and it
stays. A line is changed only when an edit touches it, when the agent names it, or when it breaks a
rule - through a component, on another connection's line - and the agent asks for the class to be
put right (see *Decisions*). Re-routing a line replaces only its points.

## What there is now

| Piece | Where | What it does |
|-------|-------|--------------|
| The route | `DiagramGeometry.Route` | One connection at a time, from the two connector positions and the way each faces. A short lead out of each connector (3 to 15 units, a fifth of the distance), then one or two bends; a plain L where the corner is in front of both. Most branches exist to stop one reported bad shape (B530) |
| Where a line ends | `DiagramSvgRenderer.PortOf`, through `DiagramGeometry.Router` | The connector the image draws, with its facing (B314). One router per class builds each component once (B392) |
| Writing the line | `ConnectionLineAnnotator` | Only the connects an edit touches. A new line gets points and its domain colour; an existing Line has only its `points` replaced. Nested connects are never routed |
| Keeping a route | `LineReshaper` | A moved component's lines keep their route: the end moves, plus as few bends as keep the line orthogonal |
| The picture | `DiagramImage` | Draws each Line as written, and routes a connect with none through the same router |

The router knows the two connectors and nothing else: not where the other components are, not where
the other lines run, not the grid.

**The probe** (2026-12-05): a control loop - step, feedback, PI, plant - with a gain in the feedback
path, a constant feeding an adder and the controller, and the plant's output fanned out to three
blocks, all 20x20 on a 10 grid with 20 between neighbours, wired with nine `add_connection`s.

| Fault | In the probe |
|-------|--------------|
| A line through a component | `c.y` to `pi.u` comes down at x=-46, inside `fb` (x from -60 to -40), then runs on along y=0 through it |
| A line on another connection's line | The same line runs along y=0 over `fb.y` to `pi.u`'s line. In the probe the two were one net, since it connected `pi.u` twice by mistake; nothing in the router stops two unjoined connections doing the same |
| Two lines close together and crossing | `plant.y` to `sensor.u` at y=-20 and `sensor.y` to `fb.u2` at y=-23 run 3 apart and cross |
| A fan-out with no visible branch | Three lines from `plant.y` share x=50 and the picture marks no branch point |
| Points off the grid | -69, 9, -23, 56, -6, -46: the lead length is a fraction of the distance |
| Order dependence | A line is routed once, when added. A component placed later can land on it |

Part of what looks wrong is placement - the probe's feedback gain is not turned round - and no router
fixes that (see *Not in scope*).

## Options considered

| Option | For | Against |
|--------|-----|---------|
| **MSAGL** (Microsoft Automatic Graph Layout), its rectilinear edge router | MIT, .NET; obstacle-avoiding orthogonal routes with ports and separation of shared channels | A large dependency built for general graph layout. Not confirmed: the .NET package's routing API, whether a line can be made to leave a connector the way it faces, whether its output is deterministic. Its results would still need snapping to the grid |
| **libavoid** (Adaptagrams), the reference implementation of Wybrow, Marriott and Stuckey, *Orthogonal Connector Routing* (Graph Drawing 2009) | The best-known router for diagram editors; nudging of shared segments | C++. The JavaScript/WebAssembly port is LGPL-2.1-or-later. A native or LGPL component in both installers is a cost out of proportion |
| **ELK / KIELER** layered layout with port constraints | Built for dataflow diagrams with ports | Java. A placement algorithm more than a router; its ideas belong to automatic placement |
| **Our own router** on the same published techniques | Modelica diagrams are small (a 200x200 canvas, tens of components), so a grid search is cheap. Deterministic, no dependency, and it can keep Modelica's conventions: the grid, a connector's facing, feedback below, the `Line` text kept as written | Ours to maintain: about 600 to 1,000 lines with tests |

**Decision: our own router.** Reopen MSAGL if the grid search proves too slow on a real diagram, or if
nudging (§6) turns out to need more than the grid gives. Adding the package would go through the
`nuget-packages` skill.

## Design

### 1. The diagram as the router sees it

Built once per class, in `DiagramGeometry.Router`, from what it already builds:

- **Obstacles**: every placed component, as the union of what its icon draws and its Placement box
  (`Placement.Box`, so turned about its origin, B528), with a box of its own for each connector it
  shows (`ConnectorLocator.DrawnParts`), inherited ones and the class's own connectors included. A connector stands outside the extent as often as not - a
  block's inputs at -120 of a -100..100 icon - and is part of the component: a line meets one from
  outside and never runs between the triangles and the icon. Not padded: the space round a box is a
  cost (§3), as increment 2 found. A frame - a box that holds another component's whole - is no
  obstacle, and which components are frames is decided on the boxes the fault report judges by (what
  the icon and its connectors draw, else the Placement box), so the router and the report agree.
- **Ports**: each connector's point and facing from `PortOf`, as now, except that a connector on or
  outside an edge of what its icon draws faces out of that edge. A connector is reached through a
  lead along its facing, out of any box it is on or inside, so a line leaves and enters on the
  connector's side. A port with no facing (the component's centre) is left straight out by the nearer
  edge, and the line goes round the rest of the component, since the report excuses only the segment
  at that end. A connector component (a bus, a plug, the class's own port) is no obstacle to its lines.
- **Fixed lines**: every Line the edit is not allowed to change, as segments of their nets (§4).
- **Bounds**: the union of the coordinate system, the components and the fixed lines, plus a margin of
  a few grid steps, so a route can go round the outside but not far.

### 2. The grid

Interior points go on the class's grid: the `coordinateSystem`'s `grid` where it declares one, else 2,
the usual convention (decision 3) and what 13 of the 16 declarations in MSL 4.1.0 say. A line's two end points stay exactly on their
connectors, which are often off the grid (`step.y` is at x=-69), joined to the first grid point along
the facing. Where a canvas is large enough that the grid would exceed a cell cap
(`GridSearch.CellCap`, 40,000 points), the step is doubled until it does not. The connectors, the
other lines' corners and the components' edges are added as lines of the grid, and those count too:
past `TotalCellCap` (160,000 points) the step doubles again while that still helps, so a diagram of
hundreds of components cannot grow the search's arrays without bound.

### 3. The search

A\* over (grid point, direction), so a bend is a step with a cost:

| Term | Cost | Why |
|------|------|-----|
| Length | 1 per grid step | Shortest |
| A bend | a few steps | Fewer bends read better than a little length |
| Inside an obstacle | not allowed, bar a connector's lead | A line through a component is the worst fault |
| Along another net's segment | not allowed | It reads as a connection that is not there |
| Crossing another net's segment | a few steps | Crossings are sometimes needed, never free |
| Along its own net's segment | a tenth of a step | Fan-outs share a trunk (§4) |
| On a component's edge, a grid step from it, two | three, one, a quarter of a step | Lines keep off component edges where there is room, and still get through where components are packed |
| Above the forward path, for a line running right to left | a little | Feedback goes below, as the `diagrams` guidance asks |

The neighbour order is fixed and going straight on wins a tie, so the same diagram gives the same
text every time. The heuristic is the Manhattan distance plus one bend when the ends need one.

Where no path exists - a connector boxed in - the search is tried again with the facings let go (a
lead out of a box by its nearer edge, never across it), then clear of components only, and last the
line falls back to `DiagramGeometry.Route` as it was, and the answer says which connections did.

### 4. Nets

Connects that share a connector are one net (a union-find over the port names; `g[1].p` joins `g`'s
`p`, as the router already reads an array element). Within a net, segments may lie on each other:
routing the net's connections shortest first, each later one reuses the trunk the earlier ones laid at
almost no cost (a tenth of a step, `GridSearch.TrunkCost`, so the search still prefers the shorter of
two trunks), which is how a person draws a fan-out. Each connect still has its own `Line`, as Modelica
requires, overlapping its net's others along the trunk.

A member of a connector component is on the component's net - a plug's pins, a thermal port's
ports - but not a signal of an expandable bus, which is a net by its name: lines to different
signals are different connections, each on its own path to its own point on the bus (2026-12-07,
below).

The image draws a dot where a net's lines leave a point in three or more ways, so a branch is visible
(decision 4): a line turning off a trunk, or three lines leaving one corner. Lines of one net laid
along each other are one way, so a trunk is no branch until something leaves it. The dot is the
image's alone: nothing is written into the file for it (`DiagramSvgRenderer.BranchPoints`, which judges
only connections given a `DiagramConnection.Net`).

### 5. Order, and routing again where lines collide

The lines the edit may change are routed shortest first against the fixed ones. Then, for up to three
rounds, each changeable line that crosses another net's line is routed again against all the others,
and the new route is kept only where it crosses fewer and lies along no more of them
(`GridSearch.Untangle`). It stops when a round changes nothing. This is simpler than the
negotiated-congestion method of chip routing (McMurchie and Ebeling's PathFinder) the note first
planned, and increment 5 says why it is enough. Fixed lines never move; a line the edit did not touch
is never in the changeable set.

### 6. Separation

Because no segment may lie on another net's, two nets that share a channel are at least one grid step
apart. Then each segment between bends is moved to the middle of its channel, or out to two grid steps
from the near side where the other is open, and lines sharing a channel spread across it - the
nudging of Wybrow et al., as `Nudger` (increment 6).

### 7. The tool surface

| Change | What it does |
|--------|--------------|
| `add_connection` | **Done (increment 2).** Routes the new line with the new router, every other line fixed. Unchanged contract, plus a note when the line fell back, or when it still runs through a component or along another line |
| `set_component_placement` | **Done (increment 4).** `LineReshaper` keeps the moved component's lines' routes, as now. A kept route that then breaks a rule - runs through a component or along another net's line - is routed again (decision 1). The answer names the lines that were, and any rule one still breaks. A line that broke the same rule before the move is left as it was: the move did not do that. Another connection's line the component now sits on is left as written - only the moved component's lines change - and the answer names it, with route_connections to mend it |
| New operation `route_connections{portA?, portB?, name?}` | **Done (increment 4).** Routes again one connection, or every connection ending on one component, as named. Given nothing, it routes again only the class's lines that break a rule (decision 2): a line through a component or on another net's line, or one with no points. A line that breaks none is left as written, whoever drew it. Nested connects, smoothed Lines and Lines written with an expression stay as they are, and the answer says so. The answer lists every line it changed and any rule a changed line still breaks |
| New operation `set_connection_points{portA, portB, points}` | **Done (increment 4).** Writes a line's points as given, so an agent can fine-tune a route without a text `replace`; keeps its colour and thickness (`PlanPoints`). A line that then breaks a rule is written all the same, and the answer gives the report's faults for it: the agent may be part-way through. A connect written twice has both lines set; a nested one is set, and the answer says its one line is every index's and the report does not judge it; a `Line` not written as `Line(...)` is refused |
| The layout view | **Done (increment 1).** `routeFaults`: a line through a component (naming it), a line on another net's line (naming it), an end off its connector, a diagonal segment, and a connect between placed components with no Line. Built from the diagram the image draws, so the agent can measure a diagram rather than eyeball it |
| `mlqt_get_diagram_image` | **Done (increments 2 and 3).** A connect with no Line is drawn with the new router over the whole diagram, shortest first, so the picture is what `route_connections` would write: the class's own connects a tool would write are routed first, by themselves, and only then the lines no tool writes (a nested connect, points written as an expression, a base's). Branch dots (§4) |

`points` is a new field on the operation schema, so `ToolNamingTests` and the surface tests move with it,
and the `diagrams` and `editing` guidance topics say when to use each operation. The connect-time
instructions do not change.

### 8. Performance

A 200x200 canvas on a grid of 2 is about 10,000 points, four directions each; one search is well under
a millisecond, and a class of 200 connections with a few rounds of §5 is still short of anything an
agent would notice. The invariant from the checking work holds here too: nothing may scale with the
size of the library, only with the size of the diagram, and the router keeps building each component
once (B392). The caps of §2 bound one search. On MSL the slowest class routes its 23 connects in about
0.4 s, and the whole library in under a minute.

## Testing

- **Properties, over generated layouts** (a theory over seeded random placements and connections):
  every segment horizontal or vertical; no segment inside an obstacle; both ends on their connectors and
  the first segment along the facing; no two nets' segments overlapping; the same input twice gives the
  same text.
- **The probe** as a fixture: after `add_connection` for each of its connects, the layout view
  reports no fault (`RouteFaultsTests.TheProbe_RoutedConnectByConnect_HasNoFault`).
- **The router and the report agree**: what the router draws, the report does not call a fault -
  frames judged on the same boxes, a centre port that does not lift its component, a lead with the
  facings let go that leaves by the nearer edge (`RouteConnectionsTests`, `GridSearchTests`), and the
  image drawing what `route_connections` writes.
- **`DiagramRoutingTests`**: the shape tests (no line back over itself, an L where one fits) still hold
  and stay. Those that assert exact points are reviewed one by one; a changed point is accepted only
  when the new route is no worse by the properties above.
- **The contract**: a line the edit did not touch, and that breaks no rule, is byte-for-byte unchanged,
  for each operation; a re-routed line keeps its colour, thickness and everything but its points.
- **With agents**: a task in `TestFixtures/McpEval/` that builds a loop like the probe, counting the
  `replace` edits of `Line` annotations and the faults left at the end, run by hand before and after.
  It calls the model and costs money, so nothing runs it automatically. *Not built* (found by the
  2026-12-14 release review): no such task is in `TestFixtures/McpEval/`, so the router has been
  judged with agents only in hand sessions. Build it before this note retires, or say there why not.

## Increments

1. **The fault report** in the layout view. **Done**: `MLQT.McpServer/Helpers/RouteFaults.cs`,
   `RouteFaultsTests`. It judges the class's own non-nested connects; a base's lines are left to a
   later increment if they matter.

   **Measured on MSL 4.1.0** (2026-12-05, `RouteFaultCorpusTests`, opt-in with
   `MLQT_ROUTE_FAULT_CORPUS`): 1,006 classes with 9,525 connects of their own. MSL's hand-drawn lines
   are the nearest thing to a set of sound routes, so each kind's samples were read until what was
   left was real:

   | Kind | First run | Now | What it is now |
   |------|-----------|-----|----------------|
   | throughComponent | 928 | 26 | Real: lines across their own icon to a connector at its middle, across a sensor sitting on a shaft, one doubled back |
   | endOffConnector | 351 | 149 | Real: 132 are the transformers' lines to `core`, which stop at y=±5 on its edge while its plugs are at its corners; the rest are off by 2 to 4 units |
   | onAnotherLine | 128 | 7 | Real overlaps of unjoined lines |
   | diagonal | 23 | 5 | Real |
   | noLine | 4 | 4 | Real |

   Classes with a fault went from 353 to 98. What the readings taught is in `RouteFaults`'s remarks: a
   component is what its icon draws, not its Placement box (a terminal box draws only the bottom
   third); frames; a line may pass what it is joined to, the base's connects counted; a connector
   component is no obstacle to its own lines. And one defect that was not the report's: the server's
   number pattern dropped a coordinate written with an exponent (`-1.77636e-15`) from a line, and a
   whole placement written with one, so the image drew such lines wrong too. `DiagramGeometry.Number`
   now reads every real literal.
2. **The grid router** (§1 to §3) behind `add_connection` and the image, falling back to today's route.
   **Done**: `MLQT.McpServer/Helpers/GridSearch.cs`, driven by `DiagramGeometry.Router.Route`;
   `GridSearchTests` (the properties over seeded layouts, and the cases), and the probe as a fixture in
   `RouteFaultsTests`. `add_connection`'s answer names a line that fell back.

   **Measured on MSL 4.1.0** (`RouteFaultCorpusTests.TheRoutersLines_...`): every one of the 9,525
   connects of the 1,006 classes routed again, one after another as the annotator does, against the
   class's other lines, and judged by the report. 0 fall back; the report finds 15 faults (13 through a
   component, 2 on another line) against 191 in MSL's own lines; 46 s in all, the slowest class 443 ms
   for 23 connects. The 13 are leads: a line leaving a connector the way it faces, through a component
   the connector sits inside or on the far side of.

   What the corpus changed from §1 to §3, each from a run that fell back on a fifth of MSL's connects:
   - **Only a component's box is a wall.** Padding it by a grid step, as §1 had it, shut MSL's packed
     diagrams; the padding is now a cost (more on the edge itself, less a step away), and the box's own
     edges are grid lines, so no step can jump a box thinner than the grid.
   - **A connector component is lifted whole** for its own lines - the class's own ports sit at their
     component's centre, and a line could not leave one.
   - **A lead may leave any box the connector is inside**, not only its own component's: a terminal box
     is drawn over its machine.
   - **Three tries before the fallback**: as designed; then with the facings let go (a facing guessed from
     the nearest edge of an icon can point into what sits beside it), a lead leaving a box the connector
     is inside along either axis; then clear of components only, since a line along another is a lesser
     fault than one through a component. Only then today's route.
3. **Nets**: trunks for fan-outs and the image's branch dots (§4). **Done**: a wire of the line's own
   net is no obstacle and costs `TrunkCost` a step to run along; `DiagramImage` routes a class's
   unannotated connects shortest first; `DiagramSvgRenderer.BranchPoints` places the dots
   (`DiagramBranchPointTests`, `GridSearchTests`, `DiagramImageTests`). On MSL the corpus is unchanged
   but better: 0 fall back, 13 faults (12 through a component, 1 on another line) where there were 15,
   46.9 s.

   `add_connection` routes one connect, so it shares a trunk with lines already written but cannot
   choose the order; the order is `route_connections`' (increment 4).
4. **`route_connections` and `set_connection_points`**, with the guidance. Size S. **Done**: both in
   `DiagramTools`, over `ConnectionLineAnnotator.RouteAgain` (shortest first, with the lines being routed
   released from each other's way by `Router.Release`) and `SetPoints`; which lines break a rule is
   `ConnectionLineAnnotator.Breaking`, over the fault report, and `set_component_placement` asks it with
   the report from before the move (decision 1). `RouteConnectionsTests`, and the move's cases in
   `ConnectionLineOwnershipTests`.

   **Measured on MSL 4.1.0** (`RouteFaultCorpusTests.MendingEveryClass_...`): `route_connections`
   given nothing, over each of the 98 classes with a fault, routes again 29 lines of the 9,525 and
   leaves every other as MSL drew it. None falls back. Through a component 26 to 2 (both leads out of a
   terminal box drawn over its machine), on another line 7 to 0, no line 4 to 0; the ends off their
   connectors and the diagonals are not its to mend.
5. **Routing again where lines collide** (§5). Size S. **Done**, simpler than §5 had it:
   `GridSearch.Untangle`, driven by `DiagramGeometry.Router.RouteTogether`, which `route_connections`,
   a move's broken lines and the image's unannotated connects all go through. For up to three rounds,
   each line that crosses another net's line is routed again against all the others, and the new route
   is kept only where it crosses fewer. No congestion history: the search already prices a crossing, so
   a route found with every other line present is never dearer by its own measure than the one it
   replaces, and the count falling each time a line changes is what ends the rounds. Lines running
   close without crossing are left to §6. `RouteFaults.Crossings` counts; `GridSearchTests` hold the
   rule both ways.

   **Measured on MSL 4.1.0** (`RouteFaultCorpusTests.RoutingEachClassWhole_...`): each of 984 classes'
   9,503 connects routed whole, together. Crossings between nets 1,110 without the rounds, 1,054 with;
   33 lines changed; no time to speak of (48.9 s against 48.7 s); faults 19 to 17. Shortest first
   (increment 3) had already taken most of what the order cost, and what is left is mostly forced by
   where the components are - which is the case for automatic placement (*Not in scope*), not for more
   routing.
6. If the images still look crowded: centring and nudging (§6). Size S to M. **Done**: `Nudger`, the
   last step of `Router.RouteTogether`, so `add_connection` as well as `route_connections`, a move's
   broken lines and the image. One rule rather than two: a segment between bends goes to the middle of
   its channel - between the nearest component edges, other nets' lines and other parts of its own line
   beside it, where both are within 40 units - or, open on one side, out to two grid steps from the near
   one; three passes over every line, so lines sharing a channel spread across it. A move keeps the
   route's shape and is kept only where it crosses no new component, overlaps no new line, adds no
   crossing and puts no corner on another line; a trunk its net shares does not move. `NudgerTests`.

   **Measured on MSL 4.1.0** (`RouteFaultCorpusTests.RoutingEachClassWhole_...`, which now routes each
   class three ways): nudging moved 2,424 of the 9,503 lines. Lines of different nets side by side under
   two grid steps apart 523 to 225; segments running beside a component that near 2,005 to 712;
   crossings (1,054) and faults (17) unchanged; no time to speak of. Rendered with MSL's lines taken out,
   LimPID and CauerLowPassOPV read as before, with drops in the middle of their gaps rather than against
   an icon's edge.

**A review of the whole branch** (2026-12-05) found the router and the report disagreeing, and a
few gaps in the tools; each is fixed and has a test:
- The router judged frames on the union of what an icon draws and its Placement box, the report on
  what it draws: a machine drawn in the lower part of its box, with a small component in the empty
  upper part, was a frame to the router and a wall to the report, so `route_connections` drew the same
  line through it every time.
- A port at its component's centre lifted the whole component, so a line bent and ran on inside it;
  the report excuses only the segment at that end. And with the facings let go, a lead ran either way
  along its row, straight across its own component. Both now leave by the nearer edge, the report's
  rule.
- Untangling could trade a crossing for a line lying along another, since the router's last try
  ignores the other lines; a new route must lie along no more lines than the old.
- Routes were written rounded to whole units (2.5 to 2), onto lines they had been kept off; they are
  written as found.
- The image routed nested connects together with the class's own, so it could draw those otherwise
  than `route_connections` wrote them.
- `set_connection_points` threw on a null point; `add_connection` said nothing of a line left along
  another; a move onto another connection's line said nothing of it.

**Measured on MSL 4.1.0** after the fixes: routed one by one, 9 faults (8 through a component, 1 on
another line) where there were 13; `route_connections` given nothing routes again 28 lines, an end
off its connector 149 to 148; each class routed whole, 13 faults where there were 17, crossings 1,068
(1,054), close runs 252 (225), hugs 722 (712) - a component with a centre port is now in the way of
the other lines too, where it had been lifted for its own.

**A base class's diagram is fixed**, and a second look at the branch checked it is held so. Its
components and written lines are in the way of every line the class routes, under its `DiagramMap`,
and are never released, untangled, nudged or rewritten; only the class's own connects are routed. Four
gaps were closed (`InheritedDiagramRoutingTests`): the report now holds a line of the class's own to a
base's line (`onAnotherLine`, naming the base's connect), and reports a base's line through a
component the class declares under the base's connect, since only the component can move here;
`route_connections{name}` takes an inherited component; moving one is refused with the class it comes
from; and a move onto a base's line says to move the component off it. On MSL 4.1.0 the report finds 6
own lines along a base's, every one real: the DC machines' electrical lines drawn along the thermal
lines `PartialBasicDCMachine` draws. `route_connections` given nothing moves all 6 off them (34 lines
routed again in all, onAnotherLine 13 to 0); no base line runs through a component a class declares.

Two things the review raised are left as they are, on purpose. A hand-drawn segment a few tenths off
level is not "along" to either the router or the report, so they agree, and making both tolerant is
work for when a corpus shows it matters. The elements of an array connector are one net, so lines to
`x[1]` and `x[2]` share a trunk and a branch dot: the router draws every element at the array's one
connector, and the report holds the same.

**A component's connectors are part of it** (2026-12-07, from an agent's first diagram). A block
with five inputs wholly outside its icon's left edge and two on its bottom was taken to be its icon,
so the line to a bottom input ran down between the input triangles and the icon, across every one,
and the report saw nothing. `ConnectorLocator.DrawnParts` now gives what the icon draws and one box
per connector it shows, and both sides use the parts rather than one box round them all: one box
over-reported (MSL's hand-drawn lines through a component went from 26 to 77), from empty corners
between an input and the icon and from lines reaching their own connector by more than the last
segment. So the router has an obstacle per part under the component's name, and the report judges a
segment against each part, letting a line reach its own end connector by any segment that runs only
into it (`OnlyInto`). Two MSL machines then found no route to their terminal box's supply plug:
`DiagramSvgRenderer.PortOf` reads a facing from the icon's coordinate system, and the terminal box
draws only y -100..-40 with the plug on top at (0,-40), so it faced down, into the box and the
machine. A connector on or outside an edge of what its icon draws now faces out of that edge
(`ConnectorLocator.OutOfDrawing`). `ProtrudingConnectorRoutingTests`.

**Measured on MSL 4.1.0** after it: hand-drawn lines through a component 23 (26); routed one by
one, through a component 4 (8), on another line 1 (1), no fallbacks; each class routed whole, through
a component 4 (8), on another line 1 (5), crossings 1,143 (1,068) - lines now go round the
connectors as well. Hugs now count a segment beside any part, connectors included, once per
component: 2,551, not comparable with the 722 above.

**A bus's signals are different connections** (2026-12-07, from the same agent's diagrams). Every
member of a connector component was on the component's net, so three outputs wired to three signals
of an expandable bus were drawn as one trunk into it. That is right for a plug's pins and a thermal
port's ports, and wrong for a bus, whose signals a library draws each on its own path, arriving a grid
step from the next; only lines to the same signal share. So a signal of an expandable connector is a
net by its name (`ConnectorLocator.IsExpandable`; `DiagramNets` is told only the other connectors),
for the router and the report alike, and the user decided (2026-12-07) that the check reports
hand-drawn lines to different signals along each other too. Each net on a bus gets a point of its
own (`ConnectorLocator.Arrival`): on the edge of what the bus draws, on the side the net's other end
lies towards, facing out of it, a grid step apart inside the corners, in the order of the other ends
and as near them as the run of points allows - decided over every connect of the class and its bases,
so a line routed alone arrives where it would with the rest. Two lines into a bus from below then
crossed twice, the lower point's taken up the column further from the bus, and untangling could not
help: each was held by the other and by a third line's row. `Nudger.Uncross`, after untangling, swaps
two crossing lines' parallel segments between bends where that crosses fewer and makes nothing else
worse, as a person draws the two the other way round. `BusSignalRoutingTests`, `NudgerTests`.

**Measured on MSL 4.1.0** after it: routed one by one, through a component 4, on another line 1, no
fallbacks; whole classes, crossings 1,142 (1,143; 1,152 with separate nets and before the swaps,
which changed 9 lines). The check's lines along another line went from 13 to 52 over MSL, every new
one a bus trunk (RobotR3 19, the battery bus transcription and sensor cells 18, BusUsage 2), and from
338 to 731 over Buildings. Measuring Buildings with MSL unloaded found 3 lines through a component
reported only then, from the parts change: a line running a unit into its component and back to its
port was excused with the port's class loaded (it reaches its own connector) and reported without
it, where the port's place is guessed and only the segment at that end was excused. A guessed end
now excuses its own component for every segment of the line, and Buildings alone reports 871, all
among the 1,183 with MSL.

## Not in scope

- **Automatic placement of components.** The guidance says there is none, and the probe shows it is half
  of what makes a generated diagram look wrong. A layered layout with port constraints (the
  ELK/KIELER work) is the candidate. It is a design of its own, worth doing after this, since a placer
  needs a router.
- **A base class's lines.** They are the base's text, drawn through its `DiagramMap`; nothing here
  writes them.
- **Connects inside `for`, `if` and `when`.** One Line cannot be every index's or branch's; they stay
  as written, as today.
- **Smoothed lines** (`smooth=Smooth.Bezier`). An author's Line that says it is left alone.

## Decisions (the user, 2026-12-05)

1. **A moved component's kept route that now breaks a rule is routed again.** `LineReshaper` keeps a
   route only while it stays sound; one that runs through a component or along another net's line
   after the move is routed afresh (§7).
2. **`route_connections` with no arguments leaves alone every line that breaks no rule**, hand-drawn or
   not. It routes again only a line through a component, on another net's line, or with no points.
   Naming a connection or a component routes those regardless, since the agent asked for them.
3. **The interior grid is the class's own, else 2**, the usual convention.
4. **The image draws branch dots** where a net's lines meet, though nothing is written for them.
