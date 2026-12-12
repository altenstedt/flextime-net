# flextimed resource benchmark on Windows

The Windows counterpart of `tools/perf` (macOS): the same steps and the
same table shape, so a result can be compared row by row with
`tools/perf/RESULTS.md`, plus what only Windows has: the launcher
`flextimedw.exe` that the scheduled tasks run, the console host every
console program gets, and Microsoft Defender scanning what flextimed
writes.

    tools\perf\windows\run.ps1                         # about 30 minutes
    tools\perf\windows\run.ps1 -Runs 3 -ListenRuns 1 -ListenSeconds 60 -Steps sync,defender   # a quick check
    tools\perf\windows\run.ps1 -Daemon <flextimed.exe> -Launcher <flextimedw.exe>             # another build

It builds flextimed and flextimedw from this checkout (or takes the two
given), builds the fake API, has the benchmark user generate a history,
runs every step and writes `tools/perf/results/<UTC date>-<version>-<sha>-windows.json`,
then prints its table. `PerfWin table <result.json>` prints one again.

## Setup, once

A local standard user, `flextime-bench`, runs every flextimed process.
Create it from an elevated PowerShell, with a random password kept where
only your account can read it:

    $d = "$env:LOCALAPPDATA\flextime-bench"; New-Item -ItemType Directory -Force $d
    # (as yourself, not elevated) a random password into $d\credential.xml with Export-Clixml
    New-LocalUser flextime-bench -Password (Import-Clixml "$d\credential.xml").Password -PasswordNeverExpires -AccountNeverExpires -UserMayNotChangePassword
    Add-LocalGroupMember -SID S-1-5-32-545 -Member flextime-bench   # Users, not Administrators

Remove it with `Remove-LocalUser flextime-bench` and its profile folder.

## What is isolated

- **Data**: Windows finds a user's AppData from the logon token, not
  from environment variables, so flextimed run as `flextime-bench` uses
  that user's folders. Your profile grants access to you, SYSTEM and
  Administrators only, so `flextime-bench` cannot read your measurements,
  your sign-in or your installed binaries (checked: all three are denied).
- **Environment**: each process gets the benchmark user's own environment
  (read once from a process started with none given), plus
  `FLEXTIME_API_URI` and nothing else of yours.
- **API**: flextime-api's `TestApi` (as on macOS, `tools/perf/ApiHost`)
  on loopback, built from a `git archive` export of `origin/main`, so that
  repo is not built in or changed. flextimed accepts http for loopback
  only, and `PerfWin` refuses any other URI.
- **Token**: the benchmark user's `user` file holds an unsigned JWT that
  expires in 2099; nothing is sent to Entra.
- **Location** is off for the benchmark user, so the place probe (and
  `arp.exe`) never runs; the generated history still holds places.
- Nothing touches the scheduled tasks; no write command other than
  `sync --once` is run against the fake API.

## What is measured

Each process is started as `flextime-bench` (CreateProcessWithLogonW),
suspended, put in a job object of its own and resumed, so that the
program and everything it starts are counted.

- **CPU**: from cycles (`QueryProcessCycleTime`, and the cycle counts in
  `SystemProcessInformation`), which the invariant time-stamp counter
  ticks at the processor's base clock. Windows' process times come in
  15.6 ms ticks, too coarse for a 30 ms run or a listen window; they are
  kept as `*_ticks`. Compare cycles first, as instructions on macOS.
- **Wall time**: the process's own creation to exit, which leaves out the
  logon that starting it as another user costs (about 100 ms).
- **Memory**: peak private bytes (commit) and peak working set; there is
  no Windows figure that is macOS's footprint. Private is the closer one.
- **Processes per run**: every process the job saw. A console program
  started without a window still gets a console host (conhost.exe).
- **Task path**: sync as the task runs it: `flextimedw --log <file>
  flextimed sync --once` with no handles of its own; CPU summed over the
  launcher, flextimed and conhost. "Before 7.28.14" is the same without
  `--log`, as every Windows sync ran until then: never skipped.
- **listen**: every thread's context switches (the nearest to wakeups),
  cycles, private bytes, threads, handles and write operations, from two
  snapshots of `SystemProcessInformation` a window apart. listen reads
  your own input, as the benchmark user's process runs on your desktop.
- **Defender**: MsMpEng.exe's cycles, which the snapshot gives even for
  that protected process. Per sync run, and per listen window against a
  baseline window with no flextimed running; and, since listen's minute
  flush is too small to see against Defender's background, a direct
  measure: 60 rewrites of the newest measurement file (a temporary file
  renamed over it, as listen writes) against the same process only
  waiting, alternated three times each.
- **control**: `cmd /c exit` started the same way as every sync run:
  what starting a process as the benchmark user costs, Defender's share
  of the logon included, to subtract from the per-run Defender figures.

## How noisy it is

Cycles, requests, processes and memory are steady run to run. Wall time
moves with load. Defender's CPU is the noisiest of all: its background
on an in-use laptop runs from tens to hundreds of CPU-s an hour, so read
its per-run figures against the control and the baseline, and its
per-rewrite figure as an order of magnitude.
