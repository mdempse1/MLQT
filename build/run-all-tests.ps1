<#
.SYNOPSIS
    Runs every test suite in the solution - the nine test projects and the journeys, ten in all -
    including the parts of two that CI cannot run.

.DESCRIPTION
    There was no way to run all the tests locally. When this was written, `check-coverage.ps1` ran
    seven of the suites and CI the same seven plus the journeys, so `DymolaInterface.Tests` and
    `OpenModelicaInterface.Tests` were run only by whoever remembered they existed, which for a while
    was nobody: 207 Dymola tests had never run in any automated context. The coverage gate now runs
    all nine test projects, those two without their live-tool classes.

    CI runs only part of them: the classes that drive a live Dymola or OpenModelica install no runner
    has carry [Trait("Requires", ...)] and are filtered out there, and the rest - wire format, socket
    stubs, detection - runs on both platforms (B399). But a developer machine often *does* have the
    tools, and on a machine that does, this is the only place the rest of those suites runs.

    The suite list is read from MLQT.slnx rather than written out here. This repository has been
    caught repeatedly by one rule with two implementations - a test project added to the solution and
    not to a list is exactly that shape - so there is no list to forget to update.

.PARAMETER Configuration
    Build configuration. Release by default, to match CI and the coverage gate.

.PARAMETER CoreOnly
    Leave out what needs an external tool, leaving what CI runs: the journeys are skipped, and the
    Dymola and OpenModelica suites run without their classes marked [Trait("Requires", ...)] - the
    same filter CI uses (B399). Use this to ask "would CI be green?" without the noise of tools the
    runner would not have either.

.PARAMETER SkipBuild
    Run the suites as they were last built. Much faster when iterating on one of them.

.NOTES
    A failure is a failure, whichever suite it is in. An earlier version excused failures in the
    tool-dependent suites on the grounds that the machine might not have the tool - and then quietly
    excused a real one: OpenModelica *is* installed here, and a test in that suite was failing
    against it (B116, fixed on 2026-09-08 - the test was wrong about omc). Excusing by category hides the
    thing you wanted to find. A machine without the tools uses -CoreOnly, which is a decision rather
    than a shrug.

    A failing suite's whole output is kept, at AllTestResults/failures/<Suite>.log, and the run names
    the file. Only the "failed <name>" lines are printed, which is what reading "did this pass?"
    needs - but those lines were once all that survived, and B523's record of three intermittent
    failures says what that cost: "the failures' messages were not kept - the output had been
    filtered". An intermittent failure is diagnosed from the run that failed or not at all.

.PARAMETER Coverage
    Also collect coverage and print a per-assembly summary, over every assembly we own. This is the
    only way to see what the live-tool tests add to DymolaInterface and OpenModelicaInterface: CI runs
    only their classes needing no tool. With -CoreOnly those two are measured from that tool-free part
    alone, as CI measures them, and the summary marks them so (B437).

    It reports; it does not gate. The ratchet lives in check-coverage.ps1 and is deliberately fed by
    the suites CI can actually run, so that a number it enforces is one CI can defend.

.EXAMPLE
    ./build/run-all-tests.ps1
    Everything, including the simulation interfaces.

.EXAMPLE
    ./build/run-all-tests.ps1 -Coverage
    Everything, with a coverage summary over every assembly we own.

.EXAMPLE
    ./build/run-all-tests.ps1 -CoreOnly -SkipBuild
    The nine suites CI runs, with CI's filters, against the current build. Use -CoreOnly on a machine without Dymola
    or OpenModelica, rather than reading past their failures.
#>

