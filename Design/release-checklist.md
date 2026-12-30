# Release checklist

What CI cannot do for you, and why each item is here. Everything else is already a gate on every
push — this is only the work that needs a machine, a tool or a decision that no runner has.

**Run these in order - except §7, which goes with §2 and §3.
Each one says what it proves and what it costs.**

---

## 1. The full suite, not the seven CI runs

```powershell
./build/run-all-tests.ps1
```

CI runs seven suites whole and two in part. This runs all ten whole. What it adds is the whole reason
the script exists: the classes of `DymolaInterface.Tests` and `OpenModelicaInterface.Tests` marked
`[Trait("Requires", ...)]` need a live tool that no runner has, and
`MLQT.Journeys` needs `pwsh MLQT.Journeys/bin/Release/net10.0/playwright.ps1 install chromium` once.

**A failure is a failure**, including in the tool-dependent suites. There is no known exception:
B116, which this list once excused against `omc` 1.26, was a test that was wrong about omc and was
fixed on 2026-09-08. Anything red is a finding.

## 2. The fidelity corpus, by hand

```powershell
$env:MLQT_FIDELITY_CORPUS = "C:\Projects\Modelica\ModelicaStandardLibrary;C:\Projects\Modelica\Modelica-Buildings-Original"
dotnet test ModelicaParser.Tests --filter "FullyQualifiedName~RoundTripsOverAWholeLibrary"
```

The strongest assertion in the repository — strip the highlight tags and what comes back is the
source, character for character — over 8,367 files and 1.1M lines. **With the variable unset the
test returns immediately**, so an ordinary run says nothing about fidelity, which is the trap rather
than the convenience.

**Required whenever the release carries a change to `ModelicaTokenClassifier`.** Worth running
anyway: it is the only thing here that has ever seen a real library.

What it does *not* cover, so that nobody assumes it does: it calls the catching `Highlight(string)`
and strips, and `Plain` — the fallback — round-trips too. A fault that makes the emit loop throw
passes this test at any corpus size. That is what `TheEmitLoopIsFaithfulAndStillColours` is for, and
it runs on every push (B234).

## 3. The resolution corpus, by hand

```powershell
$msl = "C:\Projects\Modelica\ModelicaStandardLibrary"
$env:MLQT_RESOLUTION_CORPUS = "$msl\Modelica;$msl\ModelicaServices;$msl\Complex.mo;C:\Projects\Modelica\Modelica-Buildings\Buildings"
dotnet test ModelicaGraph.Tests --filter "FullyQualifiedName~ResolutionCorpusTests"
```

The two facts the unit-consistency design stands on, over MSL 4.1.0 and Buildings 13 loaded into one
graph: **every component type resolves** (124,977 of them on 2026-10-03), and **a package redeclared on
an instance gives every member the unit the constraining type does** (26,145 members under 6,239
redeclarations). About a minute. **With the variable unset both tests return immediately.**

Name each library's own directory, not a repository root: MSL's holds `ModelicaTestConversion4`,
written against 3.2.3, whose names rightly do not resolve against 4.1.0. Buildings 13 declares MSL
4.0.0 and the figures above are for it beside 4.1.0, the version on the development machine; the
tests load whatever they are given and do not check that a library's `uses` matches.

**Required whenever the release carries a change to `TypeResolver`, `ClassElementResolver` or
`UnitResolver`.** Taking away the lookup among inherited classes (`inherited: false` in
`ResolveWithInheritance`) fails both: 1,744 types stop resolving and 813 members disagree.

## 4. The nightly WebKit rehearsal, triggered deliberately

```bash
gh workflow run nightly-webkit.yml
```

WebKitGTK is what the Linux desktop host runs on, and this is the only job that exercises it. It is
scheduled rather than push-triggered, so **a change to the runner image or the host is unproven
here until the next night** — and the runners are pinned to `ubuntu-24.04` precisely because
Playwright ships no WebKit for 26.04 (B256). Trigger it and wait for it.

## 5. Tag, then watch the release workflow's Linux half

`release.yml` only fires on a tag, so its `.deb` job is the least-rehearsed thing in the repository
and does the most environment-dependent work: `apt-get install`, `xvfb`, and the 16 `/selftest`
probes against the package it has just extracted. **That job passing is what "the installer works"
means here** — `build/package-deb.sh` exists to prove it rather than to produce a file.

The Windows half is better covered, because `desktop-selftest` runs the same probes on every push.

## 5a. Look at the signature before publishing the draft

Signing runs for a tag and for nothing else, so no push and no dry run has ever exercised it, and
**a release that was not signed is a notice on the run rather than a failure**. In the Windows job,
*Check every signature* must have run (not been skipped) and listed the installer. Then download the
installer from the draft release and ask Windows on a machine that is not the runner:

```powershell
Get-AuthenticodeSignature .\MLQT-<version>-win-x64-setup.exe | Format-List Status, SignerCertificate, TimeStamperCertificate
```

`Status` is `Valid`, the signer's subject is the publisher name from the identity validation, and
there is a timestamper certificate. The last is the one that cannot be seen later: a signature with
no timestamp verifies today and stops in three days, when its certificate expires. Install it once
and check the same of `mlqt.exe` where it landed, which proves the tools were signed before they
were packed rather than only the wrapper around them.

## 6. Read the coverage ledger, do not just pass the gate

```powershell
./build/check-coverage.ps1
```

Passing is necessary and says little: it is a ratchet over accepted debt. Before a release, read
`build/coverage-baseline.json` for entries whose *reason* has gone stale — a number cited in the
prose that no longer matches the recorded one is a reason nobody has read since it was written.

**Do not re-record from a machine with an svn client.** `-UpdateBaseline` declines to raise a
`RevisionControl.Svn*` figure when one is present and names what it held back, because the Code
Coverage job has no svn and a figure from here is one CI cannot reach (B266, and again in B191).

## 7. The search corpus, by hand

```powershell
$env:DOTNET_gcServer = "1"
$lib = "C:\Program Files\Dymola 2026x\Modelica\Library"
$env:MLQT_TEXT_SEARCH_CORPUS = "$lib\Modelica 4.1.0;$lib\Complex.mo;$lib\ModelicaServices 4.1.0"
dotnet test MLQT.McpServer.Tests -c Release --filter "FullyQualifiedName~TextSearchCorpusTests" --output Detailed
```

`mlqt_find`'s text and interface searches skip work - classes the text cannot match, packages parsed
without their inline classes, interfaces counted once - and **this is what holds the skipping to
giving exactly the answers of doing all the work**: every text query's total, items and snippets
against parsing every class whole, and every class's parameter and connector counts against counting
it alone. It also times both, which is how a client's 60 s timeout was traced to the text search.
**With the variable unset both tests return immediately.** About two minutes.

**Required whenever the release carries a change to `TextSearchPrefilter`, `SearchTools`,
`TextQuery`, `InlineClassText`, or what a text search reads - `ClassInterfaceExtractor`'s
description, `DocumentationExtractor`, `TextExtractor.StripHtml`, `ModelicaStringEscapes`.** Figures and what to expect are in the `test-tooling` skill.

---

## What this list is not

It is not a substitute for the gates on every push — the seven suites, the coverage ratchet and the
SARIF validation run there and are not repeated here. Adding something to this list is a decision
that it *cannot* run there; if it can, it belongs in CI instead.
