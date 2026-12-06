# MLQT CLI (`mlqt`)

A headless, cross-platform command-line tool that style-checks a Modelica library and reports
findings. It runs the same checks as the MLQT desktop app, with no UI and no desktop dependency. It
ships for Windows and Linux, and is suited to CI pipelines.

> For a step-by-step guide to setting up the CI quality gate on a real library (enable rules,
> baseline existing debt, gate on new findings, wire into TeamCity/GitHub), see
> [ci-quality-gate.md](ci-quality-gate.md). This page is the option reference.

## Install

**With MLQT itself.** The platform installers carry the CLI alongside the desktop application and
the MCP server — see [installation.md](installation.md). On Linux the `.deb` puts it at
`/usr/bin/mlqt` and bundles the .NET runtime, so a build agent needs nothing else:

```bash
sudo apt install ./mlqt_<version>_amd64.deb && mlqt --version
```

On Windows the installer offers to put `mlqt` on your `PATH`.

### On a machine you do not want a desktop application on

There is one artefact per platform and the CLI is inside it, so this is the same download either
way — the Linux `.deb` is the whole answer for a build agent, and it carries its own .NET runtime.

A `dotnet tool` package and a standalone Linux tarball used to be published as well. **Both are
gone.** `dotnet tool install` is an *SDK* command, so shipping the CLI that way obliged every build
agent to install the .NET SDK in order to run a linter — which is the opposite of what a headless
tool is for. The installers were the better answer, and keeping three routes to one binary meant
three things to keep in step.

If you have a `.nupkg` or a `.tar.gz` from an earlier release they keep working; nothing has changed
about the CLI itself.

## Usage

```
mlqt check <library-path> [options]
```

`<library-path>` is a Modelica library directory (a package with a `package.mo`, or a flat folder
of `.mo` files) or a single `.mo` file.