[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [switch] $CoreOnly,
    [switch] $SkipBuild,
    [switch] $Coverage,
    [string] $ResultsDirectory = 'AllTestResults',
    [string] $ReportDirectory  = 'AllTestCoverage'
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repositoryRoot

# Suites needing something the machine may not have, and the filter that makes the rest of the suite
# runnable anyway. Anything not named here runs unfiltered.
#
# The SVN exclusion names the classes that cannot run without an svn client, and nothing else.
# It used to be the substring 'Svn', which excluded 281 of the suite's 672 tests - six classes that
# need no svn at all, including guards written for a defect a user had reported. Measured rather than
# assumed: with svn taken off PATH, exactly SvnIntegrationTests, SvnIntegrationAdvancedTests and
# SvnMergeCommitTests fail; every other test passes (B266). Classes added since take a name the
# filter already excludes - SvnIntegrationCreateBranchTests, SvnIntegrationRevertTests and
# SvnIntegrationCommitTests - and a class that needs no client (SvnBranchPathTests) takes one it does
# not.
#
# On a machine that HAS svn, all of them run, each against a repository it builds for itself with
# svnadmin (SvnTestRepository, B426) - so two runs at once, from two worktrees, no longer commit
# into one repository under each other. That is the point of this script - excusing a suite by
# category is how a real failure hides in it.
#
# MLQT.Services.Tests has one such class too, RepositoryServiceSvnIntegrationTests (B471), and takes
# the same filter under the same condition.
$svnAvailable = [bool](Get-Command svn -ErrorAction SilentlyContinue)
$svnFilter = if ($svnAvailable) { $null }
             else { 'FullyQualifiedName!~SvnIntegration&FullyQualifiedName!~SvnMergeCommit' }

$suiteNotes = @{
    'RevisionControl.Tests' = @{
        Filter       = $svnFilter
        Why          = 'the SVN integration tests need an svn client'
        NeedsTooling = $false
    }
    'MLQT.Services.Tests' = @{
        Filter       = $svnFilter
        Why          = 'the SVN integration tests need an svn client'
        NeedsTooling = $false
    }
    # CoreFilter is what -CoreOnly runs instead of skipping the suite: the classes that need the
    # tool carry [Trait("Requires", ...)], and CI runs the rest of the suite with the same filter
    # (B399). LiveToolTestFilterTests holds these strings to the workflow's and to the traits.
    'DymolaInterface.Tests' = @{
        Filter       = $null
        CoreFilter   = 'Requires!=Dymola'
        Why          = 'drives a live Dymola install'
        NeedsTooling = $true
    }
    'OpenModelicaInterface.Tests' = @{
        Filter       = $null
        CoreFilter   = 'Requires!=OpenModelica'
        Why          = 'drives a live OpenModelica (omc) install'
        NeedsTooling = $true
    }
    'MLQT.Journeys' = @{
        Filter       = $null
        Why          = 'drives a real browser; needs playwright.ps1 install chromium (see B135 on newer Ubuntu)'
        NeedsTooling = $true
    }
}

. (Join-Path $PSScriptRoot 'CoverageAssemblies.ps1')

function Fail([string] $message) {
    Write-Host "FAIL: $message" -ForegroundColor Red
    Pop-Location
    exit 1
}

# --- the suites, from the solution ------------------------------------------------------------

$solution = Join-Path $repositoryRoot 'MLQT.slnx'
if (-not (Test-Path $solution)) { Fail "MLQT.slnx not found at $solution" }

$projects = ([xml](Get-Content $solution)).Solution.Project.Path |
    Where-Object { $_ -match '\.Tests\.csproj$' -or $_ -match 'MLQT\.Journeys\.csproj$' } |
    Sort-Object

if ($projects.Count -lt 8) {
    Fail "only found $($projects.Count) test projects in MLQT.slnx; the solution format may have changed"
}

$suites = foreach ($path in $projects) {
    $name = [IO.Path]::GetFileNameWithoutExtension($path)
    $note = $suiteNotes[$name]

    [pscustomobject]@{
        Name         = $name
        Project      = $path
        Filter       = if ($note) { $note.Filter } else { $null }
        CoreFilter   = if ($note -and $note.ContainsKey('CoreFilter')) { $note.CoreFilter } else { $null }
        Why          = if ($note) { $note.Why } else { $null }
        NeedsTooling = if ($note) { [bool]$note.NeedsTooling } else { $false }
    }
}

if ($CoreOnly) {
    # A suite with a CoreFilter is not skipped: the part of it that needs no tool runs, as it does in
    # CI, and only the part that drives the tool is left out (B399).
    foreach ($s in $suites | Where-Object { $_.NeedsTooling -and $_.CoreFilter }) {
        Write-Host "Running $($s.Name) without the classes that need the tool - $($s.Why)" -ForegroundColor DarkGray
        $s.Filter = $s.CoreFilter
        $s.NeedsTooling = $false
    }
    $skipped = $suites | Where-Object NeedsTooling
    $suites = $suites | Where-Object { -not $_.NeedsTooling }
    foreach ($s in $skipped) { Write-Host "Skipping $($s.Name) - $($s.Why)" -ForegroundColor DarkGray }
}

# --- Playwright's platform gap (backlog B135) -------------------------------------------------
#
# `playwright install chromium` refuses outright on an Ubuntu it has no build for - "Playwright does
# not support chromium on ubuntu26.04-x64" - and the journey suite then fails in a way that reads as
# a broken suite rather than as a missing browser. The ubuntu24.04 builds run there perfectly: all 51
# journeys pass under Chromium with this override set, so the gap is Playwright's packaging and
# nothing about MLQT.
#
# Announced rather than done silently, because it *is* a lie about the host platform, and the next
# person to see an odd browser failure should know it is being told.
#
# WebKit is the half this does not rescue: its ubuntu24.04 build links libicu74 and libvpx9, and
# 26.04 ships neither, so it will not launch whatever the override says. That is why the WebKit
# rehearsal is a CI job on ubuntu-24.04 (nightly-webkit.yml, pinned by B256) rather than something run here.
#
# Bump $NewestPlaywrightUbuntu when Playwright adds a platform, and this stops applying by itself.

# A string, not a [version]: it is half of a platform *name* as well as a number to compare, and
# "[version]'24.04'" renders as "24.4" - which would have produced ubuntu24.4-x64, a platform
# Playwright has never heard of, and the whole workaround would have quietly done nothing. Found by
# running the function below against a fake os-release rather than by reading it.
$NewestPlaywrightUbuntu = '24.04'

<#
.SYNOPSIS
    The platform Playwright should be told it is on, or $null to tell it nothing.
.DESCRIPTION
    Takes the contents of /etc/os-release rather than reading it, so the decision can be exercised
    for a distribution this machine is not. Returns $null for anything that is not an Ubuntu newer
    than Playwright ships for - including an empty string, which is what a non-Linux machine gives.

    No $IsLinux check: that variable is PowerShell Core only and is $null under Windows PowerShell
    5.1, and this repository has already been bitten by reading one of those as a platform answer -
    a $null reads as $false, so every platform silently looks like the other one. The absence of
    /etc/os-release is the same answer by a route that cannot be wrong about the edition it is
    running under.
#>
function Get-PlaywrightPlatformOverride {
    param(
        [string] $OsRelease,
        [string] $NewestSupported
    )

    if ($OsRelease -notmatch '(?m)^ID=ubuntu$') { return $null }
    if ($OsRelease -notmatch '(?m)^VERSION_ID="?([0-9]+\.[0-9]+)"?') { return $null }

    if ([version]$Matches[1] -le [version]$NewestSupported) { return $null }

    return "ubuntu$NewestSupported-x64"
}

if ($suites.Name -contains 'MLQT.Journeys' -and -not $env:PLAYWRIGHT_HOST_PLATFORM_OVERRIDE) {
    $osRelease = if (Test-Path '/etc/os-release') { Get-Content '/etc/os-release' -Raw } else { '' }
    $override = Get-PlaywrightPlatformOverride -OsRelease $osRelease -NewestSupported $NewestPlaywrightUbuntu

    if ($override) {
        $env:PLAYWRIGHT_HOST_PLATFORM_OVERRIDE = $override
        Write-Host "This Ubuntu is newer than any platform Playwright ships a browser for; using $override (B135)." -ForegroundColor Yellow
        Write-Host '  Chromium runs. WebKit will not - it needs libicu74 and libvpx9, which this release does not have.' -ForegroundColor DarkGray
    }
}

Write-Host "Running $($suites.Count) suite(s) in $Configuration" -ForegroundColor Cyan
Write-Host ''

# --- build ------------------------------------------------------------------------------------

if (-not $SkipBuild) {
    Write-Host 'Building the solution...' -ForegroundColor Cyan
    dotnet build $solution -c $Configuration --nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Fail 'the solution did not build.'
    }
}

