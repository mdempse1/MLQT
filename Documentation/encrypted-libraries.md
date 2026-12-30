# Encrypted Libraries

Commercial Modelica libraries are usually distributed **encrypted**: the whole library is a single
`package.moe` file with no readable source. MLQT works by reading Modelica source, so a library that
depends on one of these is checked against an incomplete picture — and that produces findings that
are simply wrong:

- every `modelica://PowerCells.Cells.…` link is reported as a **broken model reference**;
- a class that inherits its icon from an encrypted base class is reported as **missing an Icon
  annotation**;
- checks that resolve types across the boundary have nothing to resolve against.

MLQT solves this using the documentation the vendor already ships. Nearly every encrypted library
includes a `help/` folder of generated HTML describing its classes, and that is enough to answer the
three questions the checks actually ask: **does this class exist**, **what does it extend**, and
**does it have an icon**.

> Nothing is decrypted. MLQT reads the vendor's own published documentation, exactly as a person
> browsing it would.

---

## What an encrypted library looks like

```
PowerCells 2.9.0/
  package.moe          the encrypted library — unreadable
  libraryinfo.mos      registration script (sometimes present)
  Resources/           NOT encrypted: images, data files, scripts
  help/
    PowerCells.html                              one HTML file per package
    PowerCells_BMS_Interfaces.html
    PowerCells.BMS.Interfaces.CurrentRestrictorI.png
```

MLQT treats any directory containing a `package.moe` as an encrypted library.

From Dymola 2027x some libraries ship the `help/` folder packed, as a `help.zip` file beside
`package.moe`. MLQT reads the pages straight out of it, with the same results, and unpacks nothing
into the library's folder. A library that has both is read from the folder.

## What MLQT recovers, and what it cannot

| Recovered | Not recovered |
|---|---|
| Every documented class and its full name | Equations, algorithms, any implementation |
| Description strings | The declared types of parameters and connectors |
| Base classes (`extends`) | Whether a class is `partial` |
| Whether a class has an icon | The class restriction keyword (`model`, `record`, …) — inferred, not stated |
| Parameter, connector, input and output **names** | Protected and hidden classes — the vendor omits them |
| The library version | |

This is deliberately a partial picture, and MLQT is careful about the difference between *"the
documentation says no"* and *"the documentation does not say"*. Where something is genuinely unknown
it is left unknown rather than guessed at in the direction that would invent a finding.

**Documented is not the same as complete.** A vendor decides how much of a library to document, and
that can change between releases of the same version. So a class that the documentation does not
mention may still exist. MLQT therefore treats a *hit* as reliable but never hardens a *miss* into
certainty.

---

## Using it

### In the application

Add the folder your libraries are installed in under **Settings → Reference Libraries**, with
**Add folder**. For Dymola that is typically:

```
C:\Program Files\Dymola 2026x Refresh 1\Modelica\Library
```

MLQT scans the folder, finds every library beneath it — encrypted or not — and loads them read-only
at startup, before your own libraries are analysed. The table shows how many libraries each folder
contributes and how many of those are encrypted (the **Libraries found** column), so a mistyped or
moved path is obvious immediately rather than surfacing later as unresolved references. Adding or
removing a folder loads or unloads its libraries at once; run the checks again to update the findings.
Changing the recovery switch takes effect the next time the project is loaded.

Recovery is controlled by **Recover encrypted libraries from their documentation**, above the table.
It is on by default; turn it off and an encrypted library's namespace is left opaque, so references
into it are not resolved.

Reference libraries are **never checked, formatted, committed or written to**. They appear in the
library browser so you can read them, and nothing more.

**If you also have the library's source checked out**, MLQT uses the source and does not load the
encrypted copy at all — not even the classes the source lacks. The installed copy is often an older
release, and mixing the two would put classes your checkout has deleted back into your library. The
application log records each encrypted library left out this way and where its source is. If you
remove the repository holding that source, choose **Load project** on the active project in
**Settings → Manage Repositories** to bring the encrypted copy back.

The paths are stored in your application settings rather than in the repository's
`.mlqt/settings.json`, because an install location is a property of your machine — a colleague's
checkout or a CI runner will not have the same one.

### What you see in the tool

A recovered class opens in the code viewer showing the reconstruction, not the vendor's source —
there is no vendor source to show. The class says so itself:

