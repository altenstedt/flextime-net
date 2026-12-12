# Installs or upgrades flextime on Windows from a GitHub release:
# flextime.exe, flextimed.exe and flextimedw.exe into ~\.local\bin, then
# `flextimed install`, which registers the scheduled tasks and starts
# listen.  An upgrade keeps the time zone, the sync interval and
# --no-measure-on-sleep from the tasks already there.
#
#   & ([scriptblock]::Create((irm https://raw.githubusercontent.com/altenstedt/flextime-net/main/tools/windows/install.ps1)))
#   ... -Version 7.29.0               a given release instead of the latest
#   ... -TimeZone Europe/Stockholm -Every 20m
#   ... -Zip <file>                   a zip from package.ps1, no download
#
# The programs are unsigned.  Measurements and the sign-in are not
# touched; `flextimed uninstall` removes the tasks.

[CmdletBinding()]
param(
    [string]$Version,
    [string]$Zip,
    [string]$BinDir = (Join-Path $HOME '.local\bin'),
    [string]$TimeZone,
    [string]$Every,
    [switch]$NoMeasureOnSleep,
    # Only copy the programs: no tasks, and no change to PATH.
    [switch]$NoTasks,
    [switch]$NoPath
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$repository = 'altenstedt/flextime-net'
$programs = 'flextime.exe', 'flextimed.exe', 'flextimedw.exe'
$listenTask = 'Flextime Listen'
$syncTask = 'Flextime Sync'

if ($PSVersionTable.PSEdition -eq 'Core' -and -not $IsWindows) {
    throw 'This script installs flextime on Windows.'
}

$work = Join-Path ([IO.Path]::GetTempPath()) "flextime-install-$PID"
New-Item -ItemType Directory -Force $work | Out-Null

try {
    if (-not $Zip) {
        $release = if ($Version) { "tags/v$($Version.TrimStart('v'))" } else { 'latest' }
        $info = Invoke-RestMethod "https://api.github.com/repos/$repository/releases/$release" -Headers @{ 'User-Agent' = 'flextime-install' }
        $asset = $info.assets | Where-Object name -like 'flextime-*-win-x64.zip' | Select-Object -First 1
        $sum = $info.assets | Where-Object name -eq "$($asset.name).sha256" | Select-Object -First 1
        if (-not $asset -or -not $sum) { throw "Release $($info.tag_name) has no Windows zip and checksum." }

        $Zip = Join-Path $work $asset.name
        Invoke-WebRequest $asset.browser_download_url -OutFile $Zip
        Invoke-WebRequest $sum.browser_download_url -OutFile "$Zip.sha256"

        $expected = ((Get-Content "$Zip.sha256" -Raw).Trim() -split '\s+')[0].ToLowerInvariant()
        $actual = (Get-FileHash $Zip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($expected -ne $actual) { throw "The download's SHA-256 is $actual, the release says $expected." }
        Write-Host "Downloaded $($asset.name) ($($info.tag_name)), checksum verified."
    }

    $files = Join-Path $work 'files'
    Expand-Archive -Path $Zip -DestinationPath $files -Force

    foreach ($program in $programs) {
        if (-not (Test-Path (Join-Path $files $program))) { throw "$program is not in $Zip." }
    }

    $versions = $programs | ForEach-Object { (Get-Item (Join-Path $files $_)).VersionInfo.ProductVersion } | Sort-Object -Unique
    if (@($versions).Count -ne 1) { throw "The zip holds different versions: $($versions -join ', ')" }

    # What the tasks were installed with, unless given anew.
    $arguments = @()
    if (-not $NoTasks) {
        $listen = Get-ScheduledTask -TaskName $listenTask -ErrorAction SilentlyContinue
        $sync = Get-ScheduledTask -TaskName $syncTask -ErrorAction SilentlyContinue
        $listenArguments = if ($listen) { "$($listen.Actions[0].Arguments)" } else { '' }

        if (-not $TimeZone -and $listenArguments -match '--time-zone\s+(?:"([^"]*)"|(\S+))') {
            $TimeZone = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
        }
        if (-not $NoMeasureOnSleep -and $listenArguments -match '--no-measure-on-sleep') {
            $NoMeasureOnSleep = $true
        }
        if (-not $Every -and $sync) {
            $interval = $sync.Triggers | ForEach-Object { $_.Repetition.Interval } | Where-Object { $_ } | Select-Object -First 1
            if ($interval) {
                $span = [Xml.XmlConvert]::ToTimeSpan($interval)
                $Every = if ($span.TotalMinutes % 60 -eq 0) { "$([int]$span.TotalHours)h" } else { "$([int]$span.TotalMinutes)m" }
            }
        }

        if ($TimeZone) { $arguments += '--time-zone', $TimeZone }
        if ($Every) { $arguments += '--every', $Every }
        if ($NoMeasureOnSleep) { $arguments += '--no-measure-on-sleep' }
    }

    # A running task holds the programs: Windows lets them be renamed
    # aside, not overwritten.
    New-Item -ItemType Directory -Force $BinDir | Out-Null
    $aside = @()
    foreach ($program in $programs) {
        $target = Join-Path $BinDir $program
        if (Test-Path $target) {
            $old = "$target.old"
            Remove-Item $old -Force -ErrorAction SilentlyContinue
            if (Test-Path $old) { $old = "$target.$(Get-Date -Format yyyyMMddHHmmss).old" }
            Rename-Item $target (Split-Path $old -Leaf)
            $aside += $old
        }
        Copy-Item (Join-Path $files $program) $target
    }
    Write-Host "Copied flextime $versions to $BinDir."

    if (-not $NoTasks) {
        # Ends the old listen, registers both tasks anew and starts them.
        & (Join-Path $BinDir 'flextimed.exe') install @arguments
        if ($LASTEXITCODE -ne 0) { throw "flextimed install failed ($LASTEXITCODE)." }
    }

    # The old listen ends with its task; give it a moment to let go.
    foreach ($attempt in 1..10) {
        $aside = @($aside | Where-Object { Test-Path $_ } | Where-Object {
            Remove-Item $_ -Force -ErrorAction SilentlyContinue
            Test-Path $_
        })
        if ($aside.Count -eq 0) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($aside.Count -gt 0) { Write-Host "Still in use, delete later: $($aside -join ', ')" }

    if (-not $NoTasks -and -not $NoPath) {
        $path = [Environment]::GetEnvironmentVariable('Path', 'User')
        $entries = @($path -split ';' | Where-Object { $_ })
        if ($entries -notcontains $BinDir) {
            [Environment]::SetEnvironmentVariable('Path', (($entries + $BinDir) -join ';'), 'User')
            Write-Host "Added $BinDir to your PATH; open a new terminal to use flextime and flextimed."
        }
    }
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