# --- run --------------------------------------------------------------------------------------

if ($Coverage -and (Test-Path $ResultsDirectory)) {
    # Stale cobertura files from an earlier run would be merged in as though they were this one's.
    Remove-Item $ResultsDirectory -Recurse -Force
}

# Where a failing suite's whole output is kept, cleared first for the same reason as the cobertura
# files above: a log from an earlier run read as this one's is worse than no log, because the suite
# it names may be green now. Cleared whether or not -Coverage wiped the directory it sits in.
$failureLogDirectory = Join-Path $ResultsDirectory 'failures'
if (Test-Path $failureLogDirectory) {
    Remove-Item $failureLogDirectory -Recurse -Force
}

$results = foreach ($suite in $suites) {
    Write-Host "  $($suite.Name)" -NoNewline

    $arguments = @('test', $suite.Project, '-c', $Configuration, '--no-build')
    if ($Coverage) {
        $arguments += @('--coverlet', '--coverlet-output-format', 'cobertura',
                        '--results-directory', (Join-Path $ResultsDirectory $suite.Name))
    }
    if ($suite.Filter) { $arguments += @('--filter', $suite.Filter) }

    $started = Get-Date
    $output = & dotnet @arguments 2>&1
    $exitCode = $LASTEXITCODE
    $elapsed = (Get-Date) - $started

    # The Microsoft.Testing.Platform summary. VSTest's "--logger" is not valid here and presents as
    # "0 tests ran" rather than an error, which is why nothing in this repository uses it any more.
    $text = $output -join "`n"
    $total  = if ($text -match '(?m)^\s*total:\s*(\d+)')     { [int]$Matches[1] } else { $null }
    $failed = if ($text -match '(?m)^\s*failed:\s*(\d+)')    { [int]$Matches[1] } else { $null }

    if ($exitCode -eq 0) {
        Write-Host "  $total passed  ($([int]$elapsed.TotalSeconds)s)" -ForegroundColor Green
    }
    else {
        $colour = 'Red'
        $count  = if ($null -ne $failed) { "$failed failed" } else { 'did not run' }
        Write-Host "  $count of $total  ($([int]$elapsed.TotalSeconds)s)" -ForegroundColor $colour
        if ($suite.Why) { Write-Host "      $($suite.Why)" -ForegroundColor DarkGray }

        # The failing assertions on screen, which is all that reading "did this pass?" needs.
        $output | Select-String '^\s*failed ' | Select-Object -First 10 | ForEach-Object {
            Write-Host "      $($_.Line.Trim())" -ForegroundColor DarkGray
        }

        # And the whole run kept, which is what diagnosing it needs.
        #
        # **B523 twice over.** Three intermittent failures were reported against this script on
        # 2026-10-29 and its record says plainly what stopped anyone learning from them: "the
        # failures' messages were not kept - the output had been filtered". It was filtered here, by
        # the lines above - $output held the whole run and nothing but the "failed <name>" lines
        # survived, so every assertion message, stack and cancellation reason went with it. On
        # 2026-11-04 the same three failed again, in a full suite run before a release, and again
        # left nothing to read: the only evidence was that they passed when run again, which is the
        # one thing B523 says not to settle for. Keeping the output costs a file per failing suite
        # and is the difference between a finding and a shrug.
        New-Item -ItemType Directory -Force -Path $failureLogDirectory | Out-Null
        $log = Join-Path $failureLogDirectory "$($suite.Name).log"
        Set-Content -Path $log -Value ($output | Out-String)
        Write-Host "      whole output kept: $log" -ForegroundColor DarkGray
    }

    [pscustomobject]@{
        Name         = $suite.Name
        Total        = $total
        Failed       = $failed
        ExitCode     = $exitCode
        NeedsTooling = $suite.NeedsTooling
        Seconds      = [int]$elapsed.TotalSeconds
    }
}

