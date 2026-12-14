# Settings Reference

MLQT has two levels of settings:

- **Application-level settings** — UI theme, syntax highlighting, external tool paths and reference-library paths. These are stored locally on your machine and are personal to you.
- **Repository-level settings** — Style checking, formatting, commit requirements, and spell checking rules for a specific repository. These are stored inside the repository itself so they can be shared with your team.

This guide covers both levels and explains every setting in detail.

## Application Settings

Application settings are found in the **Settings** tab on the right panel. They are organized into sub-tabs:

| Tab | Purpose |
|-----|---------|
| **UI Settings** | Theme, the startup *Defer analysis threshold*, and syntax highlighting colors — see [UI Customization](ui-customization.md) |
| **External Tools** | Paths, ports and time limits for Dymola and OpenModelica — see [External Tools](external-tools.md) |
| **Reference Libraries** | Read-only libraries loaded so references out of your code resolve |
| **Manage Repositories** | Project and repository management |

Changes to UI Settings, External Tools and Reference Libraries are saved by clicking the **Save Settings** button at the bottom of the settings panel; **Reset to Defaults** restores the current tab's settings. The Manage Repositories tab shows neither button, because every change made there saves itself.

![Screenshot: The Settings panel showing the sub-tabs with the "Save Settings" and "Reset to Defaults" buttons visible at the bottom.](Images/settings-reference-1.png)

---

## Where the rules live

Style, formatting and spell-checking rules belong to a **repository**, not to the application — they
are set under **Settings > Manage Repositories** and stored in that repository's
`.mlqt/settings.json`, so they travel with the code and every tool that reads it (the app, the `mlqt`
CLI, the MCP server) applies the same ones.

A newly added repository starts with **every rule Off**, and a library loaded outside any
repository — a reference library, say — has no rules at all and is never reported on. Nothing is
checked until you choose it, and a new version of MLQT never switches a rule on for you.

**`MLQT.Structure.SingleFilePackage` was the one exception up to and including 2026.5.0**, on at
Warning unless turned off. A repository whose settings were saved while it was on keeps the line MLQT wrote
then — `"MLQT.Structure.SingleFilePackage": "Warning"` keeps it on, `"Off"` keeps it off — so only
a repository that never recorded either sees it go quiet. It is worth switching on: it reports a
library drifting away from the layout MLQT maintains, which happens without anyone doing anything —
another tool saves a new package as a single `.mo` file, and MLQT's incremental formatting tidies it
in place without moving a class between files.

---

## Reference Libraries

Found under **Settings > Reference Libraries**. These are libraries MLQT loads **read-only** so that references out of your own code resolve — most often a tool's installed library folder, such as Dymola's `Modelica\Library`. Without them, a reference into a library you have not loaded is reported as broken, and an icon inherited from one is reported as missing.

| Setting | Purpose |
|---------|---------|
| **Library folders** | Directories to scan. Each may hold a single library or many; MLQT finds every library beneath. |
| **Recover encrypted libraries from their documentation** | On by default. Reconstructs the classes of encrypted (`package.moe`) libraries from the vendor's shipped HTML documentation. Turn it off to leave those namespaces opaque. |

The table shows how many libraries each folder contributes and how many are encrypted, so a mistyped or moved path shows up immediately rather than later as unresolved references. Adding or removing a folder loads or unloads its libraries at once; run the checks again to update the findings. While a project is loading, or a check, dependency analysis or version control operation is running, the change is refused until it has finished. Changing the switch takes effect the next time the project is loaded.

Reference libraries are never checked, formatted, committed or written to. They appear in the library browser for reading only.

These paths live in application settings rather than in a repository's `.mlqt/settings.json`, because an install location is a property of your machine — a colleague's checkout or a CI runner will not share it. In CI, pass the equivalent with the CLI's `--dependency` option instead.

See [encrypted-libraries.md](encrypted-libraries.md) for what is recovered from an encrypted library and how accurate it is.

---

## Repository Settings

### The order repositories appear in

Repositories are listed — in the library browser, and in **Settings > Manage Repositories** — in the
order you put them in, not the order you happened to add them. Use the **up** and **down** arrows in
the Order column of the active project's repository table to move one. The arrows are greyed out at
the ends of the list.

The new order is saved as soon as you click, and it is the order the next session starts in. The
Manage Repositories tab has no Save button because every change made there writes itself out, this
one included.

Only the active project's repositories can be reordered. Load a project to change its order.

### Reference-only repositories

Some repositories hold code you depend on but do not maintain: a tool's library folder, or another
team's repository. Tick **Reference only** — when adding the repository, or later in
**Settings > Manage Repositories** — and MLQT loads it so that references into it resolve and leaves it
alone otherwise:

- it is not style-checked, so no findings are raised against code you cannot change;
- its classes do not count towards coverage, so a vendor's descriptions and icons do not move your
  percentages;
- it is not formatted;
- nothing is written into it — no `.mlqt` directory, and so no settings, baseline or accepted
  spellings kept beside it;
- the library browser shows no change markers for it and offers no change filter over it, since
  nothing in MLQT is going to change anything in it.

A folder MLQT cannot write into is offered as reference-only automatically when you add it, since it
could never keep those files anyway. The tick is only ever suggested: you can untick it, and marking
a perfectly writable repository as reference-only is the point of the setting — a Git repository you
have read access to is exactly the case.

Repository settings are edited through **Settings > Manage Repositories** by clicking on a repository row. Each repository has its own independent copy of all style, formatting, and commit settings.

