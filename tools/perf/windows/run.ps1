# Windows resource benchmark for flextimed: see README.md next to this file.
#
#   tools/perf/windows/run.ps1                        build, measure, write results/<date>-<version>-<sha>-windows.json
#   tools/perf/windows/run.ps1 -Runs 2 -ListenRuns 1 -ListenSeconds 30   a quick check
#
# Every flextimed process runs as the local standard user flextime-bench,
# against flextime-api's TestApi on loopback.  The user's password is read
# from %LOCALAPPDATA%\flextime-bench\credential.xml (Export-Clixml, so only
# you can read it).  Never talks to production or reads your own data.
param(
    [int]$Runs = 15,
    [int]$ListenRuns = 3,
    [int]$ListenSeconds = 180,
    [int]$Warmup = 20,
    [int]$ChurnFiles = 20000,
    [string]$Steps = 'startup,sync,listen',
    [string]$Daemon = '',      # a flextimed.exe to measure instead of building this checkout
    [string]$Launcher = '',    # its flextimedw.exe
    [string]$Label = '',
    [string]$Notes = '',
    [string]$ApiDir = ''
)
$ErrorActionPreference = 'Stop'

$here = $PSScriptRoot
$repo = (Resolve-Path "$here\..\..\..").Path
$work = "$env:LOCALAPPDATA\flextime-perf"
$shared = 'C:\Users\Public\flextime-bench'
$credential = Import-Clixml "$env:LOCALAPPDATA\flextime-bench\credential.xml"
if (-not (Get-LocalUser flextime-bench -ErrorAction SilentlyContinue)) { throw 'The local user flextime-bench does not exist.' }
if ((Get-LocalGroupMember -SID S-1-5-32-544).Name -match 'flextime-bench') { throw 'refusing: flextime-bench is an administrator.' }

if (-not $ApiDir) { $ApiDir = (Resolve-Path "$repo\..\flextime-api").Path }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
New-Item -ItemType Directory -Force $work, $shared, "$shared\run" | Out-Null

$sha = git -C $repo rev-parse --short=7 HEAD
if (-not $Daemon) {
    Write-Host "== build flextimed and flextimedw from $repo ($sha)"
    dotnet publish "$repo\Flextime.Daemon" -c Release --use-current-runtime -o "$work\publish" *> "$work\publish.log"
    if ($LASTEXITCODE) { Get-Content "$work\publish.log" -Tail 20; throw 'publish failed' }
    dotnet publish "$repo\Flextime.Launcher" -c Release --use-current-runtime -o "$work\publish" *> "$work\publish-launcher.log"
    if ($LASTEXITCODE) { Get-Content "$work\publish-launcher.log" -Tail 20; throw 'publish failed' }
    $Daemon = "$work\publish\Flextime.Daemon.exe"; $Launcher = "$work\publish\flextimedw.exe"
}
# Where the benchmark user can run them.
Remove-Item -Recurse -Force "$shared\bin" -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force "$shared\bin" | Out-Null
Copy-Item $Daemon "$shared\bin\flextimed.exe"; Copy-Item $Launcher "$shared\bin\flextimedw.exe"
$version = (Get-Item "$shared\bin\flextimed.exe").VersionInfo.ProductVersion
Write-Host "   $version, $((Get-Item "$shared\bin\flextimed.exe").Length) bytes"

Write-Host '== build the benchmark tool'
dotnet publish "$here\PerfWin.csproj" -c Release -o "$shared\kit" *> "$work\kit.log"
if ($LASTEXITCODE) { Get-Content "$work\kit.log" -Tail 20; throw 'kit build failed' }

$apiCommit = git -C $ApiDir rev-parse --short=7 origin/main
$apiDll = "$work\api-src\_bench\ApiHost\bin\Release\net11.0\ApiHost.dll"
if (-not (Test-Path $apiDll) -or (Get-Content "$work\api-commit.txt" -ErrorAction SilentlyContinue) -ne $apiCommit) {
    Write-Host "== build the fake API from flextime-api $apiCommit (an export; the repo is not touched)"
    Remove-Item -Recurse -Force "$work\api-src" -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force "$work\api-src\_bench" | Out-Null
    git -C $ApiDir archive --format=tar -o "$work\api.tar" origin/main; tar -x -f "$work\api.tar" -C "$work\api-src"; Remove-Item "$work\api.tar"
    Copy-Item -Recurse "$here\..\ApiHost" "$work\api-src\_bench\ApiHost"
    dotnet build "$work\api-src\_bench\ApiHost" -c Release *> "$work\api-build.log"
    if ($LASTEXITCODE) { Get-Content "$work\api-build.log" -Tail 20; throw 'API build failed' }
    $apiCommit | Set-Content "$work\api-commit.txt"
}

Write-Host '== start the fake API'
$run = "$work\run"; Remove-Item -Recurse -Force $run -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $run | Out-Null
Remove-Item -Recurse -Force "$shared\run" -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force "$shared\run" | Out-Null
$api = Start-Process dotnet -ArgumentList @("`"$apiDll`"", "`"$run\ready`"", "`"$shared\run\requests.jsonl`"") -WorkingDirectory $run `
    -RedirectStandardOutput "$run\api.out" -RedirectStandardError "$run\api.err" -WindowStyle Hidden -PassThru
try {
    $t = Get-Date
    while (-not (Test-Path "$run\ready") -or -not (Get-Content "$run\ready")) {
        if ($api.HasExited) { Get-Content "$run\api.err"; throw 'the fake API exited' }
        if (((Get-Date) - $t).TotalSeconds -gt 60) { throw 'the fake API did not start' }
        Start-Sleep -Milliseconds 200
    }
    $uri = (Get-Content "$run\ready").Trim()
    Write-Host "   $uri"

    New-Item -ItemType Directory -Force "$here\..\results" | Out-Null
    $short = ($version -split '\+')[1]; if ($short) { $short = $short.Substring(0, [Math]::Min(7, $short.Length)) } else { $short = $sha }
    $out = "$here\..\results\$((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd'))-$(($version -split '\+')[0])-$short-windows.json"
    $n = 2; while (Test-Path $out) { $out = $out -replace '(-\d+)?-windows\.json$', "-$n-windows.json"; $n++ }

    $env:BENCH_PASSWORD = $credential.GetNetworkCredential().Password
    try {
        & "$shared\kit\PerfWin.exe" measure --daemon "$shared\bin\flextimed.exe" --launcher "$shared\bin\flextimedw.exe" `
            --kit "$shared\kit" --api $uri --requests "$shared\run\requests.jsonl" --shared $shared --out $out `
            --steps $Steps --runs $Runs --listen-runs $ListenRuns --listen-seconds $ListenSeconds --warmup $Warmup `
            --churn-files $ChurnFiles --label $Label --notes "$Notes (flextime-api $apiCommit)" 2>&1 | Tee-Object "$work\measure.log"
        if ($LASTEXITCODE) { throw "measure exited $LASTEXITCODE; see $work\measure.log" }
    } finally {
        Remove-Item Env:\BENCH_PASSWORD
    }
} finally {
    Stop-Process -Id $api.Id -Force -ErrorAction SilentlyContinue
    if ((Get-Item "$run\api.err" -ErrorAction SilentlyContinue).Length) { Write-Host '== the fake API logged problems (first lines):'; Get-Content "$run\api.err" -TotalCount 5 }
}