# --- verdict ----------------------------------------------------------------------------------

Write-Host ''
$totalTests = ($results | Measure-Object -Property Total -Sum).Sum
$totalTime  = ($results | Measure-Object -Property Seconds -Sum).Sum
Write-Host "$totalTests test(s) across $($results.Count) suite(s) in $totalTime s" -ForegroundColor Cyan

# --- coverage ----------------------------------------------------------------------------------

if ($Coverage) {
    $reports = Get-ChildItem -Path $ResultsDirectory -Recurse -Filter 'coverage.cobertura*.xml' -ErrorAction SilentlyContinue

    # A suite that produced no report is not 0% coverage, it is no information - and merging nothing
    # in its place would drag every class it owns to zero. Say so rather than print a lower number.
    if ($reports.Count -lt $suites.Count) {
        Write-Host ("  {0} of {1} suites produced a coverage report; the summary below is incomplete" -f `
            $reports.Count, $suites.Count) -ForegroundColor Yellow
    }

    if ($reports.Count -gt 0) {
        Write-Host ''
        Write-Host "Merging $($reports.Count) coverage reports" -ForegroundColor Cyan

        # Every assembly we own, -CoreOnly or not. -CoreOnly used to drop the simulation interfaces,
        # because their suites were skipped and a suite that did not run is no information, not zero
        # coverage (B117). Since B399 they are not skipped: the classes needing no tool run, as in
        # CI, so what they cover is real information and leaving it out hid it (B437). The figure is
        # the tool-free part only, and the line below says so.
        $measured = $MlqtOwnedAssemblies

        # Which assemblies were measured from a filtered suite, so the summary can say its figure is
        # partial rather than let it be read as the whole suite's.
        $partial = @{}
        if ($CoreOnly) {
            foreach ($s in $suites | Where-Object { $_.CoreFilter -and $_.Filter -eq $_.CoreFilter }) {
                $partial[($s.Name -replace '\.Tests$', '')] = $true
            }
        }

        if (New-MlqtCoverageReport -ResultsDirectory $ResultsDirectory -ReportDirectory $ReportDirectory -Assemblies $measured) {
            $summary = Get-Content (Join-Path $ReportDirectory 'Summary.json') -Raw | ConvertFrom-Json

            Write-Host ''
            Write-Host ("Line coverage: {0}%   ({1} of {2} lines)" -f `
                $summary.summary.linecoverage, $summary.summary.coveredlines, $summary.summary.coverablelines) -ForegroundColor Cyan

            foreach ($assembly in $summary.coverage.assemblies | Sort-Object name) {
                # Named where the gate has an opinion, so the two numbers are never confused: this
                # report covers more suites than the gate does and is not the thing CI enforces.
                $bar = if ($MlqtBars.ContainsKey($assembly.name)) { "bar {0}% per class" -f $MlqtBars[$assembly.name] }
                       else { 'not gated' }
                if ($partial.ContainsKey($assembly.name)) { $bar += '; tests needing no tool only' }

                Write-Host ("  {0,-22} {1,6}%   ({2})" -f $assembly.name, $assembly.coverage, $bar)
            }

            Write-Host ''
            Write-Host "Full report: $ReportDirectory/index.html" -ForegroundColor DarkGray
            Write-Host 'This reports, it does not gate. The ratchet is build/check-coverage.ps1.' -ForegroundColor DarkGray
        }
        else {
            Write-Host '  reportgenerator failed; no coverage summary' -ForegroundColor Yellow
        }
    }
}

$failures = $results | Where-Object { $_.ExitCode -ne 0 }

foreach ($f in $failures | Where-Object NeedsTooling) {
    Write-Host "  $($f.Name) needs an external tool - if this machine has none, use -CoreOnly" -ForegroundColor DarkGray
}

if ($failures) {
    Fail "these suites failed: $(($failures | ForEach-Object Name) -join ', ')"
}

# Not "all suites passed" when one did not. A summary that contradicts the lines above it is how a
# green run stops meaning anything, which is the failure this repository keeps finding in its own
# checks rather than in its code.
Write-Host 'All suites passed.' -ForegroundColor Green

Pop-Location
exit 0
