# Releasing MLQT

Maintainer-facing. `.github/workflows/release.yml` does the work; this says what it produces, how to
set it off, and what has caught people out.

## What a release contains

Two assets, one per platform, both stamped with the release version:

| Asset | What it is | Built by |
|-------|------------|----------|
| `MLQT-<version>-win-x64-setup.exe` | Windows installer (Inno Setup 6). Carries the desktop app, the `mlqt` CLI and the MCP server, plus the SlikSVN command-line client under `svn/` | `build/publish-tools.sh` → `build/installer/mlqt.iss` |
| `mlqt_<version>_amd64.deb` | Debian/Ubuntu package. The same three tools, self-contained (its own .NET runtime), with `subversion` and `git` as recommends | `build/publish-tools.sh` → `build/package-deb.sh` |

**One installer per platform, carrying all three tools** (phase 7b-7). They are published into a
single tree and share every assembly below `MLQT.Shared`, so together they cost one copy rather than
three. Nothing goes to a package feed: there is no `.nupkg`, no `.zip` and no `.tar.gz` any more. A
user who wants only the CLI still installs the package and gets `mlqt` on their `PATH` — which is a
smaller ask than installing the .NET SDK, and the SDK is what a `dotnet tool` needs.

The version in the Debian filename is the semver with a pre-release marker rewritten: `1.2.3-rc1`
becomes `1.2.3~rc1`, which sorts before `1.2.3` exactly as the semver does. One job computes both
spellings and both build jobs take them from it.