There are three other commands: `mlqt baseline` ([below](#baseline--ratchet)) manages the
accepted-debt file, `mlqt compare` ([below](#comparing-two-copies-of-a-library)) lists the classes one
copy of a library has that another does not, and `mlqt hook`
([below](#running-the-check-before-each-commit)) installs the check as a git pre-commit hook.

| Option | Description | Default |
|--------|-------------|---------|
| `--config <path>` | Settings file to use | the nearest `.mlqt/settings.json` at or above `<library-path>`, stopping at the working-copy root; built-in defaults if there is none |
| `--baseline <path>` | Classify findings against a baseline (new vs accepted debt) | none |
| `--changed-from <ref>` | VCS ref to diff against, to escalate debt in changed models ([what a `<ref>` may be](#what-a-ref-may-be)) | none |
| `--touched-debt warn\|fail\|ignore` | Existing debt in a model the change touched: report it, gate on it, or leave it out of the report entirely | `warn` |
| `--format console\|json\|junit\|sarif\|teamcity\|markdown\|review` | Output format ([details](#output-formats)) | `console` |
| `--sarif-base <path>` | Directory the file paths in SARIF output are written relative to. Set it to the repository root when the library is a subdirectory | the library |
| `--sarif-include-accepted` | Keep accepted debt in SARIF output. Off by default — see [SARIF and GitHub](#sarif-and-github) | off |
| `--out <file>` | Write the primary output to a file instead of stdout | stdout |
| `--report <fmt>:<file>` | Also write this format to this file. <fmt> accepts the same values as `--format`. Repeatable — see [Several reports from one run](#several-reports-from-one-run) | none |
| `--fail-on off\|warning\|error` | Exit non-zero when findings reach this level | `error` |
| `--min-coverage <spec>` | Fail when coverage is below a percentage — see [Gating on coverage](#gating-on-coverage). Repeatable | none |
| `--coverage-ratchet` | Fail when any dimension is below the last recorded snapshot | off |
| `--no-color` | Disable coloured console output (also honours `NO_COLOR`) | colour on a TTY |
| `--no-suppress` | Ignore `__MLQT` suppression annotations, to audit what has been waived — see [Suppressing intentional findings](ci-quality-gate.md#suppressing-intentional-findings) | off |
| `--dependency <path>` | Load another library so references resolve; never reported on. Repeatable | none |
| `--allow-version-mismatch` | Continue despite a dependency version mismatch (findings may not be real) | off |
| `--metrics` | Record a coverage snapshot in the repository's `.mlqt/metrics-history.json` (the nearest directory at or above `<library-path>` holding a `.mlqt` directory, else the working-copy root, else the library's own directory) | off |
| `--metrics-out <path>` | Record it somewhere else instead (implies `--metrics`) | — |
| `--metrics-force` | Record even when the numbers are unchanged (implies `--metrics`) | off |
| `--timings` | Print where the run's time went to stderr when it finishes: parsing, each style rule by name, each whole-graph analysis | off |
| `-h`, `--help` | Show help and exit `0`: on its own (`mlqt --help`, `mlqt help`) or after any command (`mlqt check --help`) | |
| `--version` | Print the tool's version and exit. Used on its own, not with `check` | |

**Relative paths.** `--config`, `--baseline`, `--sarif-base` and `--metrics-out` are resolved against
`<library-path>` (its directory, when it is a file), not the current directory, so
`--baseline .mlqt/baseline.json` finds the library's baseline from wherever the command is run.
`--out` and `--report` are resolved against the current directory, and so is `--dependency`.

**What goes where.** The report goes to stdout (or `--out`); every `note:`, `warning:` and `error:`
line goes to stderr, so a pipeline can parse stdout without filtering. Every run starts by naming the
settings it used — `note: settings from <path>`, or `note: settings from built-in defaults`.

### Exit codes

| Code | Meaning |
|------|---------|
| `0` | No findings at or above `--fail-on` |
| `1` | Findings at or above `--fail-on` |
| `2` | Usage, load or setup error (bad path, unreadable config, dependency version mismatch) — and any unexpected failure inside `mlqt` itself, which is reported as a defect to report rather than left as a crash |

Because most built-in **style** rules report at **warning** severity by default
(`MLQT.Duplicate.Declaration`, `MLQT.Structure.WithinClause`, `MLQT.Reference.Undeclared`,
`MLQT.Resource.Missing` and `MLQT.Connection.Incompatible` are Error, `MLQT.Unused.PublicClass` is
Info), `--fail-on error` is largely report-only for them (it surfaces their findings but exits `0`
— except on those five). Use `--fail-on warning` for a
strict gate, or `--fail-on off` to never fail.

Two things do report as errors and so fail even the default gate. **Diagnostics** are one — see
[below](#diagnostics). The other is a **layout rule the formatter is maintaining**: with
`applyFormattingRules` on, MLQT rewrites every class on save to satisfy the ordering rules, so a
violation that survives that means something is wrong rather than untidy. See
[How severely these are reported](settings-reference.md#how-severely-these-are-reported).

Those ordering rules also need `MLQT.Style.OneOfEachSection`, which is the only mode in which the
formatter reorders anything; without it they do not run and `mlqt check` warns that they are inert.
Worth checking if a hand-written settings file has stopped producing ordering findings — see
[One of each section is required by the rest](settings-reference.md#one-of-each-section-is-required-by-the-rest).

## Resolving references into other libraries

`mlqt check <path>` loads only what is under that path. A reference into a library it has not loaded
cannot resolve. Rules built on the three-state footing (`MLQT.Reference.Undeclared`,
`MLQT.Reference.ModelReferences`, `MLQT.Reference.Obsolete`, `MLQT.Structure.DependencyCycle`, the
`MLQT.Resource.*`, `MLQT.Connection.*` and `MLQT.Diagram.*` rules) then say
nothing about it, since MLQT cannot tell whether it is broken — so the reference goes unchecked. Others
report findings the code did not earn — most visibly `MLQT.Doc.ClassIcon`, which cannot see that an
icon is inherited from `Modelica.Icons.*`.

`--dependency <path>` loads a library for resolution only. It is never reported on — you want MSL's
classes visible, not MSL's findings:

```bash
mlqt check ./ExternData --dependency /path/to/ModelicaStandardLibrary
```

The flag is repeatable, and each path is discovered the same way as the positional argument, so
pointing it at an MSL checkout picks up `Modelica`, `ModelicaServices` and the rest in one go. The run
says what it loaded:

```
note: loaded Modelica, ModelicaReference, ModelicaServices, ModelicaTest, … for reference resolution
      (not reported on)
```

On ExternData this removes 96 findings — 91 inherited icons and all 5 `modelica://` references — which
is the same effect as adding MSL to the project in the desktop app.

A dependency is never another copy of a library being checked. A simulation tool's library folder
usually ships its own MSL, so pointing `--dependency` at that folder while checking an MSL checkout
finds a second `Modelica`; it is not loaded, and the run says which copy is used:

```
note: not loading dependency 'Modelica' at C:\...\Library\Modelica 4.1.0: the copy at C:\...\MSL\Modelica is used
```

Of two dependencies that are copies of one library, the one named first is used.

### Encrypted libraries

`--dependency` also accepts a commercial library that ships **encrypted** — a directory holding a
`package.moe` with no readable source. MLQT recovers its classes from the vendor's generated `help/`
documentation, which is enough for references into it to resolve and for icons inherited from it to
be seen:

```bash
mlqt check ./MyLibrary --dependency "C:\Program Files\SimulationTool\Modelica\Library\VendorLibrary 1.0.0"
```

```
note: loaded VendorLibrary for reference resolution (not reported on)
```

An encrypted library found *inside* the checked path is loaded the same way and likewise never
reported on: checking needs Modelica source, and an encrypted library has none. A path holding
**only** encrypted libraries is therefore an error (exit code 2) naming them, not a pass over nothing.
A library shipping no documentation is called out rather than passed over silently:

```
warning: encrypted library 'VendorMultiBody' ships no usable documentation, so its classes cannot be
         recovered; references into it stay unresolved
```

See [encrypted-libraries.md](encrypted-libraries.md) for what is and is not recovered.

### Version mismatches stop the run

The versions a library declares in its `uses(...)` annotation are compared against the copies actually
loaded. A disagreement **stops the check** before any findings are reported:

```
$ mlqt check ./ExternData --dependency /path/to/msl-4.x
error: dependency version mismatch
       ExternData declares Modelica 3.2.2, but 4.2.0 dev is loaded
       Checking against the wrong version reports findings that are not real, so this check has
       been stopped.
       Point --dependency at the declared versions, or update the uses(...) annotation to match
       what you have.
       If the difference is deliberate (a conversion(noneFromVersion=...) covers it, say), pass
       --allow-version-mismatch.
                                                                                       (exit 2)
```

References still *resolve* against the wrong version, but against classes that may have moved, been
renamed or changed signature — so the run would report a pile of findings that are not real. Handing
those back is worse than refusing: someone would spend a morning on them.

The exit code is **2 (setup error)**, not 1 (gate failed). In CI those mean different things: fix your
invocation versus fix your code. `baseline create`/`update`/`prune` refuse for the same reason — a
baseline taken against the wrong versions bakes unreal findings into the ledger, where they are far
harder to notice.

`--allow-version-mismatch` downgrades it to a warning and continues. It exists because a
`conversion(noneFromVersion=...)` annotation can make a version difference legitimate and MLQT does not
read those; the run then says plainly that its findings may not be real.

Comparison is by version segment, and a shorter declaration matches a longer version: `4.0` covers
`4.0.0`, and a build suffix on the loaded copy (`4.2.0 dev`) is not treated as a disagreement with a
declared `4.2.0`. A loaded copy that states no version at all counts as a disagreement
(`… but the loaded copy states no version`). A declared dependency that is not loaded at all is not
reported here — that shows up
as unresolved references instead.

**Pass the same set to `baseline` as to `check`.** A baseline generated with MSL loaded and then
checked without it sees a pile of findings the change did not cause. The baseline records the
dependency library *names* (not paths, which differ between a laptop and a CI agent) and the check
warns:

```
warning: the baseline was generated with a different configuration
         not loaded this time: Modelica, ModelicaServices — references into them will not resolve
         Pass --dependency <path> for each, or references into them resolve as findings that the
         change did not cause.
```

## Diagnostics

Three findings are reported that are not style rules:

| Rule id | Meaning |
|---------|---------|
| `MLQT.Parse.SyntaxError` | The file has a syntax error. The parser recovered, so the class still loaded — but part of it was misread. |
| `MLQT.Parse.Failure` | The file could not be parsed at all. No classes were extracted from it and nothing in it was checked. |
| `MLQT.Check.Failed` | Checking the class threw, so its findings are missing from the results — see [below](#mlqtcheckfailed). |

They behave differently from style rules on purpose, because a class MLQT could not read — or could
not check — is not a matter of taste, and every other rule silently under-reports on it:

- **Always reported.** They ignore the settings file — there is nothing to enable, and they are
  produced even when no style rules are configured at all.
- **Always errors.** They fail the default `--fail-on error` gate.
- **Cannot be suppressed** with a `__MLQT` annotation, and `baseline create` will not record them, so
  a baseline can never accept one. `mlqt_edit_class`'s suppress_rule in the MCP server refuses them for the same reason.

That last point is the one worth stating plainly: **a diagnostic cannot be waived**. Every other
finding can be accepted into the baseline and stop failing the build, because it is a judgement about
code someone chose to live with. A diagnostic is not a judgement — it says *the numbers you are about
to read are incomplete* — and accepting it would hide exactly that. If one is blocking a pipeline,
`--fail-on off` will get past it, but the totals in that run are still short by however many findings
the unread class would have produced.

The same diagnostics appear in the desktop app's Findings panel and from the MCP server's `mlqt_check`, with identical wording and line numbers.

### `MLQT.Check.Failed`

One more finding is not a style rule and not a judgement on your code: `MLQT.Check.Failed` says
checking a class threw, so **that class's findings are missing from the results**. It names the class
and the error. It means a defect in MLQT or a setting that cannot be evaluated (a naming pattern that
never terminates, say) — not a problem with the Modelica.

It exists because the alternative is worse: a class that cannot be checked used to be dropped in
silence, so a run's totals could move between two runs over the same code with nothing to explain the
difference, and a clean class looked exactly like one that was never checked. Seeing this finding
means the reported totals are incomplete; please report it.

It is a diagnostic, so it follows the rules above rather than the style rules': always reported,
always an error, never suppressed and never written to a baseline. It used to be baselineable, which
meant the one finding that says *this result is incomplete* was also the one a baseline could silence
for good.

## Settings

The rules that run are controlled by a `StyleCheckingSettings` JSON file — the same format the
desktop app writes to `<repo>/.mlqt/settings.json`. Every rule is off until a config switches it
on, so if no config is found only the [diagnostics](#diagnostics) are reported, and `mlqt` says so
with `note: no style rules are enabled; no findings will be produced. See settings-reference.md to
choose the rules you want.` See [settings-reference.md](settings-reference.md).

**Where they are found.** Without `--config`, `mlqt` looks for `.mlqt/settings.json` in the library
directory and then in each directory above it, stopping at a working-copy root (one holding `.git` or
`.svn`) so a checkout never picks up settings from outside it. This matches the desktop app: settings
belong to a repository, and a repository usually holds several libraries under one `.mlqt`. So
`mlqt check MyRepo/MyLibrary` uses `MyRepo/.mlqt/settings.json` — the same rules, and the same
accepted spellings, your team sees in the app.

**Per-rule severity.** Most rules default to `Warning`; the ones that do not are listed under
[Exit codes](#exit-codes). To make a rule fail the gate at
`--fail-on error`, set it to `Error` in a `RuleSeverities` map (keyed by rule id):

```json
{
  "ClassHasDescription": true,
  "ParameterHasDescription": true,
  "RuleSeverities": { "MLQT.Doc.ClassDescription": "Error" }
}
```

Values are `Off`, `Info`, `Warning`, or `Error`. The map wins over the on/off booleans.

A settings key the run cannot apply — a misspelt rule id in `RuleSeverities`, say — loads without
error, so `mlqt` prints a `warning:` naming it rather than let a rule silently never run. When
`ExcludedLibraries` is set, the run says which libraries it is excluding and how many classes that
skipped (`note: 12 class(es) skipped as excluded libraries`).

### Accepted spellings

When spell checking is enabled, the words your library uses that no dictionary knows are read from
`dictionary.txt` in the `.mlqt` directory the **settings** came from, if there is one there —
otherwise from the nearest `.mlqt/dictionary.txt` at or above the library, found by the same upward
walk as the settings and stopping at the same working-copy root. It is the same file the desktop app
writes when someone chooses **Add to Dictionary**. One word per line; blank lines and `#` comments are
ignored. Commit it, and CI accepts exactly the words your team accepted.

Settings and words usually sit in the same `.mlqt`, and then there is nothing to choose between: a
repository whose settings cover several libraries keeps one word list for all of them. But they are
separate files, and the words are found whether or not the settings were — a shared rules file passed
with `--config`, or no settings file at all, still checks your library against your repository's own
vocabulary.

**Every run says which list it used**, so a job that reports words you know are accepted tells you why
in its own output rather than leaving you to guess:

```
note: 214 accepted spellings from /build/MyRepo/.mlqt/dictionary.txt
```

or, when there is none:

```
note: no accepted spellings; there is no /build/MyRepo/MyLibrary/.mlqt/dictionary.txt
```

If that path is not the one you expected — a checkout that dropped the file, or a `.mlqt` above the
working-copy root the walk stops at — that line is the whole diagnosis.

The language dictionaries themselves are not in the repository. If the settings ask for a language the
build agent has no dictionary installed for, the words are checked against the remaining languages and
`mlqt` writes a warning to stderr, because the run will then disagree with a machine that has it:

```
warning: no spell-check dictionary matches de_DE; those words are checked against the remaining
languages, so the spelling findings will not match a machine that has them; the dictionaries here
are en_GB, en_US
```

en_US and en_GB ship with the tool. A language is matched however it is written: `en-GB`, `en_gb`
and `en_UK` are all en_GB. A name that matches no dictionary gets the same warning, which lists the
dictionaries there are. Other languages need their Hunspell `.aff`/`.dic` pair installed
on the agent, under `%LocalAppData%/MLQT/Dictionaries/` (`~/.local/share/MLQT/Dictionaries/` on
Linux).

## Baseline / ratchet

A large existing library usually has many findings that no one will fix all at once. A **baseline**
records the current findings as *accepted debt* so CI fails only on **new** findings.

```bash
mlqt baseline create <library-path>     # snapshot current findings -> <library-path>/.mlqt/baseline.json
mlqt baseline prune  <library-path>     # drop entries whose findings are now fixed
mlqt baseline update <library-path>     # regenerate: drop fixed entries AND accept new ones as debt
```

All three take the same options. They are a subset of `check`'s, and mean the same things there:
writing a baseline runs the same check, so it has to load the library the same way, or it would
record findings that a check with the right dependencies never raises.

| Option | Description | Default |
|--------|-------------|---------|
| `--baseline <path>` | Where to write (or re-read) the baseline. A relative path is resolved against `<library-path>` | `<library-path>/.mlqt/baseline.json` |
| `--config <path>` | Settings file to use | the nearest `.mlqt/settings.json` at or above `<library-path>`, stopping at the working-copy root; built-in defaults if there is none |
| `--dependency <path>` | Load another library so references resolve; never recorded as debt. Repeatable — see [Resolving references into other libraries](#resolving-references-into-other-libraries) | none |
| `--allow-version-mismatch` | Continue despite a dependency version mismatch | off |
| `--force` | Required by `update` to widen a baseline, and by `create` to overwrite one — see [`prune` vs `update`](#prune-vs-update) | off |

### Entries vs findings

**A baseline holds entries, and a check reports findings. The two counts are not the same number**,
which is why every command prints both:

```
$ mlqt check ./MyLibrary
104447 finding(s): 2840 error(s), 101607 warning(s), 0 info across 38112 model(s).

$ mlqt baseline create ./MyLibrary
Wrote 101032 entries to .mlqt/baseline.json, covering 104447 finding(s).
note: 3415 finding(s) share an entry with another. An entry is one rule + class + element + detail
      with no line number, so repeats of the same finding within a class collapse into one — a
      later check still reports and accepts every finding individually, so its accepted count is the
      larger number.

$ mlqt check ./MyLibrary --baseline .mlqt/baseline.json
note: baseline holds 101032 entries; one entry can cover several findings, so the accepted count
      below can be larger
No new findings (104447 finding(s) accepted as baseline debt) in 38112 model(s).
0 new, 0 touched-debt, 104447 accepted as baseline debt across 38112 model(s).
```

An entry is a **fingerprint**: rule id + class + element + detail, deliberately *without* a line
number, so it survives reformatting and edits elsewhere in the file. A rule that fires more than once
on the same element of the same class — two misplaced imports, the same misspelled word twice in one
description, the same broken `modelica://` link twice in a Documentation block — therefore produces
several findings but a single entry. Membership is by fingerprint, so all of them are accepted.

One consequence worth knowing: an entry only becomes prunable when the **last** finding sharing it is
fixed. Fix one of two identical-fingerprint findings and `prune` will correctly leave the entry alone.

**Severity plays no part in this.** Errors, warnings and infos are all recorded. The only findings a
baseline never holds are [diagnostics](#diagnostics); `create` says so on stderr
when it skipped any.

### `prune` vs `update`

Both drop entries you have fixed. The difference is whether the command can **add**:

| | Drops fixed entries | Accepts new findings as debt |
|---|---|---|
| `prune` | yes | **no** — it can only ever shrink the baseline |
| `update` | yes | **yes**, and only with `--force` |

**`prune` is the safe maintenance command.** Run it whenever you like, or on a schedule: it banks the
debt you have paid off and cannot silently accept debt someone just added. When findings exist that it
left alone, it says so:

```
Pruned 1 entry now fixed from .mlqt/baseline.json; 1 entry remaining
1 entry is not in the baseline and will still fail the gate. Prune never accepts new debt;
`baseline update --force` would.
```

**`update` is a deliberate re-baseline** — for when you have enabled new rules and want their existing
findings accepted in one go. Because accepting a finding nobody reviewed is the one way to defeat
the ratchet by accident, it refuses unless you say so:

```
$ mlqt baseline update ./MyLibrary
error: this would absorb 1 entry not in the baseline, accepting it as debt.
       Re-run with --force if that is intended (e.g. you just enabled new rules).
       To only drop findings you have fixed, without accepting anything new, use `baseline prune`.

$ mlqt baseline update ./MyLibrary --force
Updated .mlqt/baseline.json: 2 entries covering 2 finding(s) — absorbed 1 entry as accepted debt,
dropped 1 entry now fixed
```

`--force` is only needed when there is something to absorb; an `update` that would merely drop fixed
entries behaves like `prune` and runs without it. **Never run `update --force` from CI** — that turns
the gate off one commit at a time.

`create` refuses to overwrite an existing baseline unless `--force` is given. `prune` needs one to
exist (`error: baseline not found`); `update` with none treats every current entry as new, so it too
needs `--force` — `create` is the plainer way to say that. Every refusal exits `2`, as does an
unknown subcommand. Inside a working copy each command notes the revision it stamps
(`note: stamping baseline with revision 8481e74df0bc on main`).

The file records **when it was generated** and the **revision and branch** it describes, so a reviewer
can tell how old the accepted debt is and diff from there:

```json
{
  "version": 3,
  "createdUtc": "2026-08-21T12:33:47Z",
  "revision": "8481e74df0bce85be36974da7daaa57c8e44d90f",
  "branch": "main",
  "rules": { "MLQT.Doc.ClassDescription": "Warning" },
  "excludedLibraries": ["*_Tests"],
  "dependencies": ["Modelica", "ModelicaServices"],
  "findings": [ ... ]
}
```

### Rule drift

`rules` records which rules were in force. A later `check` compares them and warns when the
configuration has moved on, because both ways it can differ are otherwise silent:

- a rule **enabled since** the baseline reports its pre-existing findings as **new**, so a change
  looks like it caused a regression it had nothing to do with;
- a rule **disabled since** leaves entries that can never match again.

```
$ mlqt check ./MyLibrary --baseline .mlqt/baseline.json
warning: the baseline was generated with a different configuration
         enabled since: MLQT.Doc.ClassDescription
         severity changed: MLQT.Doc.ParameterDescription (Warning -> Error)
         Pre-existing findings of a newly enabled rule are reported as new.
         `mlqt baseline update --force` would accept them.
```

It is a warning, not a failure — the gate still means what it says. Changes to `ExcludedLibraries` and
to the loaded `dependencies` are reported too, since both make findings appear or disappear in exactly
the same way.
`prune` and `update` both refresh the record, so either resolves the warning.

A baseline written before version 3 has no `rules` to compare; the check says so once rather than
guessing.

`update` and `prune` refresh the stamp, because both rewrite the content. Outside a working copy the
revision fields are simply absent. A version-1 baseline (no metadata) still loads unchanged.
**Commit `.mlqt/baseline.json` to the repository** — it is a reviewable debt ledger, and its size
shrinking over time is your burndown.

Then gate on new findings only:

```bash
# Fail on NEW warnings; tolerate everything in the baseline
mlqt check <library-path> --baseline .mlqt/baseline.json --fail-on warning
```

Findings are classified as **new** (not in the baseline → gated), **accepted debt** (in the baseline,
unchanged model → never fails), or **touched debt** (in the baseline, but in a model this change
modified). The baseline uses a reformat-stable fingerprint, so reformatting a model does not turn its
accepted debt into new findings.

Diagnostics are never captured in a baseline and are always classified **new** — see
[Diagnostics](#diagnostics).

### Changed-model escalation (the "boy-scout rule")

#### What a `<ref>` may be

It is resolved by the version control system holding the library, so what it accepts differs:

| VCS | Accepted | Examples |
|-----|----------|----------|
| **Git** | A branch, tag or commit — anything `git` itself resolves | `main`, `origin/main`, `HEAD~1`, `v2.1.0`, a commit SHA |
| **SVN** | A **revision**, not a branch name | `4567`, or the keywords `BASE`, `HEAD`, `PREV`, `COMMITTED` |

Run it from inside the working copy, whichever it is.

**SVN branch names are rejected**, with `could not resolve revision`. An SVN branch is a directory
rather than a revision, so there is nothing for a revision diff to compare against; comparing two SVN
branches is not supported. For a pre-commit gate use `--changed-from BASE`, which is your
*uncommitted* local changes; to compare against the revision a release was branched at, pass that
revision number.

**An unresolvable ref is an error, not an empty diff.** A checkout with `master` and no local `main`
fails rather than quietly deciding nothing changed — which would let a gate pass because it compared
against nothing. The exit code is **2**, a setup error.

MLQT prints what the diff found, so you can check it detected what you expected:

```
note: 3 changed .mo file(s), 5 model(s) changed since main
```

If that says `0 model(s) changed`, the ref probably already contains your change. Diff against one
that is *behind* it — `HEAD~1`, `origin/main`.

With `--changed-from <ref>`, existing debt in a model the change touched becomes **touched debt**.
Works with Git and SVN.

> **What "changed since" means.** On Git the comparison is against the **merge base** of the named
> ref and `HEAD` — what you changed, not what the branch you named has done since you left it. Name
> `main` on a branch that has been open a week and comparing against the ref itself would report
> every model anybody merged to `main` in that week, escalating their debt to you. This needs real
> history, so a shallow CI checkout will not do (`actions/checkout` needs `fetch-depth: 0`), and a
> diff that cannot be taken stops the run with exit `2` rather than reporting that nothing changed.
> SVN has no merge base to ask for, so there the comparison is against the revision itself and a
> long-lived branch will see trunk's later changes in it.

### What a `--changed-from` run checks

**The whole library is always loaded, and only the changed models are checked.** Loading is not
optional — a class cannot be checked without its base classes, and a type written as `SI.Length`
cannot be resolved without the library that defines it — but nothing is gained by applying the rules
to a model the change did not touch. On a large library this is most of the run.

**Except when the run also asks for whole-library numbers.** `--metrics`, `--min-coverage` and
`--coverage-ratchet` measure the library, not the change: coverage over the dozen models a commit
touched is not that library's coverage, and a ratchet that recorded it would move the baseline to a
number nothing can be compared against. So a run that asks for any of those **checks everything**,
exactly as it did before, and says so:

```
note: --metrics measures the whole library, so every model is checked
```

There is nothing to configure. Ask only for findings and the run is fast; ask for coverage and it is
thorough. If you want both, run them as two commands — the coverage one on a schedule rather than on
every push, since its answer changes slowly.

**What the report counts.** In a `--changed-from` run without coverage, every number in the summary
is over the models that were checked. A baseline entry for a model the change did not touch is
neither reported as fixed nor counted as accepted debt — it was not looked at, and saying anything
about it would be a guess.

The three policies are:

| Policy | Listed in the report? | Fails the gate? |
|--------|----------------------|-----------------|
| `warn` (default) | yes, tagged `[touched]` | no |
| `fail` | yes, tagged `[touched]` | yes |
| `ignore` | no — counted as accepted debt | no |

```bash
# Fail on new findings, and on pre-existing findings in models changed since main
mlqt check ./MyLibrary --baseline .mlqt/baseline.json --changed-from main \
      --touched-debt fail --fail-on warning
```

**Single-file libraries.** When a library is stored as one big `package.mo`, any edit marks *every*
model in it as changed, so all its baselined debt becomes touched debt and swamps the report. Use
`--touched-debt ignore` to silence it — new findings are still reported and still gate, and the
"Fixed in changed models" section still credits the debt you did clear:

```bash
mlqt check ./ExternData --baseline .mlqt/baseline.json --changed-from main \
      --touched-debt ignore --fail-on warning
```

## Recording the coverage trend

`--metrics` appends a point to the repository's `.mlqt/metrics-history.json` — the nearest directory at
or above `<library-path>` that holds a `.mlqt` directory, else the working-copy root — the same file the desktop
app's **Metrics** tab plots ([metrics-dashboard.md](metrics-dashboard.md)). Running it per commit in
CI builds the burndown automatically,
instead of it depending on someone remembering to press **Save snapshot**.

A point records the coverage percentages and their raw compliant/eligible counts, the class count, the
active style-finding count, and the **revision and branch** it was measured at. Recording happens
whatever the gate decides — a failing build is exactly the one whose numbers you want on the trend.

**Which dimensions appear** follows the rules the run has enabled. A rule set to `Off` is a decision
that its gap is not worth tracking, so it gets no dimension; enabling one later adds its dimension
from that point on, and earlier points simply have no value for it. The layout dimensions the
formatter maintains (imports first, extends at top, one of each section, initial sections first and
last) are also left out when `applyFormattingRules` is on together with `oneOfEachSection`, because
the formatter rewrites them on save — the number would
measure the moment before the save rather than the library. Coverage itself is measured from the
source, never from findings, so a waived or baselined finding still counts as a gap.

**Scopes.** One point is recorded for the whole checked set, plus one for each top-level library
package, each counting only its own classes:

```
note: recorded metrics for all libraries, Modelica, ModelicaServices, ModelicaTest in …
```

This is what the dashboard's scope filter reads — it matches a point's scope against the selected
package id exactly, so without the per-library points a library shows its current coverage but an
empty trend. Only packages get their own scope: a flat folder of loose `.mo` files records the
whole-set point alone, since the dashboard's picker only offers packages anyway. Each scope skips
independently when its numbers have not moved.

```bash
mlqt check ./MyLibrary --baseline .mlqt/baseline.json --metrics
```

### It will not loop

The obvious worry: CI writes the history file, commits it to share it, that commit triggers CI, which
writes the file again — forever.

`--metrics` **skips a point that says nothing new**, which breaks the cycle without depending on your
CI system's path filters or `[skip ci]` conventions being right:

- if the history already has a point for this **revision**, nothing is written (a rebuild or retry of
  the same commit does not stack duplicate points);
- if the numbers are **identical to the previous point**, nothing is written.

So the CI-commit build measures the same library, finds the same numbers, writes nothing, and commits
nothing. The cycle ends after one extra run, and says so
(`note: 2 metrics scope(s) unchanged since the last point — not re-recorded`). `--metrics-force`
overrides this; do not use it in a job that commits the file. A history file that cannot be written
is a `warning:`, never a failure — the check's own exit code stands.

### Choosing how to share the history

| Approach | How | Trade-off |
|---|---|---|
| **Commit it** (default) | `--metrics`, then commit `.mlqt/metrics-history.json` if it changed | Everyone sees the trend in the desktop app. Needs the commit step; relies on the skip rule above (plus, ideally, a path filter) to stay quiet. |
| **Keep it as an artifact** | `--metrics-out $CI_ARTIFACTS/metrics-history.json` | No commits at all, so no loop is even possible. The trend lives in CI, not in the desktop app, and you must carry the previous file into the next run for it to accumulate. |
| **Commit from one branch only** | `--metrics` in the default-branch job only | Trend follows the mainline rather than every PR. Simplest thing that stays useful. |

If you commit from CI, belt and braces is worth it: exclude `.mlqt/metrics-history.json` from your
build trigger's path filter, and/or put `[skip ci]` in the commit message. The skip rule means you are
safe without them, but with them the extra build never happens at all.

## Output formats

- **console** — human-readable, grouped by model (each model header shows its file), with a
  per-severity summary.
- **json** — an object with `tool`, `library`, `modelsChecked`, `findingCount`, `hasBaseline`, a
  `summary` (`new`, `acceptedDebt`, `touchedDebt` and `fixed` counts), a `fixed` array (the baseline
  entries a `--changed-from` run found fixed), a `coverageGate` array when a coverage gate was asked
  for, and a `findings` array. Each finding carries `RuleId`, `Severity`, `Status`
  (`New`/`AcceptedDebt`/`TouchedDebt`), `Model`, `Element`, `Message`, `Fingerprint`, `File` (relative
  to the library, forward slashes, however the library path was given on the command line), `Line`
  (the line in that file) and `ModelLine` (the same finding's line within the class's own source, for
  a tool that navigates by class).
- **junit** — JUnit XML where each actionable finding is a failing test case. Renders in the native
  test-report UI of most CI systems (TeamCity, Jenkins, GitLab, Azure DevOps) with no extra integration.
- **sarif** — SARIF 2.1.0 for GitHub code scanning / Azure DevOps. `level` reflects the rule's
  configured severity, `baselineState` marks new vs unchanged, and `partialFingerprints` lets viewers
  match results across runs. File paths are relative to the library; when the library is a
  subdirectory of the repository, pass `--sarif-base <repo-root>` so they are relative to the root the
  reader resolves against — otherwise GitHub attaches the annotations to nothing. A relative
  `--sarif-base` is resolved against the library (`--sarif-base ..` for a library one level down), and
  a base that does not contain the library is refused rather than written as `../…`, which GitHub
  rejects.
  The document is validated against the SARIF 2.1.0 schema on every push — see
  `build/validate-sarif.ps1`, which also runs locally.
- **teamcity** — TeamCity service messages: `buildStatisticValue` lines (so TeamCity graphs the
  baseline-debt trend over builds), a message per actionable finding, and a `buildProblem` when the
  gate fails.
- **markdown** — a PR-comment-ready summary table (counts, gate result, actionable findings).
- **review** — the body of a GitHub pull-request review: a summary plus one inline comment per
  changed line that has a finding on it. Needs `--changed-from` and Git — see
  [Commenting on a pull request](#commenting-on-a-pull-request).

### SARIF and GitHub

GitHub code scanning reads a documented subset of SARIF, and two things about that subset change what
MLQT writes.

**Accepted debt is left out by default.** GitHub supports neither `baselineState` nor `suppressions`,
so a finding written to SARIF becomes an open alert whatever it is tagged with. Uploading accepted
debt therefore fills the Security tab with alerts for debt the team has already agreed to, and buries
the findings the run is about. When a baseline is in use, SARIF carries the new and touched-debt
findings only, and the run says how many it left out:

```
note: 5 accepted-debt finding(s) left out of the SARIF — GitHub has no way to show them as
      accepted, so they would arrive as open alerts. --sarif-include-accepted keeps them
```

Pass `--sarif-include-accepted` for a consumer that does honour `baselineState` — the findings are
still tagged with it either way. Every other format (console, JSON, JUnit, markdown, TeamCity)
reports accepted debt as it always did; this is a display decision about one consumer, not about the
findings.

**Result limits.** GitHub rejects an upload of more than 25,000 results and displays only the first
5,000 of a run. MLQT says so when a report crosses either threshold, because the symptom otherwise is
an empty Security tab with nothing to explain it. A baseline is usually the answer: it is the
difference between uploading a library's whole history and uploading what a change did.

**Rule metadata.** Each rule carries `shortDescription`, `fullDescription` and `help.text` /
`help.markdown` — the last is what renders in the alert body, so an alert says what the rule wants
and where to configure it rather than only naming an id. The `helpUri` points at the settings
reference — or, for a [diagnostic](#diagnostics), at this page's Diagnostics section, since a
diagnostic has no setting — and the rule's category is emitted as a tag so alerts can be filtered by
it.

### Gating on coverage

`--fail-on` answers "did this change introduce findings". The coverage numbers answer a different
question — "is this library documented well enough" — and `--min-coverage` gates on it:

```bash
mlqt check ./MyLibrary --min-coverage 80                        # every tracked dimension
mlqt check ./MyLibrary --min-coverage 80 --min-coverage class-description=95
```

A named dimension overrides the blanket figure, which is the shape a real policy takes ("80%
everywhere, 95% on descriptions"). Dimensions are named as the dashboard shows them, however you
prefer to spell it: `class-description`, `ClassDescription` and `"Class description"` all resolve to
the same one. The names are `class-description`, `documentation-info`, `documentation-revisions`,
`icon`, `parameter-description`, `constant-description`, `unit`, and the layout dimensions
(`imports-first`, `extends-at-top`, `one-of-each-section`, `initial-sections-first`,
`initial-sections-last`, `equation-algorithm-not-mixed`, `connections-not-mixed`).

**The ratchet, applied to coverage.** For a legacy library, a threshold it does not meet yet is not
much use. `--coverage-ratchet` requires only that nothing goes backwards:

```bash
mlqt check ./MyLibrary --coverage-ratchet --metrics
```

It compares each dimension against the last snapshot recorded for the whole checked set in
`.mlqt/metrics-history.json` (or `--metrics-out`), so pair it with `--metrics` — each run records
the point the next one is measured against. With no history yet it says so and passes: the first run
has nothing to go backwards from.

Notes:

- A coverage gate is **independent of `--fail-on`**. Switching findings off with `--fail-on off`
  says findings do not fail this build; it does not withdraw a coverage requirement you also asked
  for. Either gate failing exits `1`.
- A dimension a repository does not track — its rule is switched off — is **warned about**, not
  silently skipped: a requirement that checks nothing is the failure a quality gate can least
  afford. An unknown dimension name is a usage error (exit `2`).
- The verdicts appear in the JSON report as a `coverageGate` array (`Dimension`, `Percent`,
  `Required`, `Requirement` — `threshold` or `previous` — and `Passed`), and on stderr as one line per
  failure, plus `note: coverage gate passed (N requirement(s) met)` when every one passed.

### Several reports from one run

A pipeline usually wants two reports: one a person reads in the build log, one a machine reads.
`--report <format>:<path>` writes an extra one to a file alongside the primary output, and can be
repeated:

```bash
# A readable log on stdout, a JUnit file for the test UI, and SARIF for code scanning — one check
mlqt check ./MyLibrary --fail-on warning \
      --report junit:mlqt-results.xml --report "sarif:mlqt.sarif"
```

Running the check twice to get two formats costs the load and the check twice over — minutes on a
large library — and the two runs can disagree if anything on disk changed between them, which is
precisely when the reports are being trusted. Both files come from the same findings here.

`--format`/`--out` still control the primary output, so existing invocations are unchanged. Paths are
taken as given (relative to the working directory, like `--out`); two reports may not name the same
file. A `console` report written to a file carries no colour codes. The exit code is the gate's, no
matter how many reports were written.

### CI examples

```bash
# Fail the build on warnings, and publish findings as a JUnit report
mlqt check ./MyLibrary --fail-on warning --format junit --out mlqt-results.xml
```

```bash
# Machine-readable output for custom processing
mlqt check ./MyLibrary --format json --out findings.json
```

## Commenting on a pull request

`--format review` writes the body of a GitHub pull-request review: a summary, plus one inline comment
on each changed line that has a finding on it. MLQT does not post it — it writes the exact JSON the
API wants, and `gh` sends it:

```bash
mlqt check ./MyLibrary --changed-from origin/main --baseline .mlqt/baseline.json \
      --fail-on warning --format review --out review.json

gh api --method POST /repos/OWNER/REPO/pulls/$PR/reviews --input review.json
```

That split is deliberate: MLQT holds no token, speaks no HTTP, and has nothing to keep working when
the API changes. It also means the same file can be posted by anything that can make a request.

**`--changed-from` is required**, and names the base branch of the pull request. A review comment has
to sit on a line the change touched; without a diff there is no such line. The same holds when the
review is an extra report (`--report review:review.json`): the run stops with exit `2` before loading
anything. It prints what the diff covers, so an empty review can be told from a clean one:

```
note: review diff covers 42 changed line(s) in 3 file(s) since the merge base with origin/main
```

### What goes inline and what does not

**GitHub accepts a review comment only on a line that appears in the pull request's diff.** A single
comment it will not take fails the *whole* review with a 422 — the other forty go with it. So:

- A finding on a line the change added or rewrote becomes an inline comment.
- Everything else — a finding elsewhere in a changed file, or in a file the change never touched —
  is listed in the summary body instead, under "not on a changed line". Nothing is dropped.
- **Accepted debt is never commented on**, inline or otherwise. It is agreed history, and a comment
  on it asks the wrong person to fix it. Touched debt *is* commented on, marked *(pre-existing)*.
- Several findings on one line become one comment, not several.
- At most 50 inline comments; the rest join the summary. A review of hundreds of comments is not read
  by anyone, and it is where GitHub starts refusing the request outright.

### The diff is measured from the merge base

The review diff is taken from the **merge base** of the named ref and `HEAD` — what a forge means by
"the diff" of a pull request — as `--changed-from`'s model-level escalation now is. Once the base
branch moves ahead, comparing against the ref itself also reports every line someone else changed on
it, and a comment on one of those is outside the pull request's diff: the 422 above.

This needs real history. A shallow CI checkout has neither the base ref nor a common ancestor, so
`actions/checkout` needs `fetch-depth: 0`. When the diff cannot be worked out the run stops with exit
`2` and says so, before the library is even loaded — it does not quietly post an empty review.

### It comments, it does not block

The review is always submitted as `COMMENT`, never `REQUEST_CHANGES`. The gate is the **exit code**,
which is what CI acts on. A tool that also blocks a human's merge button is one that gets its
permissions taken away.

### Git only

A pull request is a Git-forge feature. SVN has nothing to attach a line comment to, and the command
says so rather than writing an empty review.

## Running the check before each commit

The gate in CI is the one that counts, but it is the slowest place to find out. `mlqt hook` installs
the same check as a git `pre-commit` hook, so a finding is caught while the fix is still a keystroke
away rather than a second commit after a build has failed.

```bash
mlqt hook install ./MyLibrary            # from anywhere; the repository is found from the library
mlqt hook status ./MyLibrary
mlqt hook uninstall ./MyLibrary
```

The library path defaults to the current directory, so standing in your repository `mlqt hook install`
is usually the whole command. The repository is the one enclosing the library, so a library in a
subdirectory needs nothing extra, and where its hooks live is asked of git itself
(`git rev-parse --git-path hooks`) rather than assumed to be `.git/hooks` beside it.

**Worktrees share one hook.** Git reads a worktree's hooks from the main repository's `.git/hooks`,
not from the worktree's own git directory, so an install from any worktree goes there and applies to
all of them — `status` and `uninstall` look in the same place. The hook checks the library in
*whichever worktree is committing*: its path is written relative to the top of the working tree, not
as the absolute path you installed from. (Before this was fixed, an install from a worktree wrote a
hook git never ran; `status` reports such a leftover and `uninstall` removes it.)

**Without git on your `PATH`**, the hooks directory is worked out from the `.git` directory instead —
following a worktree's `.git` file to the repository it belongs to — and the command prints a `note:`
saying so, because only git can say whether `core.hooksPath` sends it elsewhere.

**The path must hold a library.** Because the repository is found from it, the path decides where the
hook lands as well as what it checks. `install` looks for a library there the way `mlqt check` does —
a `package.mo`, sub-package directories, or `.mo` files — and when it finds none it installs nothing,
exits `2`, and names the repository the hook would have gone into. A hook checking a directory with no
library in it would fail every commit that touches a `.mo` file, in whichever repository happened to
enclose that directory. On success it prints both the hook's path and the repository it belongs to.

| Option | Description | Default |
|--------|-------------|---------|
| `--fail-on off\|warning\|error` | What blocks the commit | `error` |
| `--baseline <path>` | Classify against a baseline, so accepted debt does not block every commit | none |
| `--changed-from <ref>` | Escalate debt in models changed since this ref | none |
| `--dependency <path>` | Load another library so references resolve. Repeatable | none |
| `--force` | Replace (or delete) a `pre-commit` hook mlqt did not write | off |

The options are baked into the generated script; re-run `mlqt hook install` to change them. Relative
paths resolve as they do for `check`: `--baseline` against the library path, `--dependency` against
the current directory you run `install` from. Either one inside the working tree is written relative to its top, so it follows the hook into
every worktree. The hook always adds `--no-color`.

`install`, `uninstall` and `status` exit `0` when they did what was asked (including "No pre-commit
hook to remove."), and `2` when they refused or could not run.

**What the hook does.** It exits immediately unless the staged change adds, copies or modifies a `.mo`
file, so commits it has nothing to say about cost nothing — including one that only deletes `.mo`
files, which skips the check. Otherwise it runs `mlqt check` over the library
with the options above and blocks the commit on a non-zero exit — including exit `2`, because a check
that could not run has not approved anything.

**What it checks is the working tree, not the staged snapshot.** The decision to *run* comes from
`git diff --cached`, but the check that follows reads the files as they are on disk. Two consequences
worth knowing before it surprises you:

- a partial commit (`git add -p`, or staging one of several edited files) is judged on the unstaged
  remainder as well, so it can be blocked by a finding you deliberately left out of the commit;
- conversely, a finding you have already fixed in the working tree but not staged will not block the
  commit that still contains it.

This is a deliberate trade rather than an oversight — checking the index means materialising it
somewhere first, which makes every commit slower for a case that is rare in Modelica work, where a
class is usually committed whole. If it gets in your way, `git commit --no-verify` is the escape
hatch below, and the CI gate still sees the real thing.

**Getting past it.** `git commit --no-verify` skips every hook, and that is the deliberate escape
hatch: a hook that cannot be bypassed gets deleted instead. For a finding that is correct behaviour
rather than a mistake, waive it in the source with `__MLQT(suppress="<rule>")` — see
[Suppressing intentional findings](ci-quality-gate.md#suppressing-intentional-findings) — so the
waiver is reviewed with the code and holds in CI too.

**Hooks are local.** `.git/hooks` is not committed, so each person installs their own; the hook is a
convenience for the author, never the enforcement. Keep the CI gate.

**A hook someone else wrote is left alone.** Install and uninstall both refuse when the existing
`pre-commit` does not carry mlqt's marker line, rather than overwriting a colleague's or a
framework's. Add the check to that script yourself, or pass `--force`.

**`core.hooksPath` is refused, not worked around.** If your repository sets it — husky, pre-commit
and lefthook all do — git reads hooks only from that directory, so one written under `.git/hooks`
would never run. `mlqt hook install` detects this and stops, naming the directory git uses (a
relative `core.hooksPath` is taken from the top of the working tree, as git takes it) and printing the
`mlqt check` line to add to whatever your hook manager runs. `status` reports on the hook git will
actually run, in that directory, and also names an mlqt hook installed under `.git/hooks` before the
redirect was set; `uninstall` removes that one and never touches the redirected directory. Both say
the redirect is there.

**Git only.** SVN has no client-side hooks: a pre-commit hook there runs on the server and would need
MLQT installed on it. Outside a git working copy the command says so rather than writing a file
nothing will read. For SVN, the desktop app's commit dialog is where the check runs.

## Comparing two copies of a library

```
mlqt compare <library-a> <library-b> [--format console|json] [--out <file>] [--no-added]
```

Lists the classes `<library-a>` has that `<library-b>` does not. It is for the question that follows a
bulk edit — a reformat, a restructure, a big merge — when the class count has dropped and you need to
know *which* classes went, out of several thousand.

Classes are matched on their **full Modelica name** (`Modelica.Blocks.Continuous.PID`) and on nothing
else. How they are laid out on disk is free to have changed completely: splitting a package file into
a directory with one file per class, or collapsing one back, produces no differences at all.

No settings are read and no style rules are run. Both libraries are simply loaded and their class
inventories compared, so the command is much faster than a check.

| Option | Description | Default |
|--------|-------------|---------|
| `--format console\|json` | Output format | `console` |
| `--out <file>` | Write the report to a file instead of stdout | stdout |
| `--no-added` | List only what is missing, not what B gained | both are listed |

### Exit codes

| Code | Meaning |
|------|---------|
| `0` | Every class in A is present in B |
| `1` | Classes are missing from B, or a file on either side could not be parsed |
| `2` | Usage or load error (bad path, no library found there) |

Classes that only B has never fail the command — gaining a class is not a loss.

### Reading the report

```
Comparing class inventories
  A  C:/Libraries/MyLibrary-before
     8534 classes in MyLibrary
  B  C:/Libraries/MyLibrary-after
     8501 classes in MyLibrary

warning: 1 file(s) in B could not be parsed, so the classes they hold are unknown and this comparison cannot be trusted:
           MyLibrary/Blocks/Continuous.mo

33 classes are missing from B:

  MyLibrary.Blocks.Continuous.PID    model     MyLibrary/Blocks/Continuous.mo:412
  MyLibrary.Blocks.LimPID            model     MyLibrary/Blocks.mo:88
      -> B has a new class of this name: LimPID

1 class is only in B:

  LimPID                             model     MyLibrary/Blocks/LimPID.mo:1
      -> A has a class of this name that B is missing: MyLibrary.Blocks.LimPID

8534 classes in A, 8501 in B - 33 missing, 1 added
```

Three things in that report are worth knowing about:

- **The file and line are A's**, not B's — they say where the class was, which is where you go to get
  it back.
- **`->` lines are leads, not conclusions.** A class listed as missing whose simple name turns up as a
  *new* class in B is usually the same class re-rooted: most often its `within` clause was lost, so
  `MyLibrary.Blocks.LimPID` came back as plain `LimPID`. That is one class showing up twice — once as
  missing, once as added — and it is why the added list is on by default.
- **Unparseable files are called out first, and they fail the command on their own.** A file the
  parser cannot read leaves a placeholder standing in for it, named for the class the file is
  expected to define — so one of its classes may match and the rest silently will not. What it
  really held is unknown, so the comparison below it cannot be trusted and `compare` exits 1 even
  when nothing is listed as missing. A bulk edit is the most likely thing to have left such a
  file. Fix those before reading anything else in the list.

```bash
# Did the reformat lose anything?
mlqt compare ./MyLibrary-before ./MyLibrary-after --out missing.txt
```

```bash
# Machine-readable, for a script that has to act on the list
mlqt compare ./MyLibrary-before ./MyLibrary-after --format json --out missing.json
```
