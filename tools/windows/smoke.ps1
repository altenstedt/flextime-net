# Runs the programs in a Windows release zip as built, native AOT: each
# starts, all three are one version, the launcher runs flextimed and
# logs, and install.ps1 installs, registers both tasks and uninstalls.
# For CI's Windows runner; it registers scheduled tasks, so run it on a
# machine where flextime is not installed.
#
#   tools\windows\smoke.ps1 -Package <zip> [-ExpectedVersion 7.29.0]

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [string]$ExpectedVersion
)

$ErrorActionPreference = 'Stop'
$failures = [Collections.Generic.List[string]]::new()

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { Write-Host "ok   $name" } else { Write-Host "FAIL $name $detail"; $failures.Add($name) }
}

function Run([string]$exe, [string[]]$arguments) {
    $output = & $exe @arguments 2>&1 | Out-String
    [pscustomobject]@{ Code = $LASTEXITCODE; Output = $output.Trim() }
}

$work = Join-Path ([IO.Path]::GetTempPath()) "flextime-smoke-$PID"
$bin = Join-Path $work 'bin'

try {
    Expand-Archive -Path $Package -DestinationPath (Join-Path $work 'zip')
    $zip = Join-Path $work 'zip'
    $flextime = Join-Path $zip 'flextime.exe'
    $flextimed = Join-Path $zip 'flextimed.exe'
    $launcher = Join-Path $zip 'flextimedw.exe'

    $versions = $flextime, $flextimed, $launcher | ForEach-Object { (Get-Item $_).VersionInfo.ProductVersion } | Sort-Object -Unique
    Check 'one version for all three' (@($versions).Count -eq 1) ($versions -join ', ')
    $version = ($versions | Select-Object -First 1) -split '\+' | Select-Object -First 1
    if ($ExpectedVersion) { Check "version is $ExpectedVersion" ($version -eq $ExpectedVersion) $version }

    $result = Run $flextimed '--version'
    Check 'flextimed --version' ($result.Code -eq 0 -and $result.Output -match [regex]::Escape($version)) $result.Output

    $result = Run $flextimed '--help'
    Check 'flextimed --help' ($result.Code -eq 0 -and $result.Output -match 'listen') "exit $($result.Code)"

    $result = Run $flextime '--version'
    Check 'flextime --version' ($result.Code -eq 0 -and $result.Output -match [regex]::Escape($version)) $result.Output

    # As the sync task runs it: no window, output to the log, the
    # program's exit code passed on.
    $log = Join-Path $work 'sync.log'
    $process = Start-Process $launcher -ArgumentList '--log', "`"$log`"", "`"$flextimed`"", '--version' -Wait -PassThru
    $logged = if (Test-Path $log) { Get-Content $log -Raw } else { '' }
    Check 'flextimedw --log runs flextimed' ($process.ExitCode -eq 0 -and $logged -match [regex]::Escape($version)) "exit $($process.ExitCode), log '$logged'"

    $process = Start-Process $launcher -ArgumentList "`"$flextimed`"", 'no-such-command' -Wait -PassThru
    Check 'flextimedw passes a failure on' ($process.ExitCode -ne 0) "exit $($process.ExitCode)"

    # install.ps1 from the zip, as an upgrade would run it.
    & (Join-Path $PSScriptRoot 'install.ps1') -Zip $Package -BinDir $bin -TimeZone 'Europe/Stockholm' -Every '20m' -NoPath
    $listen = Get-ScheduledTask -TaskName 'Flextime Listen' -ErrorAction SilentlyContinue
    $sync = Get-ScheduledTask -TaskName 'Flextime Sync' -ErrorAction SilentlyContinue
    Check 'install registers listen' ($null -ne $listen -and $listen.Actions[0].Execute -eq (Join-Path $bin 'flextimedw.exe')) "$($listen.Actions[0].Execute)"
    Check 'listen keeps the time zone' ("$($listen.Actions[0].Arguments)" -match '--time-zone Europe/Stockholm') "$($listen.Actions[0].Arguments)"
    Check 'install registers sync every 20 minutes' ($null -ne $sync -and ($sync.Triggers.Repetition.Interval -contains 'PT20M')) "$($sync.Triggers.Repetition.Interval)"

    # Again, as an upgrade: the settings come from the tasks.
    & (Join-Path $PSScriptRoot 'install.ps1') -Zip $Package -BinDir $bin -NoPath
    $listen = Get-ScheduledTask -TaskName 'Flextime Listen' -ErrorAction SilentlyContinue
    $sync = Get-ScheduledTask -TaskName 'Flextime Sync' -ErrorAction SilentlyContinue
    Check 'an upgrade keeps the time zone' ("$($listen.Actions[0].Arguments)" -match '--time-zone Europe/Stockholm') "$($listen.Actions[0].Arguments)"
    Check 'an upgrade keeps the interval' ($sync.Triggers.Repetition.Interval -contains 'PT20M') "$($sync.Triggers.Repetition.Interval)"
    Check 'an upgrade leaves no old files' (@(Get-ChildItem $bin -Filter '*.old').Count -eq 0) ((Get-ChildItem $bin -Filter '*.old').Name -join ', ')

    $result = Run (Join-Path $bin 'flextimed.exe') 'uninstall'
    Check 'flextimed uninstall' ($result.Code -eq 0 -and -not (Get-ScheduledTask -TaskName 'Flextime*' -ErrorAction SilentlyContinue)) $result.Output
}
finally {
    if (Test-Path (Join-Path $bin 'flextimed.exe')) { & (Join-Path $bin 'flextimed.exe') uninstall *> $null }
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    Write-Host "$($failures.Count) failed: $($failures -join ', ')"
    exit 1
}
Write-Host 'All passed.'