**The Windows installer is signed, and so are the tools inside it**, with Azure Artifact Signing, when
the release is cut from a tag in a repository that has signing set up — see [Code signing](#code-signing).
A dry run, a local build and a fork's release produce the same installer unsigned. The `.deb` is not
signed.

## Versioning

Tags are bare `YYYY.N.P` — `2026.1.0`, `2026.3.0`, `2026.3.1`, `2026.4.0`. **No `v` prefix**, though
`v*` is still accepted.

**The tag is the version, everywhere.** It is passed as `--version` to `publish-tools.sh`, which
hands it to `dotnet publish` as `-p:Version=`, so it reaches `AssemblyInformationalVersion` in all
three tools; the installer takes it as `/DAppVersion`, and the `.deb` as `--version`.
`Directory.Build.props` supplies `0.0.0-dev` for a local build and nothing else sets a version, so
there is no number to bump by hand — and no way for a release to ship a GUI reporting something else,
which is what backlog B145 was.

## Cutting one

1. Check that `main` is green — Build and Test on the exact commit you are releasing.
2. Tag it and push the tag:

   ```bash
   git tag 2026.4.0
   ```

   ```bash
   git push origin 2026.4.0
   ```

3. **Approve the Windows job.** With signing set up it runs in the `release` environment and waits
   for a required reviewer before it starts; the Linux job does not wait.
4. The Windows job first runs the seven core test suites. Each platform's job then publishes the
   three tools and **runs all three from the tree it will package** — the CLI answers `--version`, the
   MCP server completes an `initialize` handshake, and the GUI runs its 16 `/selftest` probes (on
   Linux `package-deb.sh` does this from the packaged tree, under `xvfb-run`). It builds its
   installer, **installs it and runs the CLI and the GUI's probes again from where they landed**, then
   **installs the same artefact a second time, over itself**, because that is what every user after
   the first release does and it is where a `.deb` that will not merge a conffile, a maintainer script
   that assumed nothing was there, or a file in use shows up. Both jobs finally uninstall and check
   nothing was left behind. On Windows the tools are signed after they are published and the
   installer after it is built, and every signature is checked, before any of the installing.
5. The Windows job opens a **draft** release with generated notes; the Linux job adds the `.deb` to
   it. Review it and publish.

Step 4 is the point of the whole arrangement. Building an installer around a tree nobody has run is
how this phase produced a host that resolved no web assets (B133) and one that shipped no svn client
(B144) — both of which built, published and installed perfectly.

## Dry runs

The workflow also takes a manual `workflow_dispatch` with a version input, from the Actions tab or:

```bash
gh workflow run release.yml -f version=2026.4.0 --ref main
```

That builds, installs and exercises both installers and uploads them as *workflow artifacts*, kept
for five days, but does **not** create a release — the release steps run only for a tag. It is the way to prove a
release will build without committing to one. **A dry run is never signed**: it runs in the `dry-run`
environment, which Azure does not trust, so it proves everything about a release except its
signature.

## Code signing

The Windows job signs with [Azure Artifact Signing](https://learn.microsoft.com/azure/artifact-signing/)
(the service that was called Trusted Signing), through `azure/artifact-signing-action`. It signs twice:

| When | What | Why then |
|------|------|----------|
| After `publish-tools.sh`, before the installer is built | `MLQT.Photino.exe`, `mlqt.exe`, `MLQT.McpServer.exe` and MLQT's own assemblies (`MLQT.*.dll`, `mlqt.dll`, `ModelicaParser.dll`, `ModelicaGraph.dll`, `RevisionControl.dll`, `DymolaInterface.dll`, `OpenModelicaInterface.dll`) | So the files the installer packs are the signed ones. Third-party assemblies are left as their authors shipped them |
| After the installer is built, before it is installed | `MLQT-<version>-win-x64-setup.exe` | So the file that is installed, exercised and attached to the release is the signed one |

A step then asks Windows, not the action, whether each file verifies and carries a timestamp. The
timestamp is what matters most: an Artifact Signing certificate lives for three days, and only a
timestamped signature outlives it.

**Signing runs when both of these hold, and never otherwise:** the run is for a tag, and the
repository variable `SIGNING_ACCOUNT_NAME` is set. A fork has no variables, so its releases build
unsigned and say so in a notice on the run. The same is true of this repository if the variable is
ever removed — **an unsigned release is a notice, not a failure**, so look for the *Check every
signature* step in the run before publishing the draft.

### How the login details stay out of a public repository

There is no password, client secret or certificate file anywhere, in the repository or in GitHub. The
job signs in with **OpenID Connect**: GitHub issues the run a short-lived token that says which
repository and which environment it is running in, and Azure exchanges it for an Azure token only if
that description matches a *federated credential* created in advance. Four things each have to hold:

- **The federated credential names one subject**, `repo:<owner>/<repository>:environment:release`. A
  pull request, a branch build, a dry run and any fork present a different subject and are refused by
  Azure, whatever their workflow file says.
- **The `release` environment decides who gets that subject.** Its required reviewer approves each
  run, and its *Deployment branches and tags* rule admits tags only. Its secrets are not handed to a
  job until it is approved.
- **Pull requests from forks get no secrets at all** — GitHub withholds them, and their token is
  read-only — and `release.yml` has no `pull_request` trigger in the first place, so a proposed change
  to the workflow is never run with anything.
- **The identity can do one thing.** Its only role is *Artifact Signing Certificate Profile Signer*,
  scoped to the one certificate profile: it cannot read, create or change anything else in Azure.

The three Azure identifiers are not credentials — knowing them gets nobody a signature — but they are
kept as environment secrets anyway, so they are masked in logs and never appear in this repository.

The alternative, a client secret stored as a GitHub secret (`azure-client-secret`), works and was not
chosen: it is a long-lived password that signs from anywhere it is copied to, it expires and has to
be rotated, and a step that prints or uploads it leaks the ability to sign. With OIDC there is
nothing to steal.

### Setting it up, once

**In Azure** (the signing account, identity validation and certificate profile already exist):

1. Create an app registration in Microsoft Entra ID (*App registrations → New registration*), with no
   redirect URI and **no client secret**. Note its *Application (client) ID* and the *Directory
   (tenant) ID*.
2. On it, *Certificates & secrets → Federated credentials → Add credential*, scenario **Other
   issuer**, filled in by hand:

   | Field | Value |
   |-------|-------|
   | Issuer | `https://token.actions.githubusercontent.com` |
   | Subject identifier | `repo:<owner>/<repository>:environment:release` |
   | Audience | `api://AzureADTokenExchange` |

   `<owner>` is the account the repository lives under, a personal username included. Matching is
   case-sensitive. **Not the *GitHub Actions deploying Azure resources* scenario**: that form asks
   for numeric organisation and repository ids and builds GitHub's id-based subject
   (`repo:<owner>@<id>/<repository>@<id>:...`), which a repository created before 15 July 2026 does
   not send unless it has opted in. The name-based subject above is the one this repository sends
   and the one that signed. Should that ever change, the failed sign-in quotes the subject it was
   given: put that string here.
3. On the **certificate profile** (*Access control (IAM) → Add role assignment*), give the app
   registration's service principal the role **Artifact Signing Certificate Profile Signer**. Scope
   it to the profile rather than the account or the subscription. No other role is needed: *Artifact
   Signing Identity Verifier* is for managing identity validation in the portal, not for signing.

**In GitHub** (*Settings* of the repository):

4. *Environments → New environment*, named `release` exactly. Add yourself under **Required
   reviewers**; under **Deployment branches and tags** choose *Selected branches and tags* and add
   two **tag** rules, `[0-9]*` and `v*`, and no branch rule. Leave *Allow administrators to bypass*
   off if you want the approval to be real for you as well.
5. In that environment, add three **environment secrets**:

   | Secret | Value |
   |--------|-------|
   | `AZURE_CLIENT_ID` | The app registration's Application (client) ID |
   | `AZURE_TENANT_ID` | The Directory (tenant) ID |
   | `AZURE_SUBSCRIPTION_ID` | The subscription that holds the signing account |

6. Under *Secrets and variables → Actions → Variables*, add three **repository variables** (they are
   names, not secrets, and the first is what switches signing on):

   | Variable | Value |
   |----------|-------|
   | `SIGNING_ACCOUNT_NAME` | The Artifact Signing account's name |
   | `SIGNING_CERTIFICATE_PROFILE` | The certificate profile's name |
   | `SIGNING_ENDPOINT` | The endpoint of the account's region, for example `https://weu.codesigning.azure.net/` for West Europe or `https://eus.codesigning.azure.net/` for East US. It must be the region the account and the profile were created in; a mismatch is a `403 Forbidden` |

7. Do **not** create the `dry-run` environment by hand or give it anything. GitHub creates it on the
   first dry run; it exists so a run that must not sign has an environment that cannot.

### What is not covered

- **The uninstaller** Inno Setup generates is not signed. Signing it means giving Inno a sign command
  to run during the compile rather than signing the finished file. Uninstalling a per-machine install
  therefore still shows an unknown publisher on its UAC prompt.
- **SmartScreen can still warn at first.** A signature gives the download a publisher name and lets
  reputation build against that name instead of starting again with every file; it does not by itself
  promise a new publisher no warning.
- **Only a tag tests it.** A tagged run has signed and verified every file, so the arrangement is
  proven; but nothing signs before a tag does, so between releases the steps are held in shape by
  `ReleaseSigningTests` alone and a change to them is proven only by the next release. If one fails at
  *Sign in to Azure*, the federated credential's subject is the first thing to compare; at *Sign the
  tools*, the role assignment and the endpoint's region. Fix the configuration and re-run the job —
  none of it lives in the tagged workflow file, so the tag does not have to move.

## Before you tag

- The `SLIKSVN_ZIP_URL` repository variable (Settings → Secrets and variables → Actions → Variables)
  must point at a SlikSVN 1.14+ x64 `.zip`. `publish-tools.sh` fails on a missing or non-running svn
  client unless `--allow-missing-svn` is passed, and the Windows release job does not pass it (the
  Linux job does: the `.deb` recommends `subversion` rather than bundling a client).
- If what the release ships changes, [Documentation/installation.md](Documentation/installation.md),
  [cli.md](Documentation/cli.md) and [mcp-server.md](Documentation/mcp-server.md) change with it —
  they tell users how to install and find these tools, and a release that ships something the docs do
  not describe is a release nobody can use.
- **Ship the public API.** In each of the seven assemblies that track it, move the lines of
  `PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt` (a `*REMOVED*` line takes its entry out of
  Shipped instead), leaving Unshipped with only `#nullable enable`, and commit that before tagging.
  Otherwise the next release's diff of what consumers feel starts from the wrong surface
  (`CODING_GUIDELINES.md` §Public API of the Assemblies Others Build On).
- Work through [Design/release-checklist.md](Design/release-checklist.md): what CI cannot do for you.

## Running it locally

Both halves run on a developer machine, which is how to debug a packaging failure without pushing a
tag:

```bash
build/publish-tools.sh --version 1.2.3 --output publish/win-x64 --allow-missing-svn
```

```bash
build/publish-tools.sh --runtime linux-x64 --self-contained --allow-missing-svn --version 1.2.3 --output publish/linux-x64
build/package-deb.sh   --version 1.2.3 --stage publish/linux-x64 --output artifacts
```

Run the `.deb` build under `xvfb-run -a` on a machine with no display, or its strongest check — the
GUI's self-test probes, from the extracted package — is skipped.

## What bit people before

Releases 2026.1.0 through 2026.3.1 were cut by hand, and not by choice: the trigger matched `v*`
while every tag was bare, so pushing a tag started nothing at all, and the release-creation step was
gated on the same pattern. Each release was made by dispatching the workflow and attaching its
artifacts to a release created separately — which looked like the process, and was really a bug being
worked around. Fixed for 2026.4.0; both now accept a bare tag, and `v*` still works.

If you ever find yourself uploading installers by hand again, that is the symptom, not the process.

Every place that starts the GUI to run its 16 probes and waits for it to exit is **bounded by a
timeout**, and both release jobs carry `timeout-minutes: 60` on top. A self-test that never finishes
otherwise burns the runner's whole six-hour allowance and reports nothing about why.
`TestRunnerScriptTests` holds all four bounds and the job-level one, so losing one is a failing test
rather than a six-hour runner.

There was a second bug hiding behind the first, and it could only be reached once the first was
fixed. The very first tag that did fire built everything and then failed on the last step with
`403 Resource not accessible by integration`: creating a release is a write, this repository's
default workflow token is read-only, and no run had ever reached that step to find out. Both jobs now
declare `permissions: contents: write`. Nothing had been published when it failed, so the fix was to
move the tag — see below.

## When a release run fails

**The workflow that runs for a tag is the one committed at that tag**, not the one on `main`. So
fixing `release.yml` on `main` does nothing for an existing tag: re-running the failed run replays the
old file and fails the same way. The tag has to move to a commit that contains the fix.

Provided nothing was published — check with `gh release list` before assuming — that is:

```bash
git push origin :refs/tags/2026.4.0        # delete the remote tag
```

```bash
git tag -d 2026.4.0 && git tag 2026.4.0 && git push origin 2026.4.0
```

Re-pointing a tag is only safe while no release exists behind it and nobody has pulled it. Once a
release is published, the tag is part of the record: fix forward with a new patch version instead.

The two build jobs are independent, and the Linux one attaches its `.deb` to the draft the Windows one
creates, so a failure on one side leaves a partial release rather than none.
`softprops/action-gh-release` adds files to an existing draft rather than replacing it, so re-running
the failed job fills the gap.

## Deliberately not automated

- **Signing the `.deb`, and the Windows uninstaller.** The Windows installer and tools are signed
  (see [Code signing](#code-signing)); the Debian package is not, and there is no apt repository
  whose key would give a signature meaning.
- **arm64, and macOS.** Only `win-x64` and `linux-x64` are built. The desktop host is a plain
  `net10.0` application with no platform-specific project, so arm64 is a runner and a test pass
  rather than a port; macOS is phase 7b-9, deferred and unsized.
- **Publishing to a feed.** Nothing goes to nuget.org or to an apt repository, so `apt` will not offer
  upgrades — a user downloads the new `.deb` and installs it over the old one.
