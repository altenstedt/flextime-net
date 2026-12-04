# flextimed resource benchmark

How much CPU, memory, wakeups and requests flextimed costs, measured
the same way every time so that a change can be compared with a stored
result. macOS (arm64) only.

    tools/perf/run.sh                      # about 25 minutes with the defaults
    RECORD=1 NOTES="what changed" tools/perf/run.sh
    python3 -I tools/perf/perf.py compare tools/perf/results/A.json tools/perf/results/B.json

`run.sh` builds the NativeAOT binary from this checkout, builds the fake
API, generates a history, runs every step and writes
`results/<UTC date>-<version>-<sha>.json`, then prints its table. With
`RECORD=1` it also adds a section to `RESULTS.md` (newest first). Commit
the JSON with the section. `compare` prints a Markdown table of two
results with deltas; `perf.py table <result>` prints one.

Settings are environment variables, listed at the top of `run.sh`:
`RUNS` (15), `LISTEN_RUNS` (3), `LISTEN_SECONDS` (180), `WARMUP` (20),
`CHURN_FILES` (20000), `STEPS` (`startup,sync,listen`), `WORK` (build
output, fake home and logs; `$TMPDIR/flextime-perf`), `FLEXTIME_API_DIR`
(found next to this repo or the meta repo by default), and
`FLEXTIMED_ENV="K=V ..."` for a variant run, such as
`DOTNET_hostBuilder__reloadConfigOnChange=false`.

## What is measured

1. **Build**: version, commit (and whether the tree is dirty outside
   `tools/perf`), binary size.
2. **History**: a deterministic synthetic history in a fake home, shaped
   like the real one: 690 days ending today, about 4,700 hourly `.bin`
   files and 220,000 minute samples on weekday hours with a lunch gap,
   some evenings and weekends, two holidays, three days in another zone,
   places (office, home, a change mid-day on Thursdays) for the last 50
   days with location on. Today's newest file ends a minute ago.
3. **sync no-op**: after one full sync to a fresh fake API and one more
   untimed pass, `RUNS` runs of `sync --once` with nothing new: the
   windowed pass launchd runs every minute.
4. **sync one new minute**: the same, with one sample appended to the
   newest file before each run.
5. **listen idle**: `listen` started, `WARMUP` seconds discarded, then a
   `LISTEN_SECONDS` window: CPU-s per hour, wakeups per minute,
   instructions, footprint, threads and open file descriptors (pipes,
   and how often `/` is open besides as the working directory).
6. **listen under file churn**: right after, in the same process, a
   second window while `CHURN_FILES` small files are written into an
   unrelated folder (`$WORK/run/churn`), spread over the window. The
   difference from the idle window is what file activity elsewhere on
   the disk costs listen: the host's configuration watcher watches the
   content root, which is `/` under launchd.
7. **startup**: `--version` and `--help`, wall time and footprint.

Each step is `RUNS` processes (listen: `LISTEN_RUNS` processes), and the
table shows the median and the 90th percentile.

Where the numbers come from: CPU (user + system, microseconds) from the
child's `wait4` rusage, which is what `/usr/bin/time -l` prints at 10 ms
resolution; footprint (`lifetime_max_phys_footprint`, the figure
`footprint` and Activity Monitor show), instructions retired and wakeups
from `proc_pid_rusage`, read from the exited process before it is reaped
or, for listen, at both ends of a window. No sudo, so no `powermetrics`.
"Package idle wakeups" are what `top` calls IDLEW; "interrupt wakeups"
are all the times a thread of the process was woken by an interrupt,
timers included. Threads come from `ps -M`, descriptors from `lsof`; the
last `lsof` of each listen run is kept in `$WORK/run/listen-lsof-*.txt`.
Requests are counted from the fake API's log, per method and route, with
the computer id and `since` date folded.

## What is isolated

A locally built flextimed uses the real sign-in and talks to production
unless it is kept away from both. Here:

- **Data**: .NET finds `~/Library/Application Support` through
  `CFFIXED_USER_HOME`, not `HOME`; with only `HOME` redirected, the
  binary still opens the real folder. Every flextimed process gets both,
  pointing at `$WORK/home`.
- **Sandbox**: every flextimed process runs under `sandbox-exec` with a
  profile (written to `$WORK/run/flextime-perf.sb`) that denies reading
  or writing the real `~/Library/Application Support/Flextime` and
  `~/.local`, writing `~/Library/LaunchAgents`, and any outgoing network
  but loopback. A process that tried the real folder would fail, not
  read it. The one exception is UDP to port 53, which the place probe
  only connects (no datagram is sent) to learn which interface routes
  to the internet; without it every place reads unknown, unlike a real
  machine. The probe's datagram to the router stays denied.
- **API**: `FLEXTIME_API_URI` is the fake API on `http://127.0.0.1`,
  which flextimed accepts for a loopback host only. The fake API is
  flextime-api's `TestApi` (the real endpoints, `TableStorage` over an
  in-memory table, test authentication) on a loopback Kestrel port,
  built from a `git archive` export of flextime-api in `$WORK`, so that
  repo is never built in or changed. It logs every request it answers.
- **Token**: the fake home's token file holds an unsigned JWT (with an
  object id, which listen needs to key routers) that expires in 2099, so
  no refresh is ever sent to Entra.
- `perf.py` refuses a fake home that is or holds the real home, an API
  URI that is not loopback http, and `--env` settings for any of these.

The benchmark never runs a write command other than `sync --once`
against the fake API, never touches the launchd agents, and never reads
the real measurements.

## How noisy it is

The machine is in use, so time is noisy and counts are not.

- **Deterministic**: request counts per run, and the history. Footprint
  varies by well under 1%, and instructions retired by under 1% for
  sync (596–600 M across three benchmark runs on 2026-12-04).
- **CPU and wall time** of a sync run move with load and frequency
  scaling: the no-op median was 76, 83 and 80 ms in three benchmark runs
  the same hour, and single runs range ±20% around it. Compare
  instructions first, CPU time second.
- **listen** is the noisiest: one window of three minutes holds three
  minute ticks and perhaps one place probe (every 5 minutes), so a
  window's CPU-s per hour depends on where the ticks fall, and the idle
  window also counts whatever the rest of the machine writes to disk
  meanwhile (the watcher sees it). Run it with `LISTEN_RUNS=3` or more
  and read the median. On 2026-12-04 the three idle windows gave 0.50 to
  1.21 CPU-s per hour (a factor of 2.4) while the churn windows agreed
  within 4% (7.23–7.48) and interrupt wakeups within 5% (13.3–14.0).
- Run on mains power with as little else going on as possible, and say
  in `NOTES` what was running.
