# Builds the Windows release: flextime.exe, flextimed.exe and
# flextimedw.exe as native AOT, in flextime-<version>-win-x64.zip, with
# its SHA-256 in a .sha256 file next to it.  Unsigned.
#
#   tools\windows\package.ps1 [-Output <folder>]
#
# Prints the zip's path last.

[CmdletBinding()]
param(
    [string]$Output = (Join-Path $PSScriptRoot '..\..\artifacts')
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$staging = Join-Path ([IO.Path]::GetTempPath()) "flextime-package-$PID"

$programs = [ordered]@{
    'flextime.exe'   = @{ Project = 'Flextime.Client';   Exe = 'Flextime.Client.exe' }
    'flextimed.exe'  = @{ Project = 'Flextime.Daemon';   Exe = 'Flextime.Daemon.exe' }
    'flextimedw.exe' = @{ Project = 'Flextime.Launcher'; Exe = 'flextimedw.exe' }
}

try {
    $files = Join-Path $staging 'files'
    New-Item -ItemType Directory -Force $files | Out-Null

    foreach ($name in $programs.Keys) {
        $program = $programs[$name]
        $publish = Join-Path $staging $program.Project

        dotnet publish (Join-Path $root $program.Project) -c Release -r win-x64 -o $publish --nologo -v quiet
        if ($LASTEXITCODE -ne 0) { throw "Publishing $($program.Project) failed." }

        Copy-Item (Join-Path $publish $program.Exe) (Join-Path $files $name)
    }

    # One version for all three, or the launcher refuses to install.
    $versions = $programs.Keys | ForEach-Object { (Get-Item (Join-Path $files $_)).VersionInfo.ProductVersion } | Sort-Object -Unique
    if (@($versions).Count -ne 1) { throw "The programs have different versions: $($versions -join ', ')" }
    $version = ($versions -split '\+')[0]

    New-Item -ItemType Directory -Force $Output | Out-Null
    $zip = Join-Path (Resolve-Path $Output).Path "flextime-$version-win-x64.zip"
    Remove-Item $zip, "$zip.sha256" -ErrorAction SilentlyContinue

    Compress-Archive -Path (Join-Path $files '*') -DestinationPath $zip
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Path "$zip.sha256" -Value "$hash  $(Split-Path $zip -Leaf)" -NoNewline -Encoding ascii

    Write-Host "flextime $versions, $((Get-Item $zip).Length) bytes, sha256 $hash"
    $zip
}
finally {
    Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
}
