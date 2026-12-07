<#
.SYNOPSIS
    Mutation testing: does the suite notice when the code is wrong?

.DESCRIPTION
    Coverage says a line ran. Mutation testing says a line was *checked*: it changes the code in
    small ways - an operator flipped, a condition inverted, a string emptied - and reports the
    changes no test objected to. A surviving mutant is a statement the suite executes and does not
    depend on.

    This exists because phase 1 produced six tests that asserted something they could not see, and
    every one was found by accident - a mutation check somebody happened to run by hand, a positive
    control, a coverage figure that moved between runs. A source-scanning guard was tried and
    abandoned: the shape needs semantics, not syntax, and the rule that looks obvious ("every
    assertion is behind an if") would not have caught the test that started it. This is the
    mechanical answer, and it caught two real gaps the first time it was pointed at a file - an
    entire public method with no test, and a user-facing message that could be emptied unnoticed
    (backlog B212).

    IT IS A REPORT, NOT A GATE. It is far too slow for a push, and a mutation score is not a number
    to chase: some survivors are equivalent mutants that cannot be killed, and some are in code
    nobody should write a test for. Read the survivors, not the percentage.

.PARAMETER Project
    The source project to mutate. Defaults to MLQT.Services. Ignored with -All.

.PARAMETER TestProject
    The suite that must object. Defaults to the matching .Tests project.

.PARAMETER Mutate
    One or more file patterns limiting what is mutated, e.g. '**/ProjectNameRules.cs' or
    '**/Checking/*.cs'. STRONGLY RECOMMENDED for a single run. A whole assembly takes many times longer; one file
    takes about three minutes, almost all of it the initial build and baseline test run - which is
    why several files are worth passing in one call rather than one run each.

.PARAMETER All
    Mutate every measured assembly in turn and write one report over the lot. Takes about two and a
    half hours (38,073 mutants on 2026-12-06; 24,901 in 52 minutes on 2026-09-22, since B267 judged
    each assembly by its own suite) and is resumable: a project whose report is already present is
    skipped.

.PARAMETER Summarise
    Rebuild the consolidated report from runs already on disk, mutating nothing.

.PARAMETER Force
    With -All, re-run a project whose report is already there.

.PARAMETER Output
    Where reports go. Defaults to a temporary directory for a single run, and to MutationReport/ for
    -All, which is git-ignored and stable so a campaign can be resumed into it.

.PARAMETER Concurrency
    Test runners to use at once. Stryker's own default is sensible; raise it on a machine with cores
    to spare, lower it if the run makes the machine unusable.

.EXAMPLE
    ./build/run-mutation.ps1 -Mutate '**/ProjectNameRules.cs'

.EXAMPLE
    ./build/run-mutation.ps1 -Project ModelicaParser -Mutate '**/Helpers/*.cs'

.EXAMPLE
    ./build/run-mutation.ps1 -All

.EXAMPLE
    ./build/run-mutation.ps1 -Summarise

.NOTES
    Requires: dotnet tool install --global dotnet-stryker

    --test-runner mtp is not optional and not discoverable. Every test project here is xUnit v3,
    which *is* Microsoft.Testing.Platform, and Stryker defaults to VSTest. Without the flag it fails
    with "not yet supported by Stryker, see issue 3094" and names every test project - which reads as
    "this repository cannot be mutation tested" and is wrong. The option is in --help and not in that
    message.
#>
[CmdletBinding()]
param(
    [string] $Project = 'MLQT.Services',
    [string] $TestProject = '',
    [string[]] $Mutate = @(),
    [string] $Output = '',
    [string] $Configuration = 'Release',
    [switch] $All,
    [switch] $Summarise,
    [switch] $Force,
    [int] $Concurrency = 0
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

# The assemblies the coverage gate measures, so the two agree about what "our code" means - all but
# DymolaInterface and OpenModelicaInterface, which joined the gate in B438 measured from their suites
# filtered to the classes needing no tool. Stryker runs a suite whole, which for those two starts
# Dymola and omc, so they stay out - a decision, not an omission (B453), and
# LiveToolTestFilterTests holds it.
#
# B399's filter cannot be handed to Stryker under --test-runner mtp. Stryker 5.0.0 has a
# `test-case-filter` option (stryker-config.json only, no command-line flag), documented as dotnet
# test --filter syntax, but only its VSTest runner reads it: the MTP runner selects tests by its own
# test-uid filter and nothing else. Measured on 2026-09-27 with `"test-case-filter": "Requires!=Dymola"`
# in DymolaInterface.Tests/stryker-config.json and -Mutate '**/DymolaSettings.cs': Stryker captured
# coverage for 266 tests - the suite has 267, and 240 with the filter - the coverage pass timed out
# test after test, and Dymola.exe started two minutes in. VSTest is no way round it: xUnit v3 is
# MTP, which is why --test-runner mtp is required at all. Revisit if a later Stryker passes the
# filter to MTP; then add both assemblies below with the filter and prove it by watching for
# dymola/omc processes during a -Mutate run of one file each.
# Ordered smallest-first on purpose: the early ones calibrate how long this machine takes before
# anything committing starts, and a campaign abandoned half way still leaves useful reports.
# 'mlqt' is the assembly name of MLQT.Cli, which is why this maps project to test project by name
# rather than reusing CoverageAssemblies.ps1's assembly-keyed list.
$MutationProjects = @(
    # Its tests are in MLQT.Shared.Tests, as the coverage gate measures it.
    @{ Project = 'MLQT.UI.Theme';   TestProject = 'MLQT.Shared.Tests' }
    @{ Project = 'MLQT.Cli';        TestProject = 'MLQT.Cli.Tests' }
    @{ Project = 'MLQT.McpServer';  TestProject = 'MLQT.McpServer.Tests' }
    @{ Project = 'RevisionControl'; TestProject = 'RevisionControl.Tests' }
    @{ Project = 'MLQT.Services';   TestProject = 'MLQT.Services.Tests' }
    @{ Project = 'ModelicaGraph';   TestProject = 'ModelicaGraph.Tests' }
    @{ Project = 'MLQT.Shared';     TestProject = 'MLQT.Shared.Tests' }
    @{ Project = 'ModelicaParser';  TestProject = 'ModelicaParser.Tests' }
)

# The .mlqt folders in the temp folder or any folder above it.
#
# On 2026-12-06 MLQT.Cli's run left .mlqt/metrics-history.json in the temp folder and in each folder
# above it up to the home folder: a mutant of SettingsResolver's walk up to a repository's root took
# an ancestor for the root, and the metrics tests wrote their history there. The temp folder then read
# as a repository, MLQT.McpServer's baseline run failed every test creating a library under it ("is
# inside the repository at ...\Temp"), and Stryker gave up on that assembly with "more than 50%
# failing tests" - while the desktop app and mlqt would have taken the home folder for a repository.
function Get-StrayMlqtFolders {
    $directory = [System.IO.DirectoryInfo]::new([System.IO.Path]::GetTempPath())
    while ($directory) {
        $candidate = [System.IO.DirectoryInfo]::new((Join-Path $directory.FullName '.mlqt'))
        if ($candidate.Exists) { $candidate }
        $directory = $directory.Parent
    }
}

function Get-ReportPath([string] $directory) {
    Join-Path $directory 'reports/mutation-report.json'
}

# The mutants a report says were never checked, with the line each one changed.
#
# Only mutants that were actually run are counted. 'Ignored' means the filter excluded it and
# 'CompileError' means the change did not build - neither says anything about the tests, and counting
# them is how a run that mutated nothing reports success.
function Read-MutationReport([string] $reportPath, [string] $project) {
    $json = Get-Content $reportPath -Raw | ConvertFrom-Json
    # A List, not an array: a whole assembly is tens of thousands of mutants and `+=` on an array
    # copies it every time, which turns reading the report into the slow part of the campaign.
    $survivors = [System.Collections.Generic.List[object]]::new()
    $executed = 0

    foreach ($fileName in $json.files.PSObject.Properties.Name) {
        $file = $json.files.$fileName
        $lines = $file.source -split "`n"
        foreach ($mutant in $file.mutants) {
            if ($mutant.status -in @('Killed', 'Survived', 'Timeout', 'NoCoverage')) { $executed++ }
            if ($mutant.status -in @('Survived', 'NoCoverage')) {
                $lineNumber = $mutant.location.start.line
                $survivors.Add([pscustomobject]@{
                    Project = $project
                    File    = $fileName
                    Line    = $lineNumber
                    Status  = $mutant.status
                    Change  = $mutant.mutatorName
                    Source  = "$($lines[$lineNumber - 1])".Trim()
                })
            }
        }
    }

    return [pscustomobject]@{ Executed = $executed; Survivors = $survivors }
}

# One markdown file listing every surviving mutant across every project that has been run.
function Write-ConsolidatedReport([string] $root) {
    $all = @()
    $ran = @()

    foreach ($entry in $MutationProjects) {
        $reportPath = Get-ReportPath (Join-Path $root $entry.Project)
        if (-not (Test-Path $reportPath)) { continue }

        $result = Read-MutationReport $reportPath $entry.Project
        $score = if ($result.Executed -gt 0) {
            [math]::Round(100.0 * ($result.Executed - $result.Survivors.Count) / $result.Executed, 1)
        } else { 0 }

        $ran += [pscustomobject]@{
            Project  = $entry.Project
            Executed = $result.Executed
            Survived = $result.Survivors.Count
            Score    = $score
        }
        $all += $result.Survivors
    }

    if ($ran.Count -eq 0) {
        Write-Host "No mutation reports under $root yet." -ForegroundColor Yellow
        return
    }

    $summaryPath = Join-Path $root 'mutation-survivors.md'
    $out = [System.Collections.Generic.List[string]]::new()
    $out.Add('# Surviving mutants')
    $out.Add('')
    $out.Add("Generated $(Get-Date -Format 'yyyy-MM-dd HH:mm'). A surviving mutant is a change to the code")
    $out.Add('that no test objected to - a statement the suite runs but does not depend on.')
    $out.Add('')
    $out.Add('**Not every survivor is a defect.** An equivalent mutant cannot be killed by any test, and')
    $out.Add('some code is not worth a test - an entry in a literal list of C header names, say. Read them;')
    $out.Add('do not chase the score.')
    $out.Add('')
    $out.Add('| Project | Mutants run | Survived | Score |')
    $out.Add('|---|---|---|---|')
    foreach ($row in $ran) {
        $out.Add("| $($row.Project) | $($row.Executed) | $($row.Survived) | $($row.Score)% |")
    }
    $out.Add('')

    foreach ($group in ($all | Group-Object Project | Sort-Object Name)) {
        $out.Add("## $($group.Name)")
        $out.Add('')
        foreach ($fileGroup in ($group.Group | Group-Object File | Sort-Object Name)) {
            $relative = $fileGroup.Name -replace [regex]::Escape($repoRoot + [IO.Path]::DirectorySeparatorChar), ''
            $out.Add("### $relative")
            $out.Add('')
            foreach ($survivor in ($fileGroup.Group | Sort-Object Line)) {
                $out.Add("- **line $($survivor.Line)** [$($survivor.Status)] $($survivor.Change)")
                $out.Add('  ```csharp')
                $out.Add("  $($survivor.Source)")
                $out.Add('  ```')
            }
            $out.Add('')
        }
    }

    Set-Content -Path $summaryPath -Value $out -Encoding utf8

    Write-Host ''
    Write-Host 'Mutation summary' -ForegroundColor Cyan
    $ran | Format-Table -AutoSize | Out-String | Write-Host
    Write-Host "$($all.Count) surviving mutant(s) across $($ran.Count) project(s)." -ForegroundColor Yellow
    Write-Host "Written to: $summaryPath" -ForegroundColor Cyan
}

# Mutates one project. Returns Stryker's exit code.
#
# **Run from the test project's directory, and that is the whole of B267.** Stryker walks up from
# wherever it starts looking for a solution, and from the repository root it finds MLQT.slnx and
# switches to solution mode. There it works out the test projects for itself - every test project
# that transitively references the mutated assembly - and `--test-project` is ignored. For
# ModelicaParser that is all of them, MLQT.Journeys included, so the initial test run was 5,790
# tests, the journeys errored sharing one host with six other suites, and Stryker aborted with
# "Initial testrun has more than 50% failing tests" before mutating anything. Every per-file run
# over ModelicaParser, MLQT.Services or MLQT.Shared was unavailable, which is the tool the test-tooling skill
# names as the answer to "do the tests actually check anything?".
#
# Started inside ModelicaParser.Tests it finds no solution, takes the single-project path, and uses
# the suite it was started from: 2,078 tests rather than 5,790. Measured, not assumed - that is the
# number the probe reported before this was changed.
#
# `--test-project` is gone rather than kept "in case": it did nothing in the case that mattered, and
# a flag that appears to select the suite while the working directory actually selects it is worse
# than no flag. The output path is made absolute first, because it would otherwise resolve against
# the test project rather than where the caller stood.
function Invoke-Stryker([string] $project, [string] $testProject, [string[]] $mutate, [string] $outputDirectory) {
    $testProjectDirectory = Join-Path $repoRoot $testProject
    if (-not (Test-Path $testProjectDirectory)) {
        Write-Host "no such test project: $testProjectDirectory" -ForegroundColor Red
        return 1
    }

    $absoluteOutput = [System.IO.Path]::GetFullPath($outputDirectory)

    $arguments = @(
        '--project', "$project.csproj"
        '--test-runner', 'mtp'
        '--configuration', $Configuration
        '--reporter', 'json'
        '--reporter', 'cleartext'
        '--output', $absoluteOutput
    )
    foreach ($pattern in $mutate) { $arguments += @('--mutate', $pattern) }
    if ($Concurrency -gt 0) { $arguments += @('--concurrency', "$Concurrency") }

    # A folder above the temp folder holding .mlqt makes every test that creates a library under
    # temp fail, so the suite's baseline run fails for no reason in the code: refuse rather than
    # spend Stryker's start-up finding out.
    $stray = Get-StrayMlqtFolders
    if ($stray) {
        Write-Host "A .mlqt folder above the temp folder makes the whole of temp read as a repository, so" -ForegroundColor Red
        Write-Host "every test creating a library there fails. Remove it if it is not yours, then run again:" -ForegroundColor Red
        $stray | ForEach-Object { Write-Host "  $($_.FullName)" -ForegroundColor Red }
        return 1
    }

    # A temp folder of the run's own, so whatever a mutant writes where its test never meant it to
    # go stays in a folder no other run sees, and goes with it.
    $runTemp = Join-Path ([System.IO.Path]::GetTempPath()) "mlqt-stryker-$project-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $runTemp | Out-Null
    $savedTemp = @{ TEMP = $env:TEMP; TMP = $env:TMP; TMPDIR = $env:TMPDIR }
    $started = [DateTime]::UtcNow

    # Out-Host, not the pipeline: Stryker's progress is the only sign of life during a run that can
    # last an hour, so it has to reach the console - but it must not be mixed into what this function
    # returns, which is the exit code alone.
    Push-Location $testProjectDirectory
    try {
        $env:TEMP = $runTemp; $env:TMP = $runTemp; $env:TMPDIR = $runTemp
        & dotnet-stryker @arguments | Out-Host
        return $LASTEXITCODE
    }
    finally {
        $env:TEMP = $savedTemp.TEMP; $env:TMP = $savedTemp.TMP; $env:TMPDIR = $savedTemp.TMPDIR
        Pop-Location
        try { Remove-Item -Recurse -Force $runTemp -ErrorAction Stop }
        catch { Write-Host "Could not remove the run's temp folder $runTemp ($($_.Exception.Message))." -ForegroundColor Yellow }

        # What a mutant left above the temp folder, which no private folder can contain: a mutant
        # that breaks a walk up to a repository's root writes into every folder on the way. Only a
        # .mlqt this run created is removed; one that was there before was refused above.
        foreach ($folder in Get-StrayMlqtFolders) {
            if ($folder.CreationTimeUtc -lt $started) { continue }
            Write-Host "A mutant wrote $($folder.FullName) during this run; removing it." -ForegroundColor Yellow
            try { Remove-Item -Recurse -Force $folder.FullName -ErrorAction Stop }
            catch { Write-Host "  Could not remove it ($($_.Exception.Message)). Remove it by hand." -ForegroundColor Red }
        }
    }
}

try {
    if (-not (Get-Command dotnet-stryker -ErrorAction SilentlyContinue)) {
        Write-Host "dotnet-stryker is not installed. Install it with:" -ForegroundColor Red
        Write-Host "  dotnet tool install --global dotnet-stryker" -ForegroundColor Yellow
        exit 1
    }

    # A campaign wants a stable directory it can be resumed into, rather than a timestamp.
    if (-not $Output) {
        $Output = if ($All -or $Summarise) {
            Join-Path $repoRoot 'MutationReport'
        } else {
            Join-Path ([System.IO.Path]::GetTempPath()) "mlqt-mutation-$(Get-Date -Format yyyyMMdd-HHmmss)"
        }
    }

    if ($Summarise) {
        Write-ConsolidatedReport $Output
        exit 0
    }

    if ($All) {
        Write-Host "Mutating every measured assembly into $Output" -ForegroundColor Cyan
        Write-Host "This takes about two and a half hours. It is resumable: a project whose report is already there is" -ForegroundColor DarkGray
        Write-Host "skipped, so stopping with Ctrl-C and running again continues where it left off." -ForegroundColor DarkGray
        Write-Host ''

        $campaignStart = Get-Date
        foreach ($entry in $MutationProjects) {
            $projectDirectory = Join-Path $Output $entry.Project
            $reportPath = Get-ReportPath $projectDirectory

            if ((Test-Path $reportPath) -and -not $Force) {
                Write-Host "$($entry.Project): already done, skipping (use -Force to redo)" -ForegroundColor DarkGray
                continue
            }

            Write-Host "=== $($entry.Project) ===" -ForegroundColor Cyan
            $started = Get-Date
            [void](Invoke-Stryker $entry.Project $entry.TestProject @() $projectDirectory)
            $elapsed = (Get-Date) - $started

            if (Test-Path $reportPath) {
                $result = Read-MutationReport $reportPath $entry.Project
                Write-Host ("$($entry.Project): {0} mutants run, {1} survived, took {2:hh\:mm\:ss}" -f `
                    $result.Executed, $result.Survivors.Count, $elapsed) -ForegroundColor Green
            }
            else {
                # Not fatal for the campaign - the other projects are still worth having - but it has
                # to be said, because a missing report is silently indistinguishable from a clean one.
                Write-Host "$($entry.Project): NO REPORT PRODUCED. Stryker failed; see its output above." -ForegroundColor Red
            }
            Write-Host ''
        }

        Write-Host ("Campaign elapsed: {0:hh\:mm\:ss}" -f ((Get-Date) - $campaignStart)) -ForegroundColor Cyan
        Write-ConsolidatedReport $Output
        exit 0
    }

    # --- a single scoped run ---
    if (-not $TestProject) { $TestProject = "$Project.Tests" }

    $projectFile = Join-Path $repoRoot "$Project/$Project.csproj"
    $testProjectFile = Join-Path $repoRoot "$TestProject/$TestProject.csproj"

    foreach ($file in @($projectFile, $testProjectFile)) {
        if (-not (Test-Path $file)) {
            Write-Host "FAIL: no such project: $file" -ForegroundColor Red
            exit 1
        }
    }

    if ($Project -in @('DymolaInterface', 'OpenModelicaInterface')) {
        # See $MutationProjects (B453): Stryker cannot be told to leave the live-tool classes out.
        Write-Host "$TestProject is run whole, including the classes that drive a live tool: this starts" -ForegroundColor Yellow
        Write-Host "Dymola or omc if it is installed, and those tests time out or fail where it is not." -ForegroundColor Yellow
    }

    if ($Mutate.Count -eq 0) {
        Write-Host "No -Mutate filter given, so the whole of $Project will be mutated." -ForegroundColor Yellow
        Write-Host "That takes many times longer than one file. Ctrl-C now and pass -Mutate '**/SomeFile.cs' to scope it," -ForegroundColor Yellow
        Write-Host "or -All to mutate everything deliberately." -ForegroundColor Yellow
    }

    Write-Host "Mutating $Project$(if ($Mutate.Count) { " ($($Mutate -join ', '))" }) against $TestProject" -ForegroundColor Cyan
    $strykerExit = Invoke-Stryker $Project $TestProject $Mutate $Output

    $report = Get-ReportPath $Output
    if (Test-Path $report) {
        $result = Read-MutationReport $report $Project

        Write-Host ''
        if ($result.Executed -eq 0) {
            # Reporting "nothing survived" when nothing ran is how a tool tells you the code is well
            # tested while having tested nothing - the exact failure this script exists to find. It
            # happened here on the first try, and the first version of this guard missed it by
            # counting every mutant rather than only the ones that were executed.
            Write-Host "NO MUTANT WAS RUN. This is not a pass." -ForegroundColor Red
            Write-Host "  Every mutant was filtered out or failed to compile, so the suite was never" -ForegroundColor Red
            Write-Host "  asked anything. -Mutate '$($Mutate -join "', '")' most likely matched no file" -ForegroundColor Red
            Write-Host "  in ${Project}:" -ForegroundColor Red
            Write-Host "  the pattern is relative to the project being mutated, so '**/Foo.cs' finds" -ForegroundColor Red
            Write-Host "  nothing when Foo.cs belongs to another assembly. Check -Project too." -ForegroundColor Red
            exit 1
        }

        if ($result.Survivors.Count -eq 0) {
            Write-Host "No surviving mutants out of $($result.Executed): every change the tool made broke a test." -ForegroundColor Green
        }
        else {
            Write-Host "$($result.Survivors.Count) of $($result.Executed) mutant(s) survived - each is a statement the suite runs but does not check:" -ForegroundColor Yellow
            foreach ($survivor in $result.Survivors) {
                Write-Host ("  {0}:{1}  [{2}] {3}" -f $survivor.File, $survivor.Line, $survivor.Status, $survivor.Change) -ForegroundColor Yellow
                Write-Host ("      {0}" -f $survivor.Source) -ForegroundColor DarkGray
            }
            Write-Host ''
            Write-Host "Not every survivor is a defect: an equivalent mutant cannot be killed by any test." -ForegroundColor DarkGray
            Write-Host "Read them; do not chase the score." -ForegroundColor DarkGray
        }

        Write-Host ''
        Write-Host "Full report: $report"
    }

    exit $strykerExit
}
finally {
    Pop-Location
}