```modelica
// Reconstructed by MLQT from this library's documentation — this is NOT the vendor's source.
// The library ships encrypted, so only what its documentation states is known here: the name,
// the description, the base classes and whether there is an icon. Read-only.
within PowerCells.BMS.Interfaces;
model CurrentRestrictor "Interface model for current restrictor"
  extends DymolaModels.Icons.Templates.Box_Bottom;
  annotation (Icon(graphics={Rectangle(extent={{-100,-100},{100,100}})}));
end CurrentRestrictor;
```

The parameters, equations and annotations that class really has are all still in the library — they
are simply not visible, and MLQT does not invent them. The comment is part of the text so it stays
with the code if you copy it somewhere else.

### On the command line

Pass the library with `--dependency`, exactly as you would an unencrypted one:

```bash
mlqt check ./MyLibrary --dependency "C:\Program Files\Dymola 2026x Refresh 1\Modelica\Library\PowerCells 2.9.0"
```

```
note: loaded PowerCells for reference resolution (not reported on)
No findings in 2 model(s).
```

You can point `--dependency` at a whole folder of libraries and MLQT will load each one it finds.
An encrypted library found *inside* the repository being checked is also loaded for reference, but
is never reported on — there is no source in it to have an opinion about.

### From the MCP server

`mlqt_load` accepts an encrypted library directory and loads it the same way, returning the usual
library summary.

An agent gets more back than the synthesized declaration shows. The vendor's help lists each class's
parameters, connectors and, for a function, its inputs and outputs, and `mlqt_get_class`'s interface and
elements views return them with the description and the unit the vendor published:

```json
{
  "id": "PowerCells.BMS.CurrentRestrictor",
  "recoveredFromDocumentation": true,
  "parameters": [
    { "name": "iMax", "type": null, "description": "Maximum current", "unit": "A" }
  ],
  "connectors": [
    { "name": "p", "type": null, "description": "Positive pin" }
  ]
}
```

Every `type` is `null` and always will be: the generator does not publish declared types, and a
guessed one would be indistinguishable from a real one everywhere downstream.
`recoveredFromDocumentation` is what says so — it appears in `mlqt_get_class`'s info, interface and
elements views, and a class carrying it is never writable.

---

## When a library ships no documentation

A few libraries ship neither a `help/` folder nor a `help.zip`. MLQT says so and carries on:

```
warning: encrypted library 'VendorMultiBody' ships no usable documentation, so its classes cannot be
         recovered; references into it stay unresolved
```

Its namespace stays opaque: references into it are still reported as unresolved, and icons inherited
from it are still invisible. This is the honest outcome — the alternative, treating the library as
empty, would turn every reference into it into a fabricated broken-reference finding.

---

## How accurate is it?

The Modelica Standard Library ships **both** readable source and Dymola-generated documentation, so
the reconstruction can be measured exactly rather than assumed. MLQT's test suite loads MSL 4.1.0
both ways and compares them (on a machine with Dymola installed — the comparison needs the vendor's
generated help, which no build server has):

| Measure | Result |
|---|---|
| Classes recovered from documentation | 6269 |
| Recovered classes that do not exist in source | **0** |
| Source classes the documentation omits | 218 (3.4% — the protected and hidden ones) |
| Descriptions compared / differing | 5129 / 2 |
| `extends` lists compared / differing | 4674 / 35 |
| Classes wrongly reported as having **no** icon | **0** |

The last row is the one that matters most: wrongly reporting "no icon" is what makes the icon rule
fire on a class that inherits a perfectly good one, which is the false positive this feature exists
to remove. It is zero, and the test asserts it stays zero.

The reverse direction — documentation showing an icon where the rule would say there is none — does
happen (464 classes). The two are answering slightly different questions: the rule asks whether
there is an `Icon` annotation, while the generator asks whether the class *renders* to anything, which
includes placed sub-components. That direction can only ever suppress a finding on a class whose
source MLQT cannot read, so it is the safe way round.

---

## Which tools are supported

**Dymola** — fully supported. Every commercial library that ships documentation ships it in
Dymola's format, whichever tool the library is ultimately used with. The format has been verified
stable across Dymola releases (2021 and later): the same section headings,
the same markup, byte-identical output between a release and its Refresh.

**OpenModelica** — not applicable. OpenModelica ships no per-class documentation for any library
and has no command to generate any, so there is nothing to read. Its encrypted format is different
too (a SEMLA `.mol` archive), and reading one requires a key the library vendor must grant to a
specific tool.

---

## Related

- [cli.md](cli.md) — `--dependency` and reference resolution in CI
- [settings-reference.md](settings-reference.md) — all settings
- [code-review.md](code-review.md) — where findings are shown
