#requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$List,
    [ValidateNotNullOrEmpty()][string]$TestName,
    [ValidateSet('Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical', 'None')][string]$LogLevel = 'Trace'
)
# Standard .NET severity order. Only diagnostics are filtered; result lines,
# test IDs, build output and exit decisions remain independent.
$logSeverity = @{ Trace = 0; Debug = 1; Information = 2; Warning = 3; Error = 4; Critical = 5; None = 6 }
$minimumLogSeverity = $logSeverity[$LogLevel]

function Write-TestDiagnostic([string]$Level, [string]$Detail) {
    if ($logSeverity[$Level] -ge $minimumLogSeverity) {
        # Always prefix each physical line; diagnostics cannot inject result
        # records even if an exception or native stderr has multiline text.
        foreach ($line in ($Detail -split '\r\n|\r|\n')) {
            Write-Host ($Level.ToUpperInvariant() + ' ' + $line)
        }
    }
}
function Write-TestException([string]$Level, [string]$Stage, $Record) {
    $queue = New-Object 'System.Collections.Generic.Queue[System.Exception]'
    $queue.Enqueue($Record.Exception)
    while ($queue.Count -gt 0) {
        $exception = $queue.Dequeue()
        $message = $exception.Message -replace '\r\n|\r|\n',' '
        Write-TestDiagnostic $Level ("{0}: {1} (HRESULT=0x{2:X8}): {3}" -f $Stage, $exception.GetType().FullName, $exception.HResult, $message)
        if ($exception.StackTrace) {
            foreach ($line in ($exception.StackTrace -split '\r\n|\r|\n')) {
                Write-TestDiagnostic 'Debug' ("{0}: stack: {1}" -f $Stage, $line)
            }
        }
        if ($exception -is [AggregateException]) {
            foreach ($inner in $exception.InnerExceptions) { $queue.Enqueue($inner) }
        } elseif ($exception.InnerException) { $queue.Enqueue($exception.InnerException) }
    }
    if ($Record.ScriptStackTrace) {
        foreach ($line in ($Record.ScriptStackTrace -split '\r\n|\r|\n')) {
            Write-TestDiagnostic 'Debug' ("{0}: script stack: {1}" -f $Stage, $line)
        }
    }
}
function Write-TestNativeStderr([string]$Level, [string]$Stage, [string]$Stderr) {
    if (-not $Stderr) { return }
    $lines = @($Stderr -split '\r\n|\r|\n' | Where-Object { $_.Trim().Length -gt 0 })
    # Show the exception/fatal header(s), not guessed causes. Ordinary
    # compiler output or nonstandard stderr also has a short excerpt.
    $headers = @($lines | Where-Object { $_ -notmatch '^\s*(?:at\s|---\s|\[?0x[0-9A-Fa-f]+\]?)' } | Select-Object -First 4)
    if ($headers.Count -eq 0) { $headers = @($lines | Select-Object -First 1) }
    foreach ($line in $headers) {
        $short = if ($line.Length -gt 1024) { $line.Substring(0,1024) + ' [continued at Debug]' } else { $line }
        Write-TestDiagnostic $Level ("{0}: stderr: {1}" -f $Stage,$short)
    }
    foreach ($line in $lines) {
        Write-TestDiagnostic 'Debug' ("{0}: stderr detail: {1}" -f $Stage,$line)
    }
}
# ProcessStartInfo.ArgumentList is unavailable in Windows PowerShell 5.1.
# This quoting also works with the .NET command-line parser on Unix.
function Quote-TestArgument([string]$Value) {
    return '"' + [regex]::Replace([regex]::Replace($Value, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1') + '"'
}
function Invoke-TestNative([string]$Executable, [string[]]$Arguments) {
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $Executable
    $startInfo.WorkingDirectory = (Get-Location).Path
    $startInfo.Arguments = (($Arguments | ForEach-Object { Quote-TestArgument $_ }) -join ' ')
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    # Modern dotnet SDK emits UTF-8 for localized CLI output. Registered
    # test executables also use UTF-8 on redirected streams, independent of
    # the Windows PowerShell host code page. Set both ends of the contract
    # for dotnet only, without changing the shell or git encoding.
    if ($Executable -eq $dotnet) {
        $utf8 = [System.Text.UTF8Encoding]::new($false)
        $startInfo.StandardOutputEncoding = $utf8
        $startInfo.StandardErrorEncoding = $utf8
        $startInfo.EnvironmentVariables['DOTNET_CLI_FORCE_UTF8_ENCODING'] = '1'
    }
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    try {
        if (-not $process.Start()) { throw 'Native test process did not start.' }
        # Closed test execution: drain stderr concurrently to prevent pipe
        # deadlock, then report its summary/detail at the chosen log level.
        # Never feed native stderr into the test-result parser.
        $stderr = $process.StandardError.ReadToEndAsync()
        while ($null -ne ($line = $process.StandardOutput.ReadLine())) { Write-Output $line }
        $process.WaitForExit()
        $stderrText = $stderr.GetAwaiter().GetResult()
        [pscustomobject]@{ ExitCode = $process.ExitCode; StderrCharacters = $stderrText.Length; StderrText = $stderrText }
    } finally { $process.Dispose() }
}
function Write-TestNativeStatus([string]$Stage, $Status, [bool]$ReportedFailure = $false, [bool]$Build = $false) {
    if ($Status.ExitCode -ne 0 -and (-not $ReportedFailure -or $Status.StderrCharacters -gt 0)) {
        $level = if ($Build -or $ReportedFailure) { 'Error' } else { 'Critical' }
        Write-TestDiagnostic $level ("{0}: native exit={1}; stderr characters={2}; cause not inferred" -f $Stage, $Status.ExitCode, $Status.StderrCharacters)
        Write-TestNativeStderr $level $Stage $Status.StderrText
    } elseif ($Status.ExitCode -eq 0 -and $Status.StderrCharacters -gt 0) {
        Write-TestDiagnostic 'Warning' ("{0}: stderr characters={1}; exit=0 (continued)" -f $Stage, $Status.StderrCharacters)
        Write-TestNativeStderr 'Warning' $Stage $Status.StderrText
    }
}

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 ignores this; PS7 must leave native exits to the runner.
$PSNativeCommandUseErrorActionPreference = $false
try {
if ($List -and $TestName) { throw 'Choose either a listing mode or one exact test name.' }
$repo = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'TestSuites.json') | ConvertFrom-Json
$checks = @($manifest)
if ($checks.Count -eq 0) { throw 'The automatic test registry is empty.' }
$registered = @{}
foreach ($check in $checks) {
    if ($check.name -notmatch '^[A-Za-z][A-Za-z0-9.-]*$' -or $registered.ContainsKey($check.name) -or
        $check.project -notmatch '^[A-Za-z][A-Za-z0-9.-]*$' -or
        $check.framework -notmatch '^net[0-9.]+(-windows[0-9.]*)?$' -or
        $check.platform -notin @('Any', 'Windows')) {
        throw 'The automatic test registry has an invalid or duplicated entry.'
    }
    $registered[$check.name] = $check
}
$requested = if ($TestName) { $TestName } else { 'All' }
if ($TestName) {
    if ($TestName -cnotmatch '^[A-Za-z][A-Za-z0-9.-]+$') {
        Write-Host "Unknown test. Use -List."
        exit 2
    }
    $checks = @($checks | Where-Object {
        $_.cases -ccontains $TestName -or
            ($_.selectionPrefix -and $TestName.StartsWith($_.selectionPrefix, [StringComparison]::Ordinal))
    })
    if ($checks.Count -ne 1) {
        Write-Host "Unknown or ambiguous test: $TestName. Use -List."
        exit 2
    }
}
$dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$git = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$artifactsRoot = Join-Path ([IO.Path]::GetTempPath()) ('HagoromoChan-Tests-' + [Guid]::NewGuid().ToString('N'))
function Get-TestAssembly($Check, [string]$Artifacts) {
    # Manifest projects target one framework; the SDK artifacts pivot for a
    # single-target Release build is "release", not the normal TFM directory.
    return Join-Path $Artifacts "bin/$($Check.project)/release/$($Check.project).dll"
}
Push-Location $repo
try {
    $revision = 'unknown'
    if ($git) {
        try {
            $revisionLines = @()
            $revisionStatus = $null
            Invoke-TestNative $git.Source @('rev-parse', '--short', 'HEAD') | ForEach-Object {
                if ($_ -is [string]) { $revisionLines += $_ } else { $revisionStatus = $_ }
            }
            if ($revisionStatus.ExitCode -eq 0 -and $revisionLines.Count -eq 1 -and $revisionLines[0] -cmatch '^[0-9a-f]+$') {
                $revision = $revisionLines[0]
                Write-TestNativeStatus 'Revision lookup' $revisionStatus
            } else {
                Write-TestDiagnostic 'Warning' ("Revision lookup unavailable: exit={0}; stderr characters={1}" -f $revisionStatus.ExitCode, $revisionStatus.StderrCharacters)
                Write-TestNativeStderr 'Warning' 'Revision lookup' $revisionStatus.StderrText
            }
        } catch {
            # Revision display is optional and must not block any check.
            Write-TestException 'Warning' 'Revision lookup' $_
        }
    }
    if ($List) {
        $listingFailed = $false
        foreach ($check in $checks) {
            foreach ($case in $check.cases) {
                Write-Output "$case [$($check.platform)]"
            }
            if (-not $check.listArguments) { continue }
            $project = Join-Path 'tests' $check.project
            $artifacts = Join-Path $artifactsRoot $check.name
            try {
                $status = $null
                Invoke-TestNative $dotnet @('build', $project, '-c', 'Release', '--no-incremental', '--artifacts-path', $artifacts) | ForEach-Object {
                    if ($_ -is [string]) { Write-Host $_ } else { $status = $_ }
                }
                Write-TestNativeStatus "$($check.name) list build" $status $false $true
                if ($status.ExitCode -ne 0) { $listingFailed = $true; continue }
                $dll = Get-TestAssembly $check $artifacts
                if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
                    throw "Fresh test assembly not found: $dll"
                }
                $listingArguments = @($dll) + @($check.listArguments)
                $status = $null
                Invoke-TestNative $dotnet $listingArguments | ForEach-Object {
                    if ($_ -is [string]) {
                        if ($_ -cmatch '^(TRACE|DEBUG|INFORMATION|WARNING|ERROR|CRITICAL) ') {
                            if ($logSeverity[$Matches[1]] -ge $minimumLogSeverity) { Write-Host $_ }
                        } else { Write-Output $_ }
                    } else { $status = $_ }
                }
                Write-TestNativeStatus "$($check.name) list" $status
                if ($status.ExitCode -ne 0) { $listingFailed = $true }
            } catch {
                Write-TestException 'Critical' "$($check.name) list" $_
                $listingFailed = $true
            }
        }
        if ($listingFailed) { exit 1 }
        exit 0
    }
    Write-Host "HagoromoChan tests: $requested (HEAD $revision)"
    $results = @()
    $failedTestIds = @()
    $failureDetails = @{}
    $failed = $false
    $unsupported = $false
    foreach ($check in $checks) {
        $name = $check.name
        if ($check.platform -eq 'Windows' -and $env:OS -ne 'Windows_NT') {
            $results += "SKIP $name (requires Windows)"
            $unsupported = $true
            if ($TestName) { $failed = $true }
            continue
        }
        $project = Join-Path 'tests' $check.project
        $artifacts = Join-Path $artifactsRoot $name

        Write-Host "RUN  $name build"
        $code = $null
        try {
            $status = $null
            Invoke-TestNative $dotnet @('build', $project, '-c', 'Release', '--no-incremental', '--artifacts-path', $artifacts) | ForEach-Object {
                if ($_ -is [string]) { Write-Host $_ } else { $status = $_ }
            }
            $code = $status.ExitCode
            Write-TestNativeStatus "$name build" $status $false $true
        } catch {
            Write-TestException 'Critical' "$name build" $_
        }
        if ($null -eq $code -or $code -ne 0) {
            $failed = $true
            $detail = if ($null -eq $code) { 'not started' } else { "exit=$code" }
            $results += "FAIL $name build ($detail)"
            $results += "SKIP $name run (fresh build failed)"
            continue
        }
        $results += "PASS $name build (exit=0)"

        $dll = Get-TestAssembly $check $artifacts
        # Invoke the fresh binary directly so there is no second build.
        $testArguments = @($dll)
        if ($check.arguments) { $testArguments += $check.arguments }
        if ($TestName -and $check.selectArgument) { $testArguments += @($check.selectArgument, $TestName) }
        Write-Host "RUN  $name run"
        $code = $null
        $reportedTestIds = @()
        try {
            if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
                throw "Fresh test assembly not found: $dll"
            }
            # Result records are parsed independently of the display threshold.
            $status = $null
            Invoke-TestNative $dotnet $testArguments | ForEach-Object {
                if ($_ -isnot [string]) { $status = $_; return }
                $isDiagnostic = $_ -cmatch '^(TRACE|DEBUG|INFORMATION|WARNING|ERROR|CRITICAL) '
                if (-not $isDiagnostic -or $logSeverity[$Matches[1]] -ge $minimumLogSeverity) {
                    Write-Host $_
                }
                if ($_ -cmatch '^TEST-FAIL ([A-Za-z][A-Za-z0-9.-]*): (.*)$') {
                    $id = $Matches[1]
                    if (($check.selectionPrefix -and $id.StartsWith($check.selectionPrefix, [StringComparison]::Ordinal)) -or
                        $check.cases -ccontains $id) {
                        $reportedTestIds += $id
                        $failureDetails[$id] = $Matches[2]
                    }
                }
            }
            $code = $status.ExitCode
            Write-TestNativeStatus "$name run" $status ($reportedTestIds.Count -gt 0)
        } catch {
            Write-TestException 'Critical' "$name run" $_
        }
        if ($null -eq $code -or $code -ne 0) {
            $failed = $true
            $detail = if ($null -eq $code) { 'not started' } else { "exit=$code" }
            $results += "FAIL $name run ($detail)"
            if ($reportedTestIds.Count -gt 0) {
                $failedTestIds += $reportedTestIds
            } elseif ($null -ne $code -and $check.cases -and @($check.cases).Count -eq 1) {
                # This executable owns exactly one registered test. Report
                # its ID even if it exited before writing a result line.
                $failedTestIds += $check.cases[0]
            }
            continue
        }
        $results += "PASS $name run (exit=0)"
    }
    Write-Host "HagoromoChan test summary: $requested"
    foreach ($result in $results) { Write-Host $result }
    if ($failed) {
        foreach ($id in ($failedTestIds | Sort-Object -Unique)) {
            if ($failureDetails.ContainsKey($id)) {
                Write-Host "FAILED TEST ${id}: $($failureDetails[$id])"
            } else {
                Write-Host "FAILED TEST $id"
            }
        }
        Write-Host "FAIL $requested (exit=1)"
        exit 1
    }
    if ($unsupported) {
        Write-Host "PARTIAL $requested (unsupported checks skipped; exit=0)"
        exit 0
    }
    Write-Host "PASS $requested (exit=0)"
    exit 0
} finally {
    Pop-Location
    if (Test-Path -LiteralPath $artifactsRoot -PathType Container) {
        try {
            # Remove only this GUID-named test directory, never existing bin/obj.
            Remove-Item -LiteralPath $artifactsRoot -Recurse -Force
        } catch {
            Write-TestException 'Warning' 'Temporary test artifact cleanup' $_
        }
    }
}
} catch {
    Write-TestException 'Critical' 'Shared test runner setup' $_
    Write-Host 'FAIL test runner (exit=1)'
    exit 1
}