The dialog has four action buttons: **Apply** saves any changes, **Cancel** discards them, **Format All Files** immediately reformats every `.mo` file in the repository using the current formatting rules, and is disabled while **Apply formatting rules** is off or a version-control operation or its analysis is running (see [Understanding "Apply Formatting Rules"](#understanding-apply-formatting-rules)), and **Delete Repository** removes the repository from the project.

Below the repository's **Name**, **VCS Type** and **Library Path** (and, when the library is a subdirectory of a working copy, the read-only **VCS Repository Root**) and the **Reference only** switch, the dialog's sections are, in order: **Commit requirements**, **Formatting rules**, **Spell checking**, **Naming**, **Style guidelines**, **Reference validation**, **Static analysis**, **Excluded libraries** and, for an SVN repository, **SVN branch directories**. A reference-only repository shows none of them. The sections below are grouped by topic rather than in that order.

### Commit Requirements

These settings control what is required when committing changes to the repository.

| Setting | Description |
|---------|-------------|
| **Require an issue number as part of the commit message** | When enabled, MLQT will require you to enter an issue/ticket number with every commit. This is useful for teams that track all changes against issue trackers. |
| **The issue number will be added before the commit message when disabled, after the commit message when enabled** | The issue number's position. When disabled (default), the issue number is prepended to the commit message. When enabled, it is appended. Only available when "Require an issue number" is turned on. |

![Screenshot: The Commit requirements section of the Edit Repository Details dialog, showing the two toggle switches. The "Require an issue number" switch is on, and the position switch is disabled below it.](Images/settings-reference-3.png)

### SVN Branch Directories

This setting is only visible when the repository's VCS type is SVN.

| Setting | Default | Description |
|---------|---------|-------------|
| **SVN Branch Directories** | `trunk`, `branches`, `tags` | Configures the SVN branch directory names used for branch extraction, listing, and creation. The first entry is treated as the trunk and is matched as a leaf directory name. All subsequent entries are treated as branch containers — MLQT looks for subdirectories within them to discover individual branches. |

The UI presents a chip set displaying the current entries, and below it a text field with a **+** button to append new directory names. Click the close icon on a chip to remove that directory name.

For example, a repository that uses `main` instead of `trunk` and keeps release branches under `releases` could be configured as `main`, `branches`, `releases`, `tags`.

![Screenshot: The SVN Branch Directories section of the Edit Repository Details dialog showing the text field, the + button, and chip set with "trunk", "branches", and "tags" chips.](Images/settings-reference-4.png)

### Style Guidelines

Style guidelines are rules that MLQT checks against your Modelica code. When a rule is enabled, what it finds is reported in the **Code Review** tab. These checks help ensure code quality and consistency across your library.

Each rule below sets its severity on a row of four buttons — **Off / Info / Warning / Error** — rather than a plain on/off switch. **Off** disables the rule; **Error** fails the CI quality gate, while **Warning** and **Info** are reported only. All four are shown at once so you can read how strictly a rule is set, and compare it with the rules above and below, without opening anything. The spell-check and naming-convention rules use the same row: each also reveals a settings panel when it is not **Off**, but that is no reason to hide its level — a misspelling or a misnamed component can fail a build like anything else.

Style guidelines are **passive** — they only report findings and never modify your code.

The **Rule id** column is the identifier the rule reports under everywhere outside this app: in
`RuleSeverities`, in a `__MLQT(suppress="…")` annotation, in the CLI's output and in a SARIF alert,
whose "learn more" link comes to this page. Every id MLQT can report is on this page except the parse
diagnostics, which are not settings — see
[Diagnostics](cli.md#diagnostics).

| Setting | Rule id | Default | Description |
|---------|---------|---------|-------------|
| **Every class must have a description** | `MLQT.Doc.ClassDescription` | Off | Checks that every Modelica class (model, package, block, etc.) has a description string. Descriptions appear after the class name, e.g., `model MyModel "A short description"`. Missing descriptions make libraries harder to browse and understand. |
| **Every class must have documentation info** | `MLQT.Doc.ClassDocumentationInfo` | Off | Checks that every class has an `annotation(Documentation(info="..."))` section. The info section typically contains HTML documentation explaining the purpose and usage of the class. |
| **Every class must have documentation revisions** | `MLQT.Doc.ClassDocumentationRevisions` | Off | Checks that every class has an `annotation(Documentation(revisions="..."))` section. The revisions section documents the change history of the class. |
| **Every class must have an icon** | `MLQT.Doc.ClassIcon` | Off | Checks that every class has an `annotation(Icon(...))` defining its graphical representation. Icons are used by graphical Modelica editors like Dymola and OpenModelica to display the class in diagrams. |
| **Every public parameter must have a description** | `MLQT.Doc.ParameterDescription` | Off | Checks that every public `parameter` declaration includes a description string. Parameters are the primary way users configure models, so descriptions are important for usability. |
| **Every public constant must have a description** | `MLQT.Doc.ConstantDescription` | Off | Checks that every public `constant` declaration includes a description string. |
| **Check that the naming convention is followed** | `MLQT.Naming.Convention` | Off | Shown in the dialog under its own **Naming** heading, between Spell checking and Style guidelines, rather than with the rules in this table. Checks that class, variable, parameter, and constant names follow configurable naming conventions. When set to anything but **Off**, a panel appears with the *Naming Convention Rules* dropdown (Modelica Standard, snake_case, Modelica + UPPER_CASE Constants, or **Custom**), underscore suffix handling, and exception names. Choosing **Custom** shows the per-class-type naming rules (model, function, block, connector, record, type, package, class, operator) and per-visibility element rules (public/protected variables, parameters, constants); choosing a named preset replaces them all. See [Naming Conventions](naming-conventions.md) for full details. |
| **A class may only have either an equation or algorithm section, not both** | `MLQT.Style.DontMixEquationAndAlgorithm` | Off | Checks that a class does not contain both `equation` and `algorithm` sections. Mixing these can make models harder to understand and maintain. |
| **Do not mix connections and equations in the same class** | `MLQT.Style.DontMixConnections` | Off | Checks that `connect()` statements and equations are not mixed together in the same equation section. Keeping connections separate from equations improves readability. A conditional connector is not mixing, as MSL writes its optional inputs and supports: a `connect` between two plain names one of which is declared with `if` (`connect(k_in, k_in_internal)`), and an equation in the branch where that component is switched off (`if not use_k_in then k_in_internal = k; end if;`, or the `else` of `if use_k_in`), are left out. Wiring the component into a subcomponent, or an equation in the branch where it is on, still counts. |

### Formatting Rules

Formatting rules define structural ordering requirements for Modelica code. These rules serve a dual purpose:

1. **As style checks** — When a formatting rule is enabled but "Apply formatting rules" is off, findings are reported as findings in the Code Review tab (just like style guidelines).
2. **As automatic formatting** — When "Apply formatting rules" is on, MLQT will automatically restructure your code to comply with the enabled formatting rules whenever files are saved.

| Setting | Rule id | Default | Description |
|---------|---------|---------|-------------|
| **Apply formatting rules. If off then just used as part of style guidelines** | — | Off | **Master switch for automatic code formatting.** See [Understanding "Apply Formatting Rules"](#understanding-apply-formatting-rules) below for a detailed explanation. |
| **A class may only have 1 public, 1 protected, 1 equation or algorithm section** | `MLQT.Style.OneOfEachSection` | Off | Requires that a class has at most one `public` section, one `protected` section, and one `equation` or `algorithm` section. When formatting is applied, multiple sections of the same kind are merged into one. |
| **Composition must be imports first; then extends at the top of the public/protected sections** | `MLQT.Style.ImportStatementsFirst` (and `MLQT.Style.ExtendsAtTop`, see below) | Off | Requires that `import` statements appear first in each section, followed by `extends` clauses, before any other declarations. "Components before classes" refines this ordering and has no effect unless this switch is on. A `record` or `operator record` keeps its `extends` clauses where they stand among its fields, and they are not reported: the inherited fields take the clause's place in the record constructor's inputs. |
| **Composition must have components before classes** | `MLQT.Style.ComponentsBeforeClasses` | Off | Requires that component declarations (variables, parameters) appear before nested class definitions within each section. It **refines** "Composition must be imports first" rather than competing with it: the formatter only consults this switch when that one is on, so on its own it changes nothing. Each `public`/`protected` section is ordered separately — a class definition in one section followed by a component in the next is correctly ordered. |
| **Declarations in order: inputs and outputs, constants, parameters, variables, components** | `MLQT.Style.DeclarationOrder` | Off | The finer order inside the group "components before classes" puts ahead of nested classes, and it **refines that switch** the way that one refines "imports first": the formatter reads it only when both are on, so on its own it changes nothing. `input`/`output` declarations come first and as one group, because a function's signature reads as a signature and a connector keeps its causal members together. A **variable** is a declaration whose type is a simple type — `Real x`, and also `SI.Length x`, whose type MLQT follows through its alias chain — while a **component** is an instance of a structured class such as `Resistor r`. Following that chain needs the dependency graph, so a check with no library loaded recognises only `Real`, `Integer`, `Boolean` and `String` as variables and treats everything else as a component. The formatter is told the same thing, so the two always agree. A `record` or `operator record` is left in source order by both, because its field order is its constructor's signature and sorting it would change what every positional call such as `R(2.0)` sets. The order is fixed rather than configurable: the formatter has to be able to produce whatever the rule asks for, so that every finding it raises can be cleared by formatting, and one order it can always produce is worth more than a setting few repositories would change. |
| **If there is an initial equation/algorithm section it should appear before the equation/algorithm section** | `MLQT.Style.InitialEqAlgoFirst` | Off | If the class has an `initial equation` or `initial algorithm` section, it should appear before the main `equation`/`algorithm` section. Mutually exclusive with "Initial equation/algorithm last". |
| **If there is an initial equation/algorithm section it should appear after the equation/algorithm section** | `MLQT.Style.InitialEqAlgoLast` | Off | If the class has an `initial equation` or `initial algorithm` section, it should appear after the main `equation`/`algorithm` section. Mutually exclusive with "Initial equation/algorithm first". The formatter writes them in whichever position is selected. |

The **Setting** column gives each switch's label exactly as the dialog shows it, so you can find
it. The rest of this documentation uses the short names — **Apply formatting rules**, **One of each
section**, **Imports first**, **Extends at top**, **Components before classes**, **Declarations in
order**, **Initial equation/algorithm first**/**last** — and the last of those are the same six
switches below **Apply formatting rules** (Imports first and Extends at top share one switch).

#### One of each section is required by the rest

The last five settings in that table — **Imports first, extends at top**, **Components before
classes**, **Declarations in order**, and the two **Initial equation/algorithm** options — **do nothing unless One of each
section is also on**, and MLQT enforces that rather than leaving it to be discovered.

The reason is in the formatter. `ModelicaRenderer` reorders a class only in its one-of-each-section
mode; with that setting off it writes the composition in source order and moves nothing at all. So on
their own the other rules would report an arrangement that pressing **Format All Files** could never
produce — findings nobody can clear, against a setting that looks enabled.

- **In the app**, the five switches are greyed out until you turn **One of each section** on, and
  the chain inside them is enforced the same way: **Components before classes** stays greyed out
  until **Imports first** is on, and **Declarations in order** until both are. They
  keep showing what they are set to rather than jumping to off, because nothing has been switched
  off — the settings are still there, and are simply not in effect. Turning the prerequisite back on
  makes them active again exactly as they were.
- **In a settings file**, the rules simply do not run, and `mlqt check` prints a warning naming the
  setting to turn on:

  ```
  warning: 'MLQT.Style.ImportStatementsFirst' does nothing while 'MLQT.Style.OneOfEachSection' is
           off: the formatter only reorders a class when that rule is on, so this one would report
           an arrangement it cannot produce
  ```

  This is worth knowing if you have hand-edited `.mlqt/settings.json`, or are carrying one written
  before MLQT enforced it: such a file used to report ordering findings and now reports none.

#### How severely these are reported

The layout rules above are the only ones whose **level is worked out rather than chosen**. They are
switches, not Off/Info/Warning/Error rows, and the level follows what the formatter is doing:

| Switch (with One of each section on) | Apply formatting rules | Reported as |
|--------------------------------------|------------------------|-------------|
| Off | — | nothing — the rule does not run |
| On | Off | **Warning** |
| On | On | **Error** |

The reasoning is that those two situations mean genuinely different things. With formatting off, the
rule is advice about how code should be laid out, and advice is a warning. With formatting on, MLQT
rewrites the class on every save *specifically to satisfy this rule* — so a violation that survives
is not a matter of taste. Something is wrong: a file saved outside MLQT, a class on the formatting
exclusion list that nobody remembers adding. That deserves to stop a build.

A level written against one of these rules in `ruleSeverities` records only that the rule is on — the
value itself is not read.

> **One switch, two rule ids.** `MLQT.Style.ExtendsAtTop` reports a misplaced `extends` clause and
> `MLQT.Style.ImportStatementsFirst` a misplaced `import`, but they are one convention and one
> setting: `ExtendsAtTop` is **governed by** `ImportStatementsFirst` and has no entry of its own. It
> keeps a separate id so a finding says which of the two it is, and so a single `extends` can be
> waived with `__MLQT(suppress="Style.ExtendsAtTop")` without waiving the import rule as well.
>
> Naming `MLQT.Style.ExtendsAtTop` in `ruleSeverities` therefore sets nothing. `mlqt check` prints a
> warning naming the setting to use instead, rather than reading the key and ignoring it — which is
> what it used to do, so a repository that wrote `"MLQT.Style.ExtendsAtTop": "Off"` went on being
> reported at for years.

#### How these switches interact

- **Initial equation/algorithm first** and **Initial equation/algorithm last** are mutually exclusive — enabling one automatically disables the other. The initial section can appear either before or after the main section, but not both. If neither is set, MLQT does not enforce any particular order.
- **Components before classes** and **Imports first** are *not* exclusive, though they were long described that way. Components-before-classes **refines** imports-first: the formatter reads it only when imports-first is on, so on its own it changes nothing, and turning one on does not switch the other off.

### Formatting Exclusion

Individual models can be excluded from automatic formatting. This is useful for models with intentionally non-standard structure, generated code, or legacy models that should not be reformatted.

| Setting | Description |
|---------|-------------|
| **FormattingExcludedModels** | A list of fully qualified model IDs that are excluded from the formatter. Excluded models skip auto-formatting entirely, and formatting-rule style findings are suppressed for those models. Non-formatting style rules (descriptions, naming conventions, spell checking, reference validation, etc.) still apply normally. **Maintained by hand.** The Code Review toolbar button writes `__MLQT(format=false)` into the class instead, because a name here does not survive the class being renamed; this list stays honoured for anything already in it, and for a class whose source you cannot edit. See [code-formatting.md](code-formatting.md#excluding-models-from-formatting). |

A helper method `IsModelExcludedFromFormatting(string modelId)` is available for checking whether a given model is in the exclusion list.

**Adding an exclusion from the Code Review page:**

The Code Review page toolbar includes a toggle button (FormatClear icon) that excludes the currently selected model from formatting by writing `__MLQT(format=false)` into the class — not by adding it to this list. When a model is excluded, the button is highlighted in Warning color to indicate the active exclusion. Clicking the button again removes the exclusion, from the source and from this list.

When you exclude a model that belongs to a VCS-managed repository, MLQT first reverts the file to undo formatting that was previously applied — but only when formatting is all the revert would take back. A file that is new, or that holds any other uncommitted edit, is left as it is and a message says why. See [code-formatting.md](code-formatting.md#how-it-works).

![Screenshot: The Code Review page toolbar showing the FormatClear toggle button highlighted in Warning color, indicating the current model is excluded from formatting.](Images/settings-reference-5.png)

### Reference Validation

| Setting | Rule id | Default | Description |
|---------|---------|---------|-------------|
| **Validate modelica:// model references point to existing models** | `MLQT.Reference.ModelReferences` | Off | Checks that `modelica://` URIs pointing to other models (e.g., `modelica://Modelica.Blocks.Continuous`) reference models that exist, wherever MLQT can tell - a link into a library that is not loaded is not judged (below). An anchor (`#info`) is not part of the name. This catches broken cross-references caused by renamed or removed models — a common issue since many Modelica tools do not update these URIs automatically. Only model references are checked (URIs without a `/` path separator); file resource references (URIs with `/`) are handled separately by the External Resources system. |

It does **not** check that the types a class uses (component types, `extends` base classes) resolve. [`MLQT.Reference.Undeclared`](#static-analysis-rules) does that, along with every other name a class uses; the MCP server's `mlqt_check` also has a references check of its own, for a class or a whole library — see [MCP server](mcp-server.md#checking-that-types-resolve).

**A link is reported only when MLQT can tell it is broken.** Like `MLQT.Reference.Undeclared`, it
follows the roadmap's three states — found, missing, or something MLQT cannot see — and reports only
missing:

- **A link into a library that is not loaded is not reported.** Whether
  `modelica://ModelicaReference.Operators.'assert()'` exists says nothing about your library until
  ModelicaReference is loaded; MSL has seven such links, and up to 2026.5.0 they were all reported.
  Load the library it names (a [reference library](#reference-libraries) will do) and it is judged.
  This holds whatever your library's `uses(...)` says. `MLQT.Reference.Undeclared` reports a name in
  code that `uses` rules out, because code needs what it names; a link in documentation does not,
  so `uses` does not list the libraries it points into — MSL's links into ModelicaReference are an
  example.
- **A class a package inherits is found.** `modelica://Modelica.Media.Water.StandardWater.ThermodynamicState`
  names a class `StandardWater` gets by extending `PartialMedium`, and is followed as every tool
  follows it.
- **A class missing from one whose base MLQT cannot read is not reported**, since that base could
  declare it. A class recovered from an [encrypted library](encrypted-libraries.md)'s documentation
  is not such a case: its documentation lists the classes it holds, so a link naming one it does not
  list is reported.

Over MSL 4.1 nothing is reported, and over Buildings the 42 links it reports are all broken — a typo
(`PIDWIthAutotuning`), two names run together, classes since renamed or removed.

The reference validator handles several edge cases found in real Modelica libraries:

- **Quoted identifiers** — URIs like `modelica://ModelicaReference.Operators.'semiLinear()'` are matched exactly, preserving the single-quoted identifier including any special characters such as parentheses
- **HTML entity-encoded links** — Example markup that uses `&quot;modelica://...&quot;` (entity-encoded `href` attributes shown as visible documentation text) is ignored
- **Plain text mentions** — Text like `Replace modelica://-URIs` that mentions the scheme without being inside an HTML attribute is ignored; only URIs inside attribute values (e.g., `href="modelica://..."`) are validated
- **Hash fragments** — URIs with `#` fragments (e.g., `modelica://Model.Name#info`) are handled correctly, validating only the model path before the fragment
- **Accurate line numbers** — Findings report the actual line within multi-line documentation strings where the broken reference appears, not the line where the annotation starts

### Static Analysis Rules

These rules find structural problems beyond the style/documentation checks above. All of them are
**off by default**. Enable them in the **Static analysis**
section of the Edit Repository Details dialog — each rule has a per-rule **Off / Info / Warning /
Error** selector, labelled with the rule's description and grouped under its category (Correctness,
Units, Unused, Structure, Conformance, Resources, Connections, Diagrams), where **Error**
fails the CI quality gate and Warning/Info are reported only — or edit `settings.json` directly (see
below). Each has a stable rule id used by the CLI/MCP output and by `__MLQT(suppress="…")` annotations.

**Severity when on** is the level a rule reports at once you switch it on — it is not a statement
that the rule is running. Like every other rule on this page, each of these is **Off** until you
enable it, and you can pick any level you like in place of the one shown.

| Rule id | Severity when on | Checks | Runs in |
|---------|------------------|--------|---------|
| `MLQT.Duplicate.Declaration` | Error | A name declared more than once in the same class. | GUI, CLI, MCP |
| `MLQT.Duplicate.Import` | Warning | The same name imported more than once in a class. | GUI, CLI, MCP |
| `MLQT.Units.MissingUnit` | Warning | A numeric quantity with no `unit` attribute, where its type does not fix one either. A plain `Real` is always judged; any other type is followed through its alias chain, so `Modelica.Units.SI.Length` passes and a home-grown `type Fraction = Real` is reported. A link in that chain may be a short alias or a `type` written in the long form around one `extends` (`type ReferenceAngle extends SI.Angle; ... end ReferenceAngle;`, the form a type with an `equalityConstraint` needs), so MSL's `Modelica.Icons.TypeReal` - `type TypeReal extends Real` - is followed like any other. Connectors and non-numeric types are left alone. Presence only, not dimensional analysis. | GUI, CLI, MCP |
| `MLQT.Unused.Import` | Warning | An `import` whose name is referenced neither in the class that declares it nor in any class nested inside it. § | GUI, CLI, MCP |
| `MLQT.Structure.PackageOrder` | Warning | `package.order` entries that name no class/member (stale), child classes not listed (missing), and entries listed more than once (duplicate). | GUI, CLI, MCP |
| `MLQT.Structure.SingleFilePackage` | Warning | A package that keeps classes in its own `.mo` file when each could have a file of its own — including a package that is only **partly** split, which is the usual way a library drifts. Judged on whether a class *could* be moved: one that must be inline (`replaceable`, `redeclare`, `inner`, `outer`) and one that would be written to the same file or directory name as a sibling, ignoring case, are left alone. The comparison is between what would be written, not between class names: a model `JFET` becomes `JFET.mo` and a package `Jfet` becomes the directory `Jfet`, so the two do not collide. For the same reason a *package* called `Package` may be split out, while a model of that name may not. Such classes are left alone because MLQT's formatter would not write them as separate files either. Reported against the class that owns the file, once per file. See [One File Per Class](code-formatting.md#one-file-per-class). | GUI, CLI, MCP |
| `MLQT.Structure.WithinClause` | Error | A file stored in a package's directory whose `within` clause does not name that package — the rule of [MLS 13.4.3](https://specification.modelica.org/maint/3.6/packages.html#the-within-clause): "For a sub-entity of an enclosing structured entity, the within-clause shall designate the class of the enclosing entity". A `package.mo` is its directory's package, so it names the package of the directory above. A missing `within` below the top level is reported too. Only files inside a loaded package directory are judged: a library's root `package.mo`, or a `.mo` file in a directory with no `package.mo`, is a top-level entity whose `within` cannot be judged from where it is stored. The expected name is built from the root package's loaded name and the class names in each nested `package.mo`, so one wrong `package.mo` is one finding rather than one on every correct file below it. | GUI, CLI, MCP |
| `MLQT.Structure.DependencyCycle` | Warning | Top-level libraries that depend on each other in a cycle — `LibA` using `LibB` while `LibB` uses `LibA` — so that neither can be loaded, versioned or released without the other. Packages inside one library that depend on each other are not reported. Each finding is on a library in the cycle, names the libraries in it, and gives one route round it with the class that makes each step, which is where to start breaking it. ⊕ † | GUI, CLI, MCP |
| `MLQT.Structure.UsesUndeclared` | Warning | A library referenced by the code but missing from the top-level `uses(...)`. † | GUI, CLI, MCP |
| `MLQT.Structure.UsesDeclaredUnused` | Warning | A library declared in `uses(...)` that (while loaded) nothing references. † | GUI, CLI, MCP |
| `MLQT.Unused.Class` | Warning | A protected nested class that nothing references (dead code). ‡ † | GUI, CLI, MCP |
| `MLQT.Unused.PublicClass` | Info | A *public* nested class that nothing in the loaded libraries references. Lower confidence — a downstream library you can't see may use it — so **Info** and off by default. Best on an application library, not a foundational one like MSL. ‡ † | GUI, CLI, MCP |
| `MLQT.Shadowing.InheritedMember` | Warning | A declaration that silently shadows a same-named member inherited via `extends` (use `redeclare` to override intentionally). | GUI, CLI, MCP |
| `MLQT.Unused.Member` | Warning | A protected component/parameter/constant never referenced, in a class that nothing extends and has no nested classes. | GUI, CLI, MCP |
| `MLQT.Reference.Undeclared` | Error | A name used where nothing of that name is declared: a variable in an equation, algorithm, binding, condition or subscript; a function called; a type, base class or import; a member after a dot (`s.missing`), including an enumeration literal; and the target of a modification (`Sub s(gian = 1)`, `Real x(fixd = true)`, checked against the predefined type's attributes). In annotations, the values a tool evaluates in the class's scope are checked too: a graphic's or a `Placement`'s `visible`, a `Dialog`'s `enable` and `DynamicSelect`'s dynamic argument; the rest of an annotation names nothing in the class and is not. A non-constant of an enclosing class used from a nested one is reported too, since only constants are visible there. Only what cannot have been declared anywhere is reported. ¶ | GUI, CLI, MCP |
| `MLQT.Conformance.Grammar` | Warning | Code that parses only because MLQT's grammar accepts what Dymola accepts beyond the Modelica Language Specification 3.7. Each finding names the widening it relies on. See [Strict Modelica 3.7 syntax](#strict-modelica-37-syntax). | GUI, CLI, MCP |
| `MLQT.Resource.Missing` | Error | A file or directory the code refers to that is not there: a `loadResource` call, a `modelica://` URI to a file, a `loadSelector` parameter's file, an external function's `Include` header, or an `IncludeDirectory`, `LibraryDirectory` or `SourceDirectory` annotation. The [External Resources](external-resources.md) tab shows the same references, and the two always agree. ◊ † | GUI, CLI, MCP |
| `MLQT.Resource.AbsolutePath` | Warning | A resource referred to by an absolute file-system path, such as `C:/data/table.mat`, rather than a `modelica://` URI or a path relative to the file. It exists only on the machine it was written on. ◊ † | GUI, CLI, MCP |
| `MLQT.Connection.Incompatible` | Error | A `connect` that joins two connectors which cannot be connected: a `Pin` to a `HeatPort`, a connector whose `i` is `flow` to one whose `i` is not, or a `Real` signal to an `Integer` one. The message names both connector classes and their members. Also two ports of different dimensions: a scalar to a vector (`connect(c.y, sum.u)` where `sum.u` is `[3]`), a vector of two to one of three, or a subscript on a port that has no dimension left to index. Dimensions are read through type aliases (`type Vector3 = Real[3]`) and arrays of components (`r.p` where `r` is `[3]`); a size is compared only where both sides evaluate - a literal, or a parameter as the instance sets it, the checked class's own only when `final` or constant - and a port on a conditional component is not judged. ⊗ | GUI, CLI, MCP |
| `MLQT.Connection.Duplicate` | Warning | The same two ports connected twice in one class, either way round and however spaced. The finding is on the second, and names the line of the first. ⊗ | GUI, CLI, MCP |
| `MLQT.Connection.DeepReference` | Error | A `connect` argument that reaches further into a component than one of that component's connectors: `connect(button.y, aero.controlBus.driverBus.x)`, through the expandable bus of component `aero` into its sub-bus. MLS §9.1 allows only `c`, `c.c2…` (through a connector of the class) and `m.c`, and Dymola refuses anything else, though OpenModelica accepts it. ⊗ | GUI, CLI, MCP |
| `MLQT.Diagram.LineThroughComponent` | Warning | A connection's line, as its `Line` annotation draws it, crossing a component it does not join: the line runs through what that component's icon draws. The finding is on the `connect` and names the component. ⊞ | GUI, CLI, MCP |
| `MLQT.Diagram.LineAlongAnotherLine` | Warning | A connection's line drawn along another connection's line that it is not joined to, so the diagram reads as one wire where there are two. The other line may be the class's own or one a base class draws. One finding for the `connect`, naming every line it runs along. Lines to different signals of one bus are different connections; a library that draws them sharing the last stretch into the bus can accept that with [Lines gathered into a bus](#lines-gathered-into-a-bus). ⊞ | GUI, CLI, MCP |
| `MLQT.Diagram.LineEndOffConnector` | Warning | A line that ends more than one unit outside the connector it joins, so it stops short of the connector or runs past it. Names the port. ⊞ | GUI, CLI, MCP |
| `MLQT.Diagram.DiagonalLine` | Warning | A line with a segment that is neither horizontal nor vertical. One finding for the `connect`, listing each diagonal segment. ⊞ | GUI, CLI, MCP |
| `MLQT.Diagram.ComponentOutsideDiagram` | Warning | A component the class declares placed beyond its diagram's coordinate system (the class's own, or the one it inherits; `{{-100,-100},{100,100}}` where none is stated), by more than one unit. A connector of the class is not judged: Modelica draws them on or beyond the edge. ⊞ | GUI, CLI, MCP |
| `MLQT.Diagram.ComponentOverlap` | Warning | Two components placed over each other, one a base class places included. Judged on the Placement boxes. A component wholly inside a frame is left alone - a larger box holding two or more components, or one declared after the single component it holds, drawn round it as `InverseBlockConstraints` is - but one declared inside a component already there is reported. Two both declared with a condition are left alone, as alternatives. The finding is at the component the class can move - of two of its own, the one declared second - and names the other. ⊞ | GUI, CLI, MCP |
| `MLQT.Reference.Obsolete` | Warning | A use of a class its library marks `annotation(obsolete="...")`, or of anything inside a package marked that way: a component's type, a base class, a function called, an import or a constant. The message quotes the library's, which usually names the replacement. ⊘ † | GUI, CLI, MCP |

§ **Imports are scoped to the whole subtree.** Modelica looks a simple name up in the class itself and
then in each enclosing class in turn, and a package directory's children are lexically nested inside
its `package.mo` — so `import SI = Modelica.Units.SI;` in a library's root package is usable by every
class in the library, which is exactly how libraries use it. The rule therefore searches the declaring
class *and everything below it* before reporting, and a use anywhere in that subtree is enough. Two
deliberate biases keep it from crying wolf: a name appearing in a comment or string counts as a use,
and an `encapsulated` class (which cannot see enclosing scopes) is not treated as a boundary. Both
under-report rather than call a live import dead.

‡ **Never reported by the unused-class rules:** a class carrying an `experiment(...)` annotation (a
simulation entry point — it exists to be run, not to be instantiated by something else), and an
`ExternalObject`'s `constructor`/`destructor` (Modelica calls those implicitly, so no code references
them by name). Without the first, a library's example package reads as entirely dead.

A library's *public API* is still reported — nothing inside the library uses it because its users are
downstream — which is why `MLQT.Unused.PublicClass` is Info and off by default, and best suited to an
application library. For a foundational library, either leave it off or exclude the library (below).

¶ **An undeclared name is reported only when it could not have been declared.** Lookup follows the
language (MLS §5.3): the class's own and inherited elements, its imports, the constants and classes of
its enclosing classes up to an `encapsulated` one, then the top-level classes. A name found nowhere is
reported only when every scope searched is readable source with all of its bases loaded. An encrypted
base, a base or wildcard import from a library that is not loaded, or a library loaded only in part
could declare it. A first segment such as `Lib` in `Lib.f(x)` could also be a library that is not
loaded. It is reported only when the library's `uses(...)` annotation exists and names no library of
that name. A plain variable (one segment, not called) is always judged, because no library is a value.
Members reached through anything `replaceable` or through an `expandable` connector are never judged,
because what is there depends on the redeclaration or on the connections. `Complex` is an ordinary
operator record from `Complex.mo`, not one of the predefined types of MLS 3.7 §4.9, so `u.re` through
a `ComplexInput` is judged like any record's member. Without `Complex.mo` loaded, it is a library
that is not loaded. Each distinct name is reported once per class, at its first use. Over MSL
4.1.0 it judges 99% of the names MSL uses and reports three, all in a `Dialog`'s `enable`, which
Dymola does not fail on: two enumeration literals in `Modelica.Fluid.Dissipation` written in the
wrong case (`pressureLoss` for `PressureLoss`), and a `use_HeatTransfer` that one of the
`AST_BatchPlant` example's tanks does not declare. Over Buildings it reports three, also all in
annotations: a `DynamicSelect` naming a `y` the solar collector pump controller (and its copy under
`Obsolete`) does not have, and a `visible` naming `Buildings.Templates.HeatingPlants`, a package that
is not there. Before annotations were read it reported nothing over either.

In a `partial` class, a name an annotation's `visible`, `enable` or `DynamicSelect` misses at its
first segment is not reported. A tool evaluates those in the instance, where the class extending the
partial one may declare it: Buildings' icon `RefAngleConversion` shows a line by `ground_1`, which
only the models using the icon declare. A miss further along a name, as in
`Buildings.Templates.HeatingPlants`, is reported, because no extender can supply it.

⊕ **What counts as a dependency cycle.** Top-level libraries are compared, never the packages
inside one: `Modelica.Blocks` and `Modelica.Electrical` using each other is MSL's own business, since
they are loaded, versioned and released together. A class anywhere in one library using a class
anywhere in another is a dependency of the one library on the other. A top-level class that is not a
package, such as a lone model file, is not a library. A class with an `experiment(...)` annotation is
an entry point nothing depends on, so what it uses is not counted. A cycle is reported on each library
being checked that is in it; a library that is loaded but not checked, such as a reference library, is
followed and never reported on. The desktop app, the CLI and the MCP server then report the same
findings however many libraries each checks at once. Waive a cycle that is meant with
`__MLQT(suppress="MLQT.Structure.DependencyCycle")` on the library it is reported on. Over MSL 4.1 it
reports one: `Modelica` and `ModelicaServices` use each other, which is how MSL is built.

◊ **A resource is reported only when MLQT can tell where it should be.** A `modelica://` URI into a
library that is not loaded cannot be resolved, so it is never reported: whether the file exists says
nothing about the library being checked. Nor is a header the C compiler supplies (`<stdio.h>` and the
rest of the standard library), whose absence from the library's `Resources/Include` is normal. Nor is a
`Library="…"` with no binary in the library's `Resources/Library`, because a tool also links the
system's own libraries, and MLQT cannot tell one from the other. Nor is a URI in documentation that
shows HTML as text — `&lt;img src=&quot;modelica://…&quot;&gt;`, which displays the markup as an
example rather than an image. Each reference is reported once per class, at the line where it is
written. Over MSL 4.1 and Buildings, the two rules together report five files that really are missing
and nothing else. Whether a file exists is read from disk each time the check
runs, so adding a missing file clears its finding on the next check.

⊗ **Two connectors are compared by what they carry.** A connector with members is compared by their
names and their `flow` or `stream` prefixes, inherited members included, so `Pin` (`v`, `flow i`)
and `HeatPort` (`T`, `flow Q_flow`) differ. Member types are not compared. A connector defined as a
value (`connector RealInput = input Real`, or one of type `SI.Voltage`) is that value's predefined
type, so a `RealOutput` may feed a `VoltageInput`; causality and units are other questions. An alias
(`connector PositivePin = Pin`) is the connector it names. Nothing is reported unless both ends are
known: a port that does not resolve (that is `MLQT.Reference.Undeclared`'s to report), a connector
that is encrypted or has a base that is not loaded, an `expandable` connector, whose members are
whatever is connected to it, and whatever a redeclaration decides — a port declared `replaceable`,
one reached through a replaceable component, or one whose class is replaceable — are all left alone.
The same pair either way round is one connection, reported once. A pair connected in both branches
of an `if` is two connections that never exist together, and is not a duplicate, nor is a pair in
the `else` branches of two different `if` statements; the same pair under two `if` statements on the
same condition is. `a[1]` and `a[2]` are different ports. Over MSL 4.1 the two rules judge 99% of its 9,627 connections
and report nothing; over Buildings they report 19 duplicates and no incompatible connection. Whether
a connector is left unconnected, and whether two ports' directions agree, are not checked yet.

**How deep a connect argument may reach** (`MLQT.Connection.DeepReference`). The Modelica Language
Specification 3.7, §9.1, allows two forms of connect argument: `c1.c2.….cn`, which starts at a
connector of the class and goes on through connectors inside it, and `m.c`, which is a connector `c`
of a component `m` that is not itself a connector. Subscripts may be written on any name in either
form. So `connect(gainV.u, stackBus.cellBus.v)` is fine where `stackBus` is the class's own
expandable bus, and `connect(button.y, aero.controlBus)` is fine. But
`connect(button.y, aero.controlBus.driverBus.x)` reaches past `aero`'s connector into its sub-bus,
and Dymola refuses it. OpenModelica accepts it, so a model can pass one tool and fail the other. The
fix is to connect `aero.controlBus` to a bus connector declared in the class and connect to that
bus's `driverBus.x`. A finding is reported only for an argument of three or more names whose first
name is a component of the class (inherited ones included) whose type MLQT can see is a `model` or
`block`. The names after the first are not resolved, because the rule does not depend on them and a
member of an expandable bus need not be declared. Two other cases are not judged, because under the
expandable-connector rules they are less clear-cut. One is whether each later name of a `c1.c2…`
argument is a connector. The other is whether `m.c`'s `c` is one. Over MSL 4.1 (6,487 classes) and
Buildings (7,510) the rule reports nothing. MSL's three-name arguments, such as
`stackBus.cellBus.v` in `Modelica.Electrical.Batteries.Utilities.BusTranscription`, all start at a
bus of the class.

⊞ **How a diagram's lines are judged** (the `MLQT.Diagram.*` rules). Each `connect` that has a
`Line` annotation is judged in the diagram's coordinates, against what each component's icon draws
and where each connector is placed, as MLQT draws the diagram. A component's connectors are part of
it, including those placed outside its icon's extent, so a line run between a block's input triangles
and its icon runs through the block. Lines to different signals of an expandable bus are different
connections, so two of them drawn along each other are a finding; lines to the same signal may share.
A library whose house style gathers lines to different signals into the bus along one last stretch
sets [Lines gathered into a bus](#lines-gathered-into-a-bus), and only lines that share their way
away from the bus are then reported.
A `connect` with no `Line` is not a finding, because Modelica allows one. Several things are left
alone because MLQT cannot be sure of them:

- a `connect` inside a `for`, `if` or `when`, and a `Line` whose points are an expression
- a component whose class is not loaded, does not resolve, is encrypted with no recovered icon, or
  extends a class that is not loaded: lines through it and lines ending on it are not judged
- a component with one of those sitting inside it: the hidden component may be drawn wholly inside
  it, which would make it a frame round other components, and a line may run through a frame
- where a line ends on a connector whose class is not loaded, or that MLQT cannot find on its
  component, and how it runs inside that component to get there. A signal of an expandable bus need
  not be declared, and a line to one may end anywhere on the bus
- where a line ends on a connector of a `replaceable` component, or of one declared with a
  replaceable class, whose connectors are whatever a redeclaration makes them

So checking a library with one of the libraries it uses left unloaded should add no finding, only
take some away. Checked over Buildings with and without the Modelica Standard Library loaded, it
does. A line is through a component only where it runs more than one unit inside the
component's icon, as an end is off its connector only more than one unit outside it. A line drawn
along the edge of a component, a fraction of a unit inside, reads as along the edge.

A line drawn with `smooth = Smooth.Bezier` is judged only at its ends. Its points are the control
points of a curve, not the corners of the line a viewer draws, so where the curve runs, whether it is
diagonal and what it runs along cannot be told from them.

Each rule gives one finding for each `connect` and each component or connector it is about, on the
`connect`'s line, however many places on that line are wrong; the message lists them, in diagram
coordinates. So a line through two components is two findings, and a line with both ends off their
connectors is two. A line along several others is one finding naming them all, and it goes on the later of each pair of `connect`s, so a trunk of lines
drawn on top of each other is a finding for each line after the first. A base class's lines are the base
class's findings, reported when it is checked. The exception is a base class's line through a
component the extending class declares. The extending class can only move that component, so the
finding is on the component's declaration, and an `__MLQT(suppress="...")` on that declaration waives
it. Anything else is waived on the class, since a `connect` cannot carry an annotation of its own.

![Screenshot: The Code Review tab showing a class with one finding from each of the four MLQT.Diagram line rules: a line through a component, a line along another connection's line, a line ending off its connector and a diagonal line, each on its connect equation.](Images/settings-reference-9.png)

Over the Modelica Standard Library 4.1.0 the rules report 225 findings: 149 lines off their
connectors (132 of them the transformers' lines to `core`, drawn to the edge of its icon rather than
to its connectors at the corners), 52 along another line (39 of them lines to different signals of a
bus drawn as one trunk, in the robot and battery examples; with lines gathered into a bus accepted,
20 along another line remain), 19 through a component and 5 diagonal.
Over Buildings, with MSL loaded, they report 1,183: 731 along another line, mostly control diagrams
that run several signal lines down one shared vertical or into a bus, 368 through a component, 82
off their connectors and 2 diagonal. Checked with MSL left unloaded, Buildings reports 871, every
one of them among the 1,183. A library that draws lines to an icon's edge on purpose can turn
`MLQT.Diagram.LineEndOffConnector` off and keep the others. Over MSL the four line rules add about 2
seconds to a check that otherwise takes about 3. The two placement rules,
`MLQT.Diagram.ComponentOutsideDiagram` and `MLQT.Diagram.ComponentOverlap`, judge components'
`Placement` boxes rather than lines, report 164 findings over MSL (31 outside, 133 overlaps) and add
no time that can be measured. The line counts were measured before smoothed lines were judged only at
their ends, so they may now be a little lower.

⊘ **What counts as obsolete, and who is told.** A class is obsolete when it carries the `obsolete`
annotation itself — a short class such as `type OldAngle = Real(...) annotation(obsolete="...")`
included — or sits inside a class that does; the annotation is not inherited, so extending an
obsolete class is a use of it, not a way of becoming one. A class that is obsolete itself, or sits
inside an obsolete one, may use others without a finding, since obsolete classes use each other. Each
obsolete class is reported once per class using it, at its first use. A class MLQT cannot read, such
as one in an encrypted library, shows no annotation and is never known to be obsolete. Over MSL 4.1
the rule reports nothing. Over Buildings it reports 84 uses, all inside `Buildings.Obsolete`: the
library keeps validation models and older sequences there beside the obsolete classes they use,
without marking them. A holding package like that is waived for every class inside it with
`__MLQT(suppress="MLQT.Reference.Obsolete")` on the package. Whether a library is compatible with a
given version of the Modelica Standard Library is not checked yet.

#### Accepting a tool's built-ins

Dymola and OpenModelica each provide names that no library declares, and code using them works in
that tool and no other. While `MLQT.Reference.Undeclared` is not **Off**, the Static analysis section
shows **Accept the built-in functions and flags of:** directly under the rule, with a **Dymola** and an
**OpenModelica** checkbox. The choice is stored as `AcceptedToolBuiltIns` in `settings.json`, and it
narrows that one rule's findings rather than switching anything on or off:

| `"AcceptedToolBuiltIns"` | What is accepted as declared |
|--------------------------|------------------------------|
| `[]` | Default. Nothing: every use of a tool's built-in is reported, and the finding names the tool. For a library that has to load in any tool |
| `["Dymola"]` | Dymola's built-in functions (`classDirectory()`, `DymolaVersion()` and the rest), its flags in the `Advanced` and `Hidden` packages, and every function whose name starts with `Dymola_AST_` |
| `["OpenModelica"]` | Everything in the `OpenModelica` package (`OpenModelica.Scripting` and the rest) |
| `["Dymola", "OpenModelica"]` | Both |

![Screenshot: The undeclared-names row of the Static analysis section set to Warning, with "Accept the built-in functions and flags of:" and the Dymola and OpenModelica checkboxes directly under it, both unticked.](Images/settings-reference-8.png)

A tool's name counts only where the loaded libraries do not declare the whole of it: a library's own
class called `plot` is what `plot` means there, whichever tools are ticked. A name that the libraries
declare only part of is still the tool's. `import Modelica.Utilities.Strings.*;` brings MSL's
`Strings.Advanced` package into scope, which has no `Translation`, and Dymola still reads
`Advanced.Translation.EnableCodeExport` as its own flag. Where Dymola is not accepted, that finding
says the name is Dymola's.

#### Strict Modelica 3.7 syntax

MLQT's grammar is the [Modelica 3.7 concrete syntax](https://specification.modelica.org/maint/3.7/modelica-concrete-syntax.html),
widened wherever Dymola accepts more, so that MLQT can load what Dymola loads. `MLQT.Conformance.Grammar`
reports each place a class relies on one of those widenings. Each finding's discriminator starts with
the code below, so a baseline or a suppression can tell them apart.

| Code | What the grammar accepts | What MLS 3.7 says |
|------|--------------------------|-------------------|
| `leading-annotation` | A class annotation before the class's elements, as well as at the end | `composition` has one class annotation, after everything else. An annotation that is all a class body holds is at the end, and is not reported |
| `base-prefix` | `type T = parameter Real`: any of `flow`, `stream`, `discrete`, `parameter`, `constant` before a short class's base | `base-prefix` is `[ input \| output ]` |
| `assignment-modification` | `Real x := 1`, `Real y(start := 2)` | `modification` uses `=` only |
| `der-statement` | A statement starting with `der` that is anything other than `der(x) := expression`: several arguments, an expression, or a call | `der "(" component-reference ")" ":=" expression` |
| `comprehension` | `f(a, b for i in 1:n)`, `{a, b for i in 1:n}`, and `(e)[i for i in 1:n]` | `for` follows a single expression only, and a parenthesised expression takes `array-subscripts` |
| `string-escape` | A backslash before any character, in a string or a quoted identifier | `S-ESCAPE` is `\'` `\"` `\?` `\\` `\a` `\b` `\f` `\n` `\r` `\t` `\v`. Write `\\` for a backslash in documentation HTML or a Windows path |
| `quoted-identifier-whitespace` | A tab or line break inside a quoted identifier | `Q-CHAR` includes the space and no other white space |
| `reserved-name` | `time` as an ordinary identifier (`Real time;`, `a.time`), and an element or enumeration literal named `Real`, `Integer`, `Boolean` or `String` | `time` is a keyword in 3.7, usable only as the time variable, and §2.3.3 forbids declaring an element with a predefined type's name |

The grammar is also **narrower** than MLS 3.7 in a few places, and code using them does not parse in
MLQT at all. A unit on a literal (`1 'm'`, new in 3.7), `(expression).name` and `(expression)[:]`, the
empty quoted identifier `''`, white space inside an import's `.*` or `.{`, and a comment between two
top-level classes of one file are reported as syntax errors (`MLQT.Parse.SyntaxError`), not by this rule.

### Matching Dymola on `package.order`

Dymola reports an incomplete `package.order` itself, on load:

```
Warning: The package.order is incomplete, since the class Bad in file/directory .../Sub/Bad.mo is missing.
```

MLQT's `MLQT.Structure.PackageOrder` answers a **larger** question than that, in two ways:

- it also reports *stale* entries — an entry naming a class or member that is not there, which
  Dymola says nothing about;
- it reports a class stored in a file whose name does not match it. Dymola resolves a package's
  children by file name, in exactly two places — `Package/Name.mo` and `Package/Name/package.mo` —
  so a `Widget.mo` holding `model Odd` is a class it cannot load from there and never warns about.
  MLQT reads every `.mo` file in a package directory and takes each class's own name, so it loads
  that class and can see that `package.order` does not list it.

A *duplicate* — a name listed more than once, compared after trimming whitespace — is reported in
both modes. Nothing records what Dymola does with one, and a file two tools may read differently is
worth a warning whichever of them is right. Saving the package writes each entry once, where it was
first listed, so formatting the package removes the duplicate.

Neither tool descends into a directory with no `package.mo`, so a `.mo` file in an ordinary folder is
invisible to both.

In the app this is the switch **Report only the package.order problems Dymola would warn about**,
shown in the Static analysis section directly under `MLQT.Structure.PackageOrder` while that rule is
not **Off**. In `settings.json` it is `PackageOrderMatchesDymola`:

| Setting | Effect |
|---------|--------|
| `"PackageOrderMatchesDymola": false` | Default. MLQT's full answer: stale entries, duplicates, and every unlisted child wherever it is stored. |
| `"PackageOrderMatchesDymola": true` | Only what Dymola would warn about: an unlisted child stored where Dymola looks for it — plus duplicates. |

Switch it on for a repository whose agreed standard is "no warnings on load in Dymola" — MLQT's gate
is then the same gate rather than a stricter one that fails a build over something the tool of record
accepts. It narrows one rule's findings and does not switch anything off, so the rule still has to be
enabled for either answer.

What it removes is worth keeping unless you have that reason. A stale entry is usually a class that
was renamed or deleted and left behind, and a class in a mismatched file name is a class Dymola
cannot load at all — which is a more serious problem than the one this rule usually reports, not a
less serious one.

### Lines gathered into a bus

Each signal of an expandable connector (a bus) is a connection of its own, so
`MLQT.Diagram.LineAlongAnotherLine` reports lines to two different signals drawn along the same
stretch: on the diagram they read as one connection. Some libraries draw every bus that way all the
same, the signals' lines joining and sharing the last stretch into the bus, and read it as signals
gathered into it. For a library with that house style, switch on **Accept lines to different bus
signals sharing their way into the bus**, shown in the Static analysis section under
`MLQT.Diagram.LineAlongAnotherLine` while that rule is not **Off**. In `settings.json` it is
`BusLinesMayGather`:

| Setting | Effect |
|---------|--------|
| `"BusLinesMayGather": false` | Default. Lines to different signals of one bus are reported wherever they run together, the last stretch into the bus included. Draw each to its own point on the bus, as the MCP server's `route_connections` does. |
| `"BusLinesMayGather": true` | A stretch two signals' lines share is accepted when it runs into the bus they both end on. A stretch they share anywhere else - running together across the diagram, then parting - is still reported. |

Lines to the *same* signal may always run together; they are one connection. The MCP server reads
the setting too: with it on, its layout view does not list such lines as faults, and a plain
`route_connections` leaves them as drawn.

### Excluding whole libraries from the checks

A repository often holds the libraries under development alongside their test-case and example
libraries, where the same rules are not wanted. `ExcludedLibraries` lists the top-level library names
to leave alone:

```jsonc
{
  "ClassHasDescription": true,
  "ExcludedLibraries": ["Examples", "*_Tests"]
}
```

- Matched against the **first segment** of a class id — the library name — so `"Tests"` excludes
  `Tests.SomeCase` but not `Lib.Tests.Thing`.
- Case-insensitive, and `*` is a wildcard, so `"*_Tests"` covers `Foo_Tests` and `Bar_Tests`.
- An excluded library is still **loaded**, and still counts as a *user* of everything it references —
  so excluding your test library will not make the code it exercises look unused. Only the reporting
  is suppressed.
- **Parse errors are still reported.** Those say the file could not be read at all rather than
  expressing an opinion about its style; see [cli.md](cli.md#diagnostics).
- `mlqt check` prints `note: N class(es) skipped as excluded libraries`, so a mistyped name shows up
  as an unexpected number rather than as a quiet pass.

Honoured identically by the desktop app, the CLI and the MCP server. In the app it is edited under
**Excluded libraries** in the repository settings dialog.

† **Needs dependency analysis.** The `mlqt check` CLI runs it automatically when one of these rules is
enabled (you'll see `note: running dependency analysis…`), and so does the MCP server's `mlqt_check`
on a library. In the GUI these rules produce findings once dependency
analysis has run in the load/analysis pipeline. Graph findings appear in Code Review alongside the
per-class ones and are re-run for the affected repository after an incremental re-check (e.g. following
a VCS operation or a file edit), so they stay in step with the per-class findings.

**Enabling them via JSON.** Add on/off toggles to `settings.json` (each enabled rule takes the default
severity above) — equivalent to choosing the default severity in the dialog:

```json
{
    "CheckDuplicateDeclarations": true,
    "CheckDuplicateImports": true,
    "CheckMissingUnits": true,
    "CheckUnusedImports": true,
    "CheckPackageOrder": true,
    "PackageOrderMatchesDymola": false,
    "BusLinesMayGather": false,
    "CheckUsesUndeclared": true,
    "CheckUsesDeclaredUnused": true,
    "CheckUnusedClass": true,
    "CheckUnusedPublicClass": true,
    "CheckShadowing": true,
    "CheckUnusedMembers": true,
    "CheckUndeclaredNames": true,
    "AcceptedToolBuiltIns": [],
    "CheckGrammarConformance": true,
    "CheckMissingResources": true,
    "CheckAbsoluteResourcePaths": true,
    "CheckDependencyCycles": true,
    "CheckIncompatibleConnections": true,
    "CheckDuplicateConnections": true,
    "CheckDeepConnectorReferences": true,
    "CheckObsoleteClasses": true,
    "CheckLinesThroughComponents": true,
    "CheckLinesAlongOtherLines": true,
    "CheckLineEndsOffConnectors": true,
    "CheckDiagonalLines": true,
    "CheckComponentsOutsideDiagram": true,
    "CheckComponentOverlaps": true
}
```

Or set an explicit severity (`Off`/`Info`/`Warning`/`Error`) per rule with the id-keyed map — this
also works for the built-in style rules:

```json
{
    "RuleSeverities": {
        "MLQT.Units.MissingUnit": "Error",
        "MLQT.Unused.Class": "Info"
    }
}
```

`MLQT.Structure.SingleFilePackage` has no on/off key of its own: it is set in `settings.json` through
`RuleSeverities`, for example `"MLQT.Structure.SingleFilePackage": "Warning"`.
`MLQT.Structure.WithinClause` has no on/off key either, and is enabled with
`"MLQT.Structure.WithinClause": "Error"`.

A per-finding waiver can be written into the source with a `__MLQT(suppress="<rule id>")` annotation
(see [Code Review](code-review.md#suppressing-a-rule)).

### Spell Checking

| Setting | Rule id | Default | Description |
|---------|---------|---------|-------------|
| **Spell check every description string** | `MLQT.Spelling.Description` | Off | Runs spell checking on all description strings in the library. Helps catch typos in the short text that appears in class, parameter, and variable descriptions. |
| **Spell check all documentation** | `MLQT.Spelling.Documentation` | Off | Runs spell checking on the HTML content in `annotation(Documentation(info="..."))` sections. Since documentation is often user-facing, catching spelling errors here is valuable. |
| **Language dictionaries** | — | English (US), English (UK) | Multi-select dropdown, just below the two severity rows and shown only while at least one of them is not **Off**, choosing which language dictionaries this repository is checked against. A word is correct if it appears in **any** selected dictionary; selecting none falls back to the two bundled English dictionaries. Additional languages can be imported using the **Import Language** button (requires a Hunspell `.aff` and `.dic` file pair). Imported dictionaries are stored at `%LocalAppData%/MLQT/Dictionaries/`. The choice is saved to the repository's `.mlqt/settings.json`, so CI checks against the same dictionaries — and MLQT warns here when this machine has no dictionary for a language the settings ask for. |

The spell checker automatically skips Modelica keywords, camelCase identifiers, ALL_CAPS constants, words with digits or underscores, HTML tag names, decoded HTML entities, component/variable names declared in the current model, and model names from all loaded libraries. A built-in list of Modelica and engineering terms (Modelica, Dymola, Jacobian, revolute, enthalpy, thyristor, linearization, etc.) is also included, in the spelling of the language you selected. The possessive of an accepted word is accepted too, so a name in the repository's word list does not come back as a mistake the moment it is written as "Stodola's".

Spelling findings appear in the **Code Review** findings table with the line number where the misspelled word appears. Clicking a finding navigates to the model and scrolls the misspelled word into view, underlined in the code. Right-clicking the underlined word opens a correction menu with options to apply a suggested or custom spelling, accept the word into the repository's word list, ignore the finding, or close the menu. See [Spell Checking](spell-checking.md) for full details.

#### Accepted Spellings

Words that no dictionary knows but that are not mistakes (company names, domain terms, abbreviations) are kept per repository, in `.mlqt/dictionary.txt` beside `settings.json`. Committing it means the app and `mlqt check` in CI accept the same words and report the same spelling findings.

The **Accepted spellings** expandable panel in this repository's settings — shown, like the dictionary dropdown, only while at least one spell-check rule is not **Off** — lets you add, remove, filter, import, and export them. Words can also be added by right-clicking an underlined misspelled word in the Code Review code viewer and choosing **Add to Dictionary**, which writes to the list of the repository owning that class — the fastest workflow.

A word applies only to the repository holding it; the same term in another repository has to be accepted there too. Earlier versions kept one machine-wide list at `%LocalAppData%/MLQT/custom_dictionary.txt`; it is no longer used for checking, and an **Import machine list** button appears while it exists so its words can be copied into a repository.

![Screenshot: The Spell checking section of the Edit Repository Details dialog, showing the two spell-check severity rows and the Off/Info/Warning/Error choice on each.](Images/settings-reference-6.png)

---

## Understanding "Apply Formatting Rules"

The **Apply formatting rules** setting is the most impactful setting in MLQT and deserves special attention.

### When "Apply Formatting Rules" Is Off (Default)

The formatting rules (One of each section, Imports first, Components before classes, etc.) behave purely as **style checks**. MLQT will:

- Analyze your code structure against the enabled rules
- Report any findings as findings in the Code Review tab
- **Never modify your files**

This is the safe default. You can see what your code looks like relative to the rules without any risk of changes.

### When "Apply Formatting Rules" Is On

MLQT will **automatically restructure your Modelica source code** to comply with the enabled formatting rules. This happens:

- **At startup** — Only files that VCS reports as modified, added, or untracked are formatted. MLQT assumes the rest of the repository is already correctly formatted (see [Formatting Philosophy](#formatting-philosophy) below).
- **When you apply repository settings with formatting changes** — Changing a formatting switch, or turning **Apply formatting rules** on, reformats every file in the repository immediately. (A formatting switch changed while **Apply formatting rules** stays off reformats nothing.)
- **After VCS operations that change files** (update, checkout, switch branch, merge, revert) — Only the files that VCS reports as changed after the operation are formatted.
- **Before opening the commit dialog** — MLQT formats any modified files that haven't been formatted yet, ensuring committed code always follows the rules.
- **When you click "Format All Files"** in the Edit Repository Details dialog — Forces a full reformat of every file in the repository.
- **When you manually trigger a refresh** — Formats any files flagged as changed by the file monitor.

#### What Formatting Does

When formatting is applied, MLQT parses each Modelica file, restructures the internal sections of each class according to the enabled rules, and writes the file back. For example:

- If **One of each section** is on, multiple `public` sections will be merged into a single `public` section, multiple `protected` sections into one, etc.
- If **Imports first** is on, `import` statements will be moved to the top of each section, followed by `extends` clauses.
- If **Initial equation first** is on, the `initial equation` section will be placed before the `equation` section.

#### Formatting Philosophy

MLQT assumes that once a repository has been formatted, it stays formatted. This means:

- **Startup is fast** — MLQT only formats files that VCS reports as changed since the last commit, not the entire repository.
- **Initial deployment requires a one-time full format** — The first time you enable formatting rules on an existing repository, use the **Format All Files** button to bring every file into compliance. A progress dialog shows while this runs (it can take several minutes for large repositories).
- **After the initial pass, only modified files are reformatted** — Each developer's changes are formatted before commit, keeping the repository consistently formatted without re-scanning everything on every startup.

#### Important Implications

1. **Files will be modified on disk.** The formatter writes changes directly to your Modelica source files. These changes will appear as modifications in your version control system.

2. **Changes are structural, not cosmetic.** The formatter reorders declarations and sections within classes. It does not change indentation style, whitespace, or naming.

3. **This is safe but significant.** The formatter only moves existing code — it never deletes code or changes semantics. However, the resulting diffs can be large on the initial formatting pass.

4. **Coordinate with your team.** Since repository settings are shared (see below), enabling formatting on a shared repository means everyone's files will be reformatted on the initial pass. It's best to agree on formatting rules as a team, apply the initial format in a dedicated commit, and then all subsequent changes are formatted incrementally.

5. **Initial formatting may produce large diffs.** When you first enable formatting rules on an existing library, use "Format All Files" to reformat the entire repository. Consider doing this on a new branch, reviewing the changes, and then merging.

![Screenshot: The Code Review tab showing a model with style checking findings for formatting rule findings (e.g., "This class contains more than 1 public section" or "This class does not have its import statements before the rest of the class definition").](Images/settings-reference-7.png)

---

## Where Settings Are Stored

MLQT uses a two-tier storage approach for settings:

### Application-Level Settings

Application settings (UI theme, syntax highlighting, external tool paths and reference-library paths) are stored in a `settings.json` file of MLQT's own:

| Platform | Location |
|----------|----------|
| Windows | `%LocalAppData%\MLQT\settings.json` |
| Linux | `~/.local/share/MLQT/settings.json` |

If you used an MLQT release from before Linux was supported, your settings were held in the Windows application preferences store instead. They are copied into the file above automatically the first time the newer version runs; the old ones are read and never modified, so going back to an older release loses nothing.

These settings are:
- **Personal** — Each user has their own copy
- **Machine-local** — They do not move between machines
- **Not version controlled** — They are not stored in any repository

This also includes the project/repository configuration (which projects exist, which repositories each project contains, local paths, etc.).

### Repository-Level Settings (`.mlqt/settings.json`)

Style checking, formatting, commit, and spell checking settings for each repository are stored in a file called `settings.json` inside a `.mlqt` directory at the root of the repository. The repository's accepted spellings sit beside it in `dictionary.txt` — a plain list, one word per line, with `#` comment lines allowed. A word MLQT adds goes in alphabetical place among the words, and the comments and blank lines stay where they are:

```
your-repository/
    .mlqt/
        settings.json
        dictionary.txt
    MyLibrary/
        package.mo
        ...
```

The `settings.json` file holds the repository-specific settings in JSON format. The example below shows a selection of them; a saved file also carries keys not shown here, such as `RuleSeverities`, `ExcludedLibraries`, `PackageOrderMatchesDymola` and the `Check*` switches described above:

```json
{
    "CommitRequiresIssueNumber": false,
    "IssueNumberAtEnd": false,
    "ApplyFormattingRules": true,
    "ImportStatementsFirst": true,
    "ComponentsBeforeClasses": false,
    "DeclarationOrder": false,
    "OneOfEachSection": true,
    "DontMixEquationAndAlgorithm": false,
    "DontMixConnections": false,
    "InitialEQAlgoFirst": false,
    "InitialEQAlgoLast": false,
    "ClassHasDescription": true,
    "ClassHasDocumentationInfo": false,
    "ClassHasDocumentationRevisions": false,
    "ClassHasIcon": false,
    "ParameterHasDescription": true,
    "ConstantHasDescription": false,
    "FollowNamingConvention": true,
    "NamingConvention": {
        "PresetName": "Modelica Standard",
        "ModelNaming": 2,
        "FunctionNaming": 1,
        "BlockNaming": 2,
        "ConnectorNaming": 2,
        "RecordNaming": 2,
        "TypeNaming": 2,
        "PackageNaming": 2,
        "ClassNaming": 2,
        "OperatorNaming": 2,
        "PublicVariableNaming": 1,
        "PublicParameterNaming": 1,
        "PublicConstantNaming": 1,
        "ProtectedVariableNaming": 1,
        "ProtectedParameterNaming": 1,
        "ProtectedConstantNaming": 1,
        "AllowUnderscoreSuffixes": true,
        "ExceptionNames": [],
        "AdditionalPatterns": {
            "model": ["^[A-Z][a-zA-Z]+(_\\d+)+$"]
        }
    },
    "SpellCheckDescription": false,
    "SpellCheckDocumentation": false,
    "SpellCheckLanguages": ["en_US", "en_GB"],
    "ValidateModelReferences": false,
    "SvnBranchDirectories": ["trunk", "branches", "tags"],
    "FormattingExcludedModels": []
}
```

### Why Settings Are Stored in the Repository

The `.mlqt/settings.json` file is deliberately placed inside the repository directory so it can be **committed to version control** alongside the Modelica source code. This design has several benefits:

1. **Team consistency** — When a team agrees on style rules and formatting settings, those rules are shared through the repository. Every team member who loads the repository in MLQT automatically gets the same settings.

2. **Repository-specific rules** — Different libraries may have different conventions. A legacy library might have relaxed rules, while a new library enforces strict style guidelines. Each repository carries its own rules independently.

3. **Settings travel with the code** — When you clone or check out a repository, the MLQT settings come with it. There is no separate configuration step needed for new team members.

4. **Audit trail** — Because the settings file is version controlled, changes to the team's style rules are tracked in the repository history. You can see who changed a rule and when.

5. **Branch-specific rules** — If you create a branch to tighten formatting rules, the settings change is part of that branch and can be reviewed in a pull request alongside any formatting changes.

### When Settings Are Loaded and Saved

- **On repository load:** MLQT reads `.mlqt/settings.json` from the repository root. If the file does not exist, default settings are used — every rule off — and a new file is written with them. **An existing file is never rewritten by loading**, switching project or reordering repositories — so opening MLQT never leaves a modified settings file in a commit dialog.
- **On settings change:** When you click **Apply** in the Edit Repository Details dialog, MLQT writes the updated settings to `.mlqt/settings.json` and also saves the repository configuration to the application settings. The file keeps its own line endings, and if nothing in it would change it is not touched.
- **After a version-control operation:** after an update, pull, merge, branch switch, checkout of a revision or revert made in MLQT, the repository's `.mlqt/settings.json` is read again before the changed files are formatted and checked (a revert's files are not formatted), so settings a colleague committed take effect with the update. If they check classes differently, every class in the repository is checked again under them; the files the operation changed are formatted with them, and no others. A file a merge left unreadable is reported, and the settings in use are kept.
- **After a settings change:** Style checking is re-run for that repository alone. Findings for the project's other repositories are left as they are — their rules have not changed, so there is nothing to re-check.
- **The `.mlqt` directory is created automatically** if it does not exist when settings are first saved.

> **Tip:** Add the `.mlqt/` directory to your version control system. You may want to add `.mlqt/settings.json` to your repository's tracked files and commit it so your team shares the same settings. If individual developers need to override settings locally, they can change them in MLQT — the changes will appear as local modifications that they can choose not to commit.

---

## Settings Workflow Recommendations

### For New Teams

1. Start with all settings off (the default)
2. As a team, decide which style guidelines matter for your project
3. Enable the agreed-upon style guidelines and review the reported findings
4. Once the team is comfortable, consider enabling formatting rules
5. Enable "Apply formatting rules" and click **Format All Files** to do the initial formatting pass
6. Review and commit the formatting changes on a dedicated branch
7. Commit the `.mlqt/settings.json` file so the team shares the settings
8. Going forward, only modified files are reformatted — startup remains fast

### For Existing Projects

1. Load your repository in MLQT
2. Enable style guidelines one at a time to assess the number of findings
3. Fix findings incrementally or accept them
4. Only enable "Apply formatting rules" after the team has agreed on the structural rules
5. Click **Format All Files** to do the initial formatting pass and commit it as a single change
6. After the initial pass, MLQT only reformats files you modify — no more slow full-library formatting on every startup

### For Individual Developers

If you are working alone, you can freely enable any combination of settings. The formatting rules are especially useful for maintaining consistent code structure across your libraries without having to think about section ordering manually.
